using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Malx_AI.Agent
{
    /// <summary>Asks the user to approve one call. Returns the user's decision.</summary>
    public delegate Task<AgentApprovalOutcome> AgentApprovalRequest(AgentToolCall call, string reason, CancellationToken token);

    /// <summary>Reports the running step to the UI. A null label means "nothing is running".</summary>
    public delegate void AgentActivityReporter(string? label);

    public enum AgentApprovalOutcome
    {
        Approve,
        ApproveAlways,
        Deny
    }

    public sealed record AgentStep(AgentToolCall Call, AgentPermission Permission, AgentToolResult? Result, string Note,
        long ElapsedMilliseconds = 0);

    public sealed record AgentRunResult(
        string FinalMessage,
        IReadOnlyList<AgentStep> Steps,
        bool StoppedOnStepLimit,
        bool Cancelled,
        IReadOnlyList<AgentExchange>? Exchanges = null);

    /// <summary>Which lines of one file this run has been shown.</summary>
    internal sealed class AgentReadCoverage
    {
        private static readonly System.Text.RegularExpressions.Regex NumberedLine = new(
            @"(?m)^(\d+)\t", System.Text.RegularExpressions.RegexOptions.Compiled);

        private readonly HashSet<int> _shown = new();
        private int _last;
        private bool _sawEnd;

        /// <summary>Reads that showed no line for the first time.</summary>
        public int Rereads { get; private set; }

        public void Note(string output, string countArg)
        {
            bool added = false;
            foreach (System.Text.RegularExpressions.Match match in NumberedLine.Matches(output ?? string.Empty))
            {
                if (!int.TryParse(match.Groups[1].Value, out int line))
                    continue;
                added |= _shown.Add(line);
                _last = Math.Max(_last, line);
            }

            // The end was seen when the read was not cut short and either asked for everything or
            // got fewer lines than it asked for.
            bool bounded = int.TryParse(countArg, out int asked) && asked > 0;
            if (!(output ?? string.Empty).Contains("[Read stopped before line", StringComparison.Ordinal)
                && (!bounded || NumberedLine.Matches(output ?? string.Empty).Count < asked))
                _sawEnd = true;
            if (!added)
                Rereads++;
        }

        /// <summary>True when the asked range holds nothing new.</summary>
        public bool AlreadyShown(string startArg, string countArg)
        {
            int start = int.TryParse(startArg, out int s) && s > 0 ? s : 1;
            bool bounded = int.TryParse(countArg, out int count) && count > 0;
            // An open-ended read reaches the end of the file, which must have been seen.
            if (!bounded && !_sawEnd)
                return false;
            int end = bounded ? (int)Math.Min((long)start + count - 1, int.MaxValue) : _last;
            if (_sawEnd)
                end = Math.Min(end, _last);
            if (start > end)
                return _sawEnd;
            for (int line = start; line <= end; line++)
            {
                if (!_shown.Contains(line))
                    return false;
            }

            return true;
        }
    }

    /// <summary>
    /// The agent loop: ask the model, run what it asks for, feed the result back, repeat.
    /// </summary>
    /// <remarks>
    /// The model arrives as an <see cref="IAgentModel"/> and the approval prompt and activity
    /// reporter as delegates, so the loop has no dependency on WPF or on any particular inference
    /// backend. Local, Hybrid Local, and Cloud share this one implementation, and it is testable
    /// without a model.
    /// </remarks>
    public sealed class AgentSession
    {
        private readonly AgentToolExecutor _executor;
        private readonly AgentScope _scope;
        private readonly int _maxSteps;
        private readonly List<string> _sessionAllowList = new();

        /// <summary>How many unusable turns in a row before the run gives up and says so.</summary>
        private const int MaxConsecutiveProtocolErrors = 3;

        /// <summary>How many times a run's claimed result can be sent back for fixing.</summary>
        private const int MaxVerificationPasses = 2;

        /// <summary>How often one exact call may run in a single task before it is blocked.</summary>
        private const int MaxIdenticalCallsPerRun = 2;

        /// <summary>
        /// The live checklist the model keeps with update_plan. Set before a run to carry an
        /// earlier turn's plan forward; read afterwards to keep it.
        /// </summary>
        public AgentPlan Plan { get; set; } = AgentPlan.Empty;

        /// <summary>Called on the run's thread whenever update_plan changes the plan.</summary>
        public Action<AgentPlan>? PlanChanged { get; set; }

        /// <summary>
        /// Called on the run's thread with a sentence and a half saying what the model is doing
        /// now: its own words before a tool call when it wrote any, otherwise a description.
        /// </summary>
        public Action<string>? Narrated { get; set; }

        /// <summary>
        /// Called with the model's words, in full, when they are a message to the user rather
        /// than a one-line "doing now": its first reply after a mid-run message, or anything the
        /// narration would have cut short. The step's narration is then the call's description.
        /// </summary>
        public Action<string>? Said { get; set; }

        /// <summary>Called with the model's reasoning for a turn, when the provider returned any.</summary>
        public Action<string>? Reasoned { get; set; }

        /// <summary>
        /// When true (the default), a user message pauses a model turn that has not started a
        /// tool call, and the turn is asked again with the message.
        /// </summary>
        public bool InterruptTurnsForMessages { get; set; } = true;

        /// <summary>Called when the user's mid-run messages are handed to the model (the count).</summary>
        public Action<int>? MessagesDelivered { get; set; }

        /// <summary>Paused turns that do not use up a step; later pauses do.</summary>
        private const int MaxPausesForMessagesPerRun = 6;

        /// <summary>Called after the run's history is compacted, with a one-line description for logs.</summary>
        public Action<string>? Compacted { get; set; }

        /// <summary>
        /// Called when a compaction starts (estimated tokens so far) and when it ends (what changed),
        /// so the user sees why the run paused and that it carries on with the same task.
        /// </summary>
        public Action<int>? CompactionStarting { get; set; }
        public Action<AgentCompactionNotice>? CompactionFinished { get; set; }

        /// <summary>Called with each build check's result, for the run card.</summary>
        public Action<ProjectCheckResult>? ProjectChecked { get; set; }

        /// <summary>"Request too long" recoveries per run: compact and ask again, then give up honestly.</summary>
        private const int MaxOverflowRecoveries = 3;

        /// <summary>Called with why a model turn failed, for logs.</summary>
        public Action<string>? ModelFailed { get; set; }

        private void ReportModelFailure(string reason)
        {
            try { ModelFailed?.Invoke(reason); }
            catch { /* logging only */ }
        }

        /// <summary>update_plan calls in a row before the next one is refused.</summary>
        private const int MaxPlanUpdatesInARow = 2;

        /// <summary>update_plan calls per run that do not use up a step of the budget.</summary>
        private const int FreePlanUpdatesPerRun = 4;

        /// <summary>Steps without a plan update, while steps are still open, before the plan is shown again.</summary>
        internal const int PlanReminderInterval = 8;

        public AgentSession(AgentScope scope, int maxSteps, AgentToolExecutor? executor = null)
        {
            _scope = scope ?? AgentScope.WholeComputer();
            _maxSteps = Math.Max(1, maxSteps);
            _executor = executor ?? new AgentToolExecutor(_scope);
        }

        public async Task<AgentRunResult> RunAsync(
            string goal,
            AgentApprovalMode mode,
            IAgentModel model,
            AgentApprovalRequest requestApproval,
            AgentActivityReporter reportActivity,
            CancellationToken token,
            IReadOnlyList<AgentExchange>? initialHistory = null,
            IEnumerable<string>? initialAllowList = null,
            Action<AgentStep>? onStep = null,
            AgentUserMessageInbox? inbox = null,
            CommandReviewMode? commandReviewMode = null,
            AgentTurnPolicy? policy = null)
        {
            policy ??= AgentTurnPolicy.Default;
            ArgumentNullException.ThrowIfNull(model);
            ArgumentNullException.ThrowIfNull(requestApproval);

            if (initialAllowList != null)
            {
                foreach (string item in initialAllowList)
                {
                    if (!string.IsNullOrWhiteSpace(item) && !_sessionAllowList.Contains(item))
                        _sessionAllowList.Add(item);
                }
            }

            if (!string.IsNullOrWhiteSpace(model.Unavailable))
                return new AgentRunResult(model.Unavailable!, [], false, false, []);

            var steps = new List<AgentStep>();
            // Waits inside tools end early when the user writes (AgentToolExecutor.MessageInbox).
            _executor.MessageInbox = inbox;

            // Each completed step is reported as it happens, so the UI can show the work live
            // (like a terminal agent) instead of one summary at the very end.
            void AddStep(AgentStep step)
            {
                steps.Add(step);
                if (step.Call.Tool != AgentToolNames.RecallContext)
                {
                    ConversationEvidence.Current?.Record("Agent call: " + step.Call.Tool,
                        System.Text.Json.JsonSerializer.Serialize(step.Call.Arguments));
                    ConversationEvidence.Current?.Record("Agent result: " + step.Call.Tool,
                        step.Result?.Succeeded == true ? step.Result.Output : "ERROR: " + (step.Result?.Error ?? step.Note));
                    if (step.Result?.ImageDataUrl is { } image)
                    {
                        int comma = image.IndexOf(',');
                        if (comma >= 0) ConversationEvidence.Current?.SaveImage(Convert.FromBase64String(image[(comma + 1)..]),
                            image.StartsWith("data:image/jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".png");
                    }
                }
                try { onStep?.Invoke(step); }
                catch { /* a UI callback failure must never stop the run */ }
            }
            var history = initialHistory != null && initialHistory.Count > 0
                ? new List<AgentExchange>(AgentContextManager.CompactExchanges(initialHistory))
                : new List<AgentExchange>();
            int consecutiveProtocolErrors = 0;
            int overflowRecoveries = 0;
            bool forceCompaction = false;
            AgentToolCall? lastToolCall = null;
            int consecutiveIdenticalCalls = 0;
            var timedOutCommandFamilies = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int verificationPasses = 0;
            int screenshotsSinceLastMutation = 0;
            int totalScreenshots = 0;
            var callCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var fileReads = new Dictionary<string, AgentReadCoverage>(StringComparer.OrdinalIgnoreCase);
            bool changedSomething = false;
            bool changedSinceProjectCheck = false;
            int projectCheckRounds = 0;
            string? lastProjectCheckFingerprint = null;
            // Two counts. Looking after a change only earns a reminder; steps that bring nothing
            // new (the same result again) are what close a run.
            int stepsSinceLastChange = 0;
            int stepsWithoutProgress = 0;
            var seenResults = new HashSet<string>(StringComparer.Ordinal);
            int blockedInARow = 0;
            int recallsInARow = 0;
            int worldChanges = 0;
            int pausesForMessages = 0;
            bool answeringUser = false;
            string? wrapUpReason = null;
            bool checkedSinceLastChange = true;
            bool checkGateUsed = false;
            bool explorationNudged = false;
            int reviewPasses = 0;
            var changedFiles = new List<string>();
            int currentStep = 0;
            int planUpdatesInARow = 0;
            int freePlanUpdatesUsed = 0;
            int stepsSincePlanUpdate = 0;
            bool planUpdatedThisRun = false;
            bool planGateUsed = false;
            var compactor = policy.Compaction == null ? null : new AgentRunCompactor(policy.Compaction);
            var churn = new AgentChurn(policy.AnswerOnly ? 0 : policy.ChurnThreshold);
            bool shellReadTipShown = false;

            AgentAutonomy? autonomy = policy.AnswerOnly ? null : policy.Autonomy;
            var runClock = System.Diagnostics.Stopwatch.StartNew();
            int stepLimit = _maxSteps;
            int extensions = 0;
            int continues = 0;
            int idleContinues = 0;
            int advances = 0;
            int advancesAtLastContinue = -1;
            int advancesAtLastExtension = 0;
            int recoveries = 0;
            int modelRetries = 0;

            bool HasTimeLeft() => autonomy != null && runClock.Elapsed < autonomy.MaxDuration;

            void SendBack(string activity, string message)
            {
                reportActivity?.Invoke(activity);
                history.Add(new AgentExchange(
                    new AgentToolCall("(verification)", new Dictionary<string, string>()),
                    message));
            }

            // Decides whether a claimed finish is accepted. In order: the claim against the disk
            // (always), then at Extra High and Ultra a check of the changed files, then at Ultra
            // a fresh review. Each sends the run back with concrete work instead of commenting.
            async Task<bool> SendBackIfUnfinishedAsync(string answer)
            {
                if (verificationPasses < MaxVerificationPasses)
                {
                    IReadOnlyList<string> problems = AgentWorkVerifier.FindProblems(answer, steps, _scope.WorkingDirectory);
                    if (problems.Count > 0)
                    {
                        verificationPasses++;
                        SendBack("Checking the work",
                            "Not finished yet - checking the files on disk found:\n- "
                            + string.Join("\n- ", problems)
                            + "\nFix these with the tools (create the missing files or correct the references), then give your final summary.");
                        return true;
                    }
                }

                // A plan this run wrote that still has open steps: sent back once, like the
                // check gate below. Soft on purpose (the research found no harness that hard-
                // blocks on it): the model may close steps it dropped and say why.
                // Carrying on by itself: an answer that leaves plan items open, or that waits to
                // be told to continue, goes straight back. Two send-backs that achieved nothing
                // end it, as does a stated need for the user.
                if (autonomy != null && !AgentAutonomy.NeedsUser(answer))
                {
                    bool planOpen = planUpdatedThisRun && Plan.HasOpenItems;
                    bool waiting = (steps.Count > 0 && AgentAutonomy.AsksToContinue(answer))
                        || AgentAutonomy.OnlyAnnounces(answer);
                    if ((planOpen || waiting) && continues < autonomy.MaxContinues && HasTimeLeft()
                        && (currentStep < stepLimit - 2 || extensions < autonomy.BudgetExtensions))
                    {
                        idleContinues = advances == advancesAtLastContinue ? idleContinues + 1 : 0;
                        if (idleContinues < 2)
                        {
                            continues++;
                            advancesAtLastContinue = advances;
                            SendBack("Carrying on", (planOpen ? Plan.OpenItemsAtFinishMessage() + "\n" : string.Empty)
                                + "Continue now without waiting for the user. Do the remaining work with your tools. "
                                + "If an item cannot be done, close it and say why. Only if you truly need the user, end your reply with a line starting \""
                                + AgentAutonomy.NeedsUserMarker + "\".");
                            return true;
                        }
                    }
                }

                // The project's own build or type check, on the files as they are now. Errors go
                // back to the model; a check that cannot run, times out or passes lets it finish.
                if (policy.ProjectCheck != null && changedSinceProjectCheck && projectCheckRounds < ProjectChecks.MaxRoundsPerRun
                    && currentStep < stepLimit - 2)
                {
                    changedSinceProjectCheck = false;
                    reportActivity?.Invoke("Checking the build");
                    List<string> changedFull = changedFiles.Select(p =>
                    {
                        try { return System.IO.Path.IsPathRooted(p) || string.IsNullOrEmpty(_scope.WorkingDirectory) ? p : System.IO.Path.GetFullPath(System.IO.Path.Combine(_scope.WorkingDirectory, p)); }
                        catch { return p; }
                    }).ToList();
                    ProjectCheckResult? check = null;
                    try
                    {
                        check = await policy.ProjectCheck(changedFull, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        check = null;
                    }
                    finally
                    {
                        reportActivity?.Invoke(null);
                    }
                    if (check != null)
                    {
                        try { ProjectChecked?.Invoke(check); }
                        catch { /* display only */ }
                        if (check.Outcome == ProjectCheckOutcome.Failed && check.Fingerprint != lastProjectCheckFingerprint)
                        {
                            projectCheckRounds++;
                            lastProjectCheckFingerprint = check.Fingerprint;
                            SendBack("Fixing build errors", ProjectChecks.FormatForModel(check, changedFull, projectCheckRounds));
                            return true;
                        }
                    }
                }

                if (autonomy == null && planUpdatedThisRun && !planGateUsed && !policy.AnswerOnly && Plan.HasOpenItems
                    && currentStep < stepLimit - 2)
                {
                    planGateUsed = true;
                    SendBack("Checking the plan", Plan.OpenItemsAtFinishMessage());
                    return true;
                }

                if (policy.RequireCheckedFinish && changedSomething && !checkedSinceLastChange && !checkGateUsed
                    && currentStep < stepLimit - 2)
                {
                    checkGateUsed = true;
                    SendBack("Checking the work", AgentQualityGates.CheckBeforeFinishMessage(changedFiles));
                    return true;
                }

                if (policy.Reviewer != null && changedSomething && reviewPasses == 0 && currentStep < stepLimit - 4)
                {
                    reviewPasses++;
                    reportActivity?.Invoke("Reviewing the work with fresh eyes");
                    IReadOnlyList<string> issues;
                    try
                    {
                        issues = await policy.Reviewer(new AgentReviewRequest(goal, answer, changedFiles.ToList()), token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        issues = [];
                    }
                    if (issues.Count > 0)
                    {
                        SendBack("Fixing what the review found", AgentQualityGates.ReviewFindingsMessage(issues));
                        return true;
                    }
                }

                return false;
            }

            // A step Axiom refused to run. Three in a row means the model is not reading the
            // refusals, so the run stops asking it for tool calls and asks for the summary.
            void NoteBlocked(AgentToolCall blockedCall, AgentPermission permission, string message, string note)
            {
                AddStep(new AgentStep(blockedCall, permission, AgentToolResult.Fail(message), note));
                history.Add(new AgentExchange(blockedCall, message));
                if (++blockedInARow >= MaxBlockedCallsInARow)
                    wrapUpReason = "several tool calls in a row were blocked";
            }

            // What the user typed while the run was working joins the conversation between steps,
            // the way a terminal agent takes a message mid-task, instead of requiring a Stop.
            bool DeliverUserMessages(string? draftAnswer = null)
            {
                if (inbox == null || !inbox.HasPending)
                    return false;

                IReadOnlyList<string> messages = inbox.TakeAll();
                if (messages.Count == 0)
                    return false;

                string text = AgentUserMessageInbox.FormatForModel(messages, goal);
                if (!string.IsNullOrWhiteSpace(draftAnswer))
                    text = $"(You were about to finish with: \"{Clip(draftAnswer.Trim(), 400)}\")\n" + text;
                history.Add(new AgentExchange(new AgentToolCall(UserMessageTool, new Dictionary<string, string>()), text));
                answeringUser = true;
                try { MessagesDelivered?.Invoke(messages.Count); }
                catch { /* a UI callback failure must never stop the run */ }
                return true;
            }

            bool DeliverBackgroundWakeups()
            {
                IReadOnlyList<string> wakeups = _executor.BackgroundTasks.TakeDueWakeNotifications();
                if (wakeups.Count == 0)
                    return false;

                foreach (string report in wakeups)
                {
                    history.Add(new AgentExchange(
                        new AgentToolCall(BackgroundWakeTool, new Dictionary<string, string>()),
                        report));
                }
                return true;
            }

            // A run going round in circles is told to change approach, a few times, before closing.
            bool TryRecover(string reason)
            {
                if (autonomy == null || recoveries >= autonomy.Recoveries || !HasTimeLeft())
                    return false;
                recoveries++;
                wrapUpReason = null;
                blockedInARow = 0;
                stepsWithoutProgress = 0;
                consecutiveIdenticalCalls = 0;
                lastToolCall = null;
                SendBack("Trying another approach",
                    $"You are going round in circles ({reason}). Do not repeat those calls. Work out why they achieve nothing, "
                    + "then take a different approach, or move on to the next part of the task. If nothing else is possible without the user, "
                    + "finish and end with a line starting \"" + AgentAutonomy.NeedsUserMarker + "\".");
                return true;
            }

            // A busy, slow or unreachable model is waited for rather than handed back to the user.
            async Task<bool> TryWaitForModelAsync()
            {
                if (autonomy == null || modelRetries >= autonomy.ModelRetries || !HasTimeLeft())
                    return false;
                int seconds = modelRetries == 0 ? 20 : modelRetries == 1 ? 60 : 180;
                modelRetries++;
                reportActivity?.Invoke($"The model is not answering; trying again in {seconds}s");
                await autonomy.Wait(TimeSpan.FromSeconds(seconds), token).ConfigureAwait(false);
                return true;
            }

            try
            {
                for (int step = 0; ; step++, currentStep = step)
                {
                    token.ThrowIfCancellationRequested();
                    // Tuning the same file over and over is not going round in circles in a way
                    // another approach fixes: the work is done, so the run closes with its summary.
                    if (churn.StopReason != null)
                    {
                        wrapUpReason = churn.StopReason;
                        break;
                    }
                    if (wrapUpReason != null && !TryRecover(wrapUpReason))
                        break;
                    if (step >= stepLimit)
                    {
                        // Another budget only while the work is still moving.
                        if (autonomy == null || extensions >= autonomy.BudgetExtensions || !HasTimeLeft()
                            || advances - advancesAtLastExtension < Math.Max(1, _maxSteps / 10))
                            break;
                        extensions++;
                        advancesAtLastExtension = advances;
                        stepLimit += _maxSteps;
                        SendBack("Carrying on", $"The step budget was extended by {_maxSteps}. Use it only for what the request still needs: "
                            + "a missing part or something broken. If the request is already met, do not polish it further: give your final summary now.");
                    }
                    DeliverUserMessages();
                    DeliverBackgroundWakeups();

                    if (compactor != null && (forceCompaction || compactor.ShouldCompact(goal, history)))
                    {
                        bool overflow = forceCompaction;
                        forceCompaction = false;
                        int estimate = compactor.EstimateTokens(goal, history);
                        try { CompactionStarting?.Invoke(estimate); }
                        catch { /* display only */ }
                        string? compacted = null;
                        try
                        {
                            compacted = await compactor.CompactIfNeededAsync(
                                goal, history, model, changedFiles, Plan, reportActivity, token).ConfigureAwait(false);
                        }
                        finally
                        {
                            bool changed = compacted != null && compactor.LastTokensBefore > 0
                                && !compacted.StartsWith("nothing worth compacting", StringComparison.Ordinal);
                            var notice = new AgentCompactionNotice(
                                changed ? compactor.LastTokensBefore : estimate,
                                changed ? compactor.LastTokensAfter : estimate,
                                changed, overflow, compacted ?? "not needed");
                            try { CompactionFinished?.Invoke(notice); }
                            catch { /* display only */ }
                        }
                        if (compacted != null)
                        {
                            if (compactor.LastTokensBefore > 0 && !compacted.StartsWith("nothing worth compacting", StringComparison.Ordinal))
                            {
                                history.Add(new AgentExchange(
                                    new AgentToolCall(AgentRunCompactor.ContinueTool, new Dictionary<string, string>()),
                                    AgentRunCompactor.ContinuationNote(Plan)));
                            }
                            try { Compacted?.Invoke(compacted); }
                            catch { /* logging only */ }
                        }
                    }

                    reportActivity?.Invoke("Thinking");
                    AgentModelReply reply;
                    // A message sent while the model is still thinking pauses that turn: it is
                    // asked again straight away with the message in front of it, instead of the
                    // user waiting minutes for a step that may no longer be wanted. A turn that is
                    // already writing a tool call finishes first, so no work is thrown away.
                    using var turn = CancellationTokenSource.CreateLinkedTokenSource(token);
                    bool pausedForMessage = false;
                    void PauseForMessage()
                    {
                        if (!InterruptTurnsForMessages || model.IsComposingToolCall || model.IsDeepInTurn)
                            return;
                        pausedForMessage = true;
                        try { turn.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    if (inbox != null)
                    {
                        inbox.MessagePosted += PauseForMessage;
                        // One that arrived between the delivery above and subscribing.
                        DeliverUserMessages();
                    }
                    try
                    {
                        reply = await model.NextAsync(goal, history, turn.Token).ConfigureAwait(false);
                        if (Reasoned != null && !string.IsNullOrWhiteSpace(reply.Reasoning))
                        {
                            try { Reasoned(reply.Reasoning!); }
                            catch { /* a UI callback failure must never stop the run */ }
                        }
                    }
                    catch (OperationCanceledException) when (pausedForMessage && !token.IsCancellationRequested)
                    {
                        // The abandoned turn ran no tool. The next pass delivers the message.
                        reportActivity?.Invoke("Reading your message");
                        if (pausesForMessages++ < MaxPausesForMessagesPerRun)
                            step--;
                        continue;
                    }
                    catch (AgentStalledException stalled)
                    {
                        if (!await TryWaitForModelAsync().ConfigureAwait(false))
                            return new AgentRunResult(stalled.Message, steps, false, false, history);
                        step--;
                        continue;
                    }
                    catch (AgentFatalException fatal)
                    {
                        return new AgentRunResult(fatal.Message, steps, false, false, history);
                    }
                    catch (AgentContextOverflowException overflow)
                    {
                        // The request no longer fits the model. Compact (harder than the estimate
                        // asked for) and ask again: the task and plan are unchanged, so the run
                        // simply carries on. Bounded, so a window too small for even the newest
                        // steps ends with an honest message instead of a loop.
                        ReportModelFailure("Context overflow: " + overflow.Message);
                        if (compactor != null && overflowRecoveries++ < MaxOverflowRecoveries && compactor.PrepareForOverflow(history))
                        {
                            forceCompaction = true;
                            step--;
                            continue;
                        }

                        return new AgentRunResult(
                            "The task's context no longer fits this model, even after compacting. Anything already done is listed above. "
                            + "Continue in a new message, or switch to a model with a larger context window.",
                            steps, false, false, history);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // A dropped connection mid-run is not a reason to abandon work already
                        // done. Free-tier providers drop bodies and time out often enough that a
                        // single hiccup must not leave the machine half-changed with no summary.
                        ReportModelFailure(ex.GetType().Name + ": " + ex.Message);
                        if (++consecutiveProtocolErrors >= MaxConsecutiveProtocolErrors)
                        {
                            if (await TryWaitForModelAsync().ConfigureAwait(false))
                            {
                                consecutiveProtocolErrors = 0;
                                continue;
                            }

                            return new AgentRunResult(
                                $"The connection to the model kept failing ({ex.Message}). "
                                + "Anything already done is listed above; try again when the provider settles.",
                                steps,
                                false,
                                false,
                                history);
                        }

                        history.Add(new AgentExchange(
                            new AgentToolCall("(transport)", new Dictionary<string, string>()),
                            "The previous request failed to reach the model. Continue from what is already done."));
                        continue;
                    }
                    finally
                    {
                        if (inbox != null)
                            inbox.MessagePosted -= PauseForMessage;
                        reportActivity?.Invoke(null);
                    }

                    if (reply.ProtocolError != null)
                    {
                        ReportModelFailure(reply.ProtocolError);
                        // Recoverable: tell the model what was wrong and let it try again. Bounded,
                        // so a model that keeps returning nothing usable reports that honestly
                        // instead of burning every step and claiming success.
                        if (++consecutiveProtocolErrors >= MaxConsecutiveProtocolErrors)
                        {
                            if (await TryWaitForModelAsync().ConfigureAwait(false))
                            {
                                consecutiveProtocolErrors = 0;
                                continue;
                            }

                            return new AgentRunResult(
                                "The model did not return anything usable after several attempts. "
                                + "That is usually a transient problem with the provider - try again, "
                                + "or switch model in Settings if it keeps happening.",
                                steps,
                                false,
                                false,
                                history);
                        }

                        history.Add(new AgentExchange(
                            new AgentToolCall("(invalid)", new Dictionary<string, string>()),
                            "Tool error: " + reply.ProtocolError));
                        continue;
                    }

                    consecutiveProtocolErrors = 0;

                    if (reply.Call == null)
                    {
                        string answer = reply.FinalText ?? string.Empty;

                        // A message that arrived while the model was writing this answer has not
                        // been seen yet; finishing now would silently drop the user's correction.
                        if (DeliverUserMessages(answer))
                            continue;

                        if (await SendBackIfUnfinishedAsync(answer).ConfigureAwait(false))
                            continue;

                        return new AgentRunResult(
                            string.IsNullOrWhiteSpace(answer) ? "Done." : answer.Trim(),
                            steps,
                            false,
                            false,
                            history);
                    }

                    AgentToolCall call = reply.Call;
                    bool notFinish = !string.Equals(call.Tool, AgentToolNames.Finish, StringComparison.OrdinalIgnoreCase);
                    bool saidInFull = false;
                    if (Said != null && notFinish && AgentNarration.ShouldShowInFull(reply.Said, answeringUser))
                    {
                        try { Said(reply.Said!); saidInFull = true; }
                        catch { /* a UI callback failure must never stop the run */ }
                    }
                    answeringUser = false;
                    if (Narrated != null && notFinish)
                    {
                        try { Narrated(saidInFull ? AgentNarration.FromCall(call) : reply.Narration ?? AgentNarration.FromCall(call)); }
                        catch { /* a UI callback failure must never stop the run */ }
                    }
                    if (string.Equals(call.Tool, AgentToolNames.Finish, StringComparison.OrdinalIgnoreCase))
                    {
                        string summary = call.Arg("summary");
                        if (DeliverUserMessages(summary))
                            continue;

                        // The finish tool used to skip every check a plain-text answer gets.
                        if (await SendBackIfUnfinishedAsync(summary).ConfigureAwait(false))
                            continue;

                        AddStep(new AgentStep(call, AgentPermission.Allow, AgentToolResult.Ok("done"), "finished"));
                        return new AgentRunResult(
                            string.IsNullOrWhiteSpace(summary) ? "Done." : summary,
                            steps,
                            false,
                            false,
                            history);
                    }

                    // update_plan is bookkeeping, handled here: it changes nothing on the machine,
                    // needs no approval and shows the user the plan. A few per run are free so a
                    // small step budget is not spent on it.
                    if (string.Equals(call.Tool, AgentToolNames.UpdatePlan, StringComparison.OrdinalIgnoreCase))
                    {
                        if (++planUpdatesInARow > MaxPlanUpdatesInARow)
                        {
                            NoteBlocked(call, AgentPermission.Allow,
                                "Blocked: the plan was just updated. Work on the current step now; update the plan again only after a step is done.",
                                "plan updated too often");
                            continue;
                        }

                        string planText = call.Arg("plan");
                        AgentToolResult planResult;
                        if (string.IsNullOrWhiteSpace(planText))
                        {
                            planResult = AgentToolResult.Ok("Current plan:\n" + Plan.Render());
                        }
                        else
                        {
                            AgentPlan? parsed = AgentPlan.TryParse(planText, call.Arg("explanation"), policy.MaxPlanItems, out string? planError);
                            if (parsed == null)
                            {
                                planResult = AgentToolResult.Fail(planError ?? "The plan could not be read.");
                            }
                            else
                            {
                                Plan = parsed;
                                planUpdatedThisRun = true;
                                stepsSincePlanUpdate = 0;
                                try { PlanChanged?.Invoke(parsed); }
                                catch { /* a UI callback failure must never stop the run */ }
                                planResult = AgentToolResult.Ok(parsed.DescribeUpdate());
                            }
                        }

                        AddStep(new AgentStep(call, AgentPermission.Allow, planResult, "plan"));
                        history.Add(new AgentExchange(call, planResult.ToObservation()));
                        if (freePlanUpdatesUsed < FreePlanUpdatesPerRun)
                        {
                            freePlanUpdatesUsed++;
                            step--;
                        }
                        continue;
                    }

                    planUpdatesInARow = 0;

                    if (AreCallsIdentical(call, lastToolCall))
                    {
                        consecutiveIdenticalCalls++;
                    }
                    else
                    {
                        consecutiveIdenticalCalls = 0;
                        lastToolCall = call;
                    }

                    if (consecutiveIdenticalCalls >= 3)
                    {
                        if (TryRecover($"{call.Tool} was sent again and again"))
                            continue;

                        return new AgentRunResult(
                            $"The agent was stopped because it repeatedly attempted the identical action ({call.DescribeShort()}) without making progress. If the desired files or folders already exist, review them or provide a refined instruction.",
                            steps,
                            false,
                            false,
                            history);
                    }

                    AgentPermissionDecision decision = commandReviewMode.HasValue
                        ? CommandSafetyReviewer.Evaluate(call, _scope, commandReviewMode.Value, _sessionAllowList)
                        : AgentPermissionPolicy.Evaluate(call, mode, _sessionAllowList);

                    if (decision.Permission == AgentPermission.Deny)
                    {
                        AddStep(new AgentStep(call, AgentPermission.Deny, null, decision.Reason));
                        history.Add(new AgentExchange(call, "Refused: " + decision.Reason));
                        continue;
                    }

                    // A question turn looks; it does not act. Without this a model asked "Is it
                    // done?" started editing and re-verifying the project instead of answering.
                    if (policy.AnswerOnly && !IsAllowedInAnswerOnlyTurn(call.Tool))
                    {
                        NoteBlocked(call, decision.Permission,
                            $"Blocked: the user asked a question, so this turn only answers it. {call.Tool} is not available here. "
                            + "Answer the question now in words, from what you already know. If one fact is truly missing, a single read_file, list_directory, search_text or check_background_task is allowed.",
                            "question turn: answer only");
                        continue;
                    }

                    if (policy.LimitFileInspection && call.Tool.Equals(AgentToolNames.ReadFile, StringComparison.OrdinalIgnoreCase))
                    {
                        string path = InspectionPath(call.Arg("path"));
                        // Only going over lines already shown counts. Paging forward through a long
                        // file is how it gets read at all: a logged run was told to read a 304-line
                        // handoff and was refused before reaching the end.
                        if (fileReads.TryGetValue(path, out AgentReadCoverage? coverage) && coverage.Rereads >= MaxRereads
                            && coverage.AlreadyShown(call.Arg("start_line"), call.Arg("line_count")))
                        {
                            NoteBlocked(call, decision.Permission,
                                "Blocked: these lines of this unchanged file have been shown several times already. Read a part you have not seen, or use search_text with a specific literal on the file path, then make a targeted fix. Do not reread the file through run_command or invent a diagnosis from an inconclusive check.",
                                "repeated file inspection");
                            continue;
                        }
                    }

                    if (string.Equals(call.Tool, AgentToolNames.TakeScreenshot, StringComparison.OrdinalIgnoreCase)
                        && (screenshotsSinceLastMutation >= 2 || totalScreenshots >= 4))
                    {
                        NoteBlocked(call, decision.Permission,
                            $"Blocked: Screenshot limit reached ({totalScreenshots} taken in this run, {screenshotsSinceLastMutation} since the last file change). take_screenshot already captures the app you name in its window argument without needing focus. Do NOT take more screenshots or run WScript.Shell/AppActivate — if a code fix is needed, use edit_file/write_file now; if the app works, stop calling tools and write your final Markdown summary immediately.",
                            "screenshot limit reached");
                        continue;
                    }

                    if ((string.Equals(call.Tool, AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(call.Tool, AgentToolNames.StartBackgroundTask, StringComparison.OrdinalIgnoreCase))
                        && IsUiFocusAutomationCommand(call.Arg("command"))
                        )
                    {
                        NoteBlocked(call, decision.Permission,
                            DesktopIsolationMessage,
                            "desktop window control blocked");
                        continue;
                    }

                    // A logged run sent 13 near-identical "msedge --headless --screenshot" commands,
                    // each with a slightly different path or flag, and every one timed out. The
                    // identical-call check never fired because no two were exactly alike.
                    if (string.Equals(call.Tool, AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase)
                        && timedOutCommandFamilies.TryGetValue(CommandFamily(call.Arg("command")), out int familyTimeouts)
                        && familyTimeouts >= MaxTimeoutsPerCommandFamily)
                    {
                        NoteBlocked(call, decision.Permission,
                            RepeatedTimeoutMessage(CommandFamily(call.Arg("command")), familyTimeouts),
                            "repeated timeouts blocked");
                        continue;
                    }

                    if (consecutiveIdenticalCalls == 2)
                    {
                        NoteBlocked(call, decision.Permission,
                            $"Repetitive action blocked: '{call.Tool}' with identical arguments was attempted 3 times in a row without making progress. Proceed immediately to creating or modifying files using write_file or finish.",
                            "repetition blocked");
                        continue;
                    }

                    // A run that built something and now keeps getting the same answers is circling.
                    // After this many such steps it is asked for its summary. Commands that return
                    // something new (SSH, builds, tests, git) are work and never count: counting
                    // every step without a file change ended real investigations half way.
                    if (policy.VerificationBudget > 0 && changedSomething && !IsProgressTool(call.Tool)
                        && stepsWithoutProgress >= policy.VerificationBudget)
                    {
                        // Ultra: a run that ends by running out of checking steps still gets its
                        // fresh review (a live run on 2026-11-24 ended this way and skipped it).
                        // Real findings reopen the run for fixing instead of closing it.
                        if (policy.Reviewer != null && reviewPasses == 0 && currentStep < stepLimit - 6)
                        {
                            reviewPasses++;
                            reportActivity?.Invoke("Reviewing the work with fresh eyes");
                            IReadOnlyList<string> issues;
                            try
                            {
                                issues = await policy.Reviewer(new AgentReviewRequest(goal, "(the agent was still checking its work)", changedFiles.ToList()), token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch
                            {
                                issues = [];
                            }
                            reportActivity?.Invoke(null);
                            if (issues.Count > 0)
                            {
                                stepsSinceLastChange = 0;
                                stepsWithoutProgress = 0;
                                AddStep(new AgentStep(call, decision.Permission, null, "review found problems"));
                                history.Add(new AgentExchange(call, "Blocked: that call did not run. " + AgentQualityGates.ReviewFindingsMessage(issues)));
                                continue;
                            }
                        }

                        wrapUpReason = $"{stepsWithoutProgress} steps brought nothing new";
                        NoteBlocked(call, decision.Permission,
                            $"Blocked: {stepsWithoutProgress} steps have brought nothing new, so the checking phase is over. Do not call another tool.",
                            "verification budget used up");
                        continue;
                    }

                    // Cycles that alternate (rewrite a file, rerun the same failing command,
                    // rewrite, rerun...) slip past the consecutive check above; a live run spent
                    // its whole 30-step budget that way. Count exact repeats across the run.
                    // A follow-up turn on 2026-11-24 spent its first five steps (about 90 s) on
                    // recall_context with different queries before touching the project. The
                    // archive does not change between those calls, so after a few in a row the
                    // model is told to act on what it already has.
                    if (call.Tool == AgentToolNames.RecallContext)
                    {
                        if (++recallsInARow > MaxRecallsInARow)
                        {
                            NoteBlocked(call, decision.Permission,
                                $"Blocked: recall_context has already been used {recallsInARow - 1} times in a row. The earlier context will not change. "
                                + "Act on what you have now: inspect the project files or continue the work.",
                                "recall limit");
                            continue;
                        }
                    }
                    else
                    {
                        recallsInARow = 0;
                    }

                    // A look at something that changes (the open browser page, a folder) is a new
                    // look once anything has run since. A live run (2026-11-26) inspected a page,
                    // clicked, and inspected again, and was stopped as "repeating" while working.
                    string signature = CallSignature(call);
                    if (IsStateObservation(call))
                        signature += "|after:" + worldChanges;
                    int seen = callCounts.TryGetValue(signature, out int previous) ? previous + 1 : 1;
                    callCounts[signature] = seen;
                    // Looking again (listing a folder, re-reading a file) is legitimate after
                    // changes, so read-only calls get more room than commands and writes.
                    int allowed = AgentToolNames.IsReadOnly(call.Tool) || IsStateObservation(call) ? MaxIdenticalCallsPerRun + 2 : MaxIdenticalCallsPerRun;
                    if (seen >= allowed + 2)
                    {
                        if (TryRecover($"{call.Tool} was sent again and again"))
                            continue;

                        return new AgentRunResult(
                            $"The agent was stopped because it kept repeating the same action ({call.DescribeShort()}) without making progress. "
                            + "Anything already done is listed above; a more specific instruction usually gets it unstuck.",
                            steps,
                            false,
                            false,
                            history);
                    }

                    if (seen > allowed)
                    {
                        NoteBlocked(call, decision.Permission,
                            $"Blocked: this exact {call.Tool} call has already been made {seen - 1} times in this task, and repeating it will not change the result. "
                            + "Use the earlier results: if a command keeps failing, try a different command or approach; if the work is done, give your final summary.",
                            "repetition blocked");
                        continue;
                    }

                    blockedInARow = 0;

                    if (decision.Permission == AgentPermission.Ask)
                    {
                        reportActivity?.Invoke("Waiting for approval");
                        AgentApprovalOutcome outcome;
                        try
                        {
                            outcome = await requestApproval(call, decision.Reason, token).ConfigureAwait(false);
                        }
                        finally
                        {
                            reportActivity?.Invoke(null);
                        }

                        if (outcome == AgentApprovalOutcome.Deny)
                        {
                            AddStep(new AgentStep(call, AgentPermission.Ask, null, "denied by the user"));
                            history.Add(new AgentExchange(
                                call,
                                "The user declined this step. Do not retry it; work around it or explain what you need."));
                            continue;
                        }

                        if (outcome == AgentApprovalOutcome.ApproveAlways
                            && (string.Equals(call.Tool, AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(call.Tool, AgentToolNames.StartBackgroundTask, StringComparison.OrdinalIgnoreCase)))
                        {
                            string key = AgentPermissionPolicy.AllowListKeyFor(call.Arg("command"));
                            if (key.Length > 0 && !_sessionAllowList.Contains(key))
                                _sessionAllowList.Add(key);
                        }
                    }

                    reportActivity?.Invoke(call.DescribeShort());
                    var toolTimer = System.Diagnostics.Stopwatch.StartNew();
                    AgentToolResult result;
                    try
                    {
                        result = await _executor.ExecuteAsync(call, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        reportActivity?.Invoke(null);
                    }

                    AddStep(new AgentStep(call, decision.Permission, result, decision.Reason, toolTimer.ElapsedMilliseconds));
                    if (IsCommandTimeout(call, result))
                    {
                        string family = CommandFamily(call.Arg("command"));
                        if (family.Length > 0)
                            timedOutCommandFamilies[family] = timedOutCommandFamilies.GetValueOrDefault(family) + 1;
                    }
                    if (!AgentToolNames.IsReadOnly(call.Tool) && !IsStateObservation(call))
                        worldChanges++;
                    if (result.Succeeded && call.Tool.Equals(AgentToolNames.ReadFile, StringComparison.OrdinalIgnoreCase))
                    {
                        string path = InspectionPath(call.Arg("path"));
                        if (!fileReads.TryGetValue(path, out AgentReadCoverage? coverage))
                            fileReads[path] = coverage = new AgentReadCoverage();
                        coverage.Note(result.Output, call.Arg("line_count"));
                    }
                    if (result.Succeeded && IsProgressTool(call.Tool))
                    {
                        changedSomething = true;
                        stepsSinceLastChange = 0;
                        stepsWithoutProgress = 0;
                        advances++;
                        if (!call.Tool.Equals(AgentToolNames.StartBackgroundTask, StringComparison.OrdinalIgnoreCase))
                        {
                            fileReads.Remove(InspectionPath(call.Arg("path")));
                            string changedPath = call.Arg("path");
                            if (changedPath.Length > 0 && !changedFiles.Contains(changedPath, StringComparer.OrdinalIgnoreCase))
                                changedFiles.Add(changedPath);
                            checkedSinceLastChange = false;
                            changedSinceProjectCheck = true;
                        }
                    }
                    else
                    {
                        stepsSinceLastChange++;
                        if (result.Succeeded && AgentQualityGates.IsCheckTool(call.Tool))
                            checkedSinceLastChange = true;

                        // Something never seen before is progress; the same answer again is not.
                        // A new error is neither. A screenshot or an archive search always differs
                        // a little and changes nothing, so those never count as progress.
                        bool isNew = seenResults.Add(call.Tool + "|" + ResultFingerprint(result));
                        bool canBeProgress = call.Tool is not (AgentToolNames.TakeScreenshot or AgentToolNames.RecallContext);
                        if (isNew && canBeProgress && result.Succeeded)
                        {
                            stepsWithoutProgress = 0;
                            advances++;
                        }
                        else if (!isNew || !canBeProgress)
                            stepsWithoutProgress++;
                    }

                    if (result.Succeeded)
                    {
                        if (string.Equals(call.Tool, AgentToolNames.TakeScreenshot, StringComparison.OrdinalIgnoreCase))
                        {
                            screenshotsSinceLastMutation++;
                            totalScreenshots++;
                        }
                        else if (string.Equals(call.Tool, AgentToolNames.WriteFile, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(call.Tool, AgentToolNames.AppendFile, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(call.Tool, AgentToolNames.EditFile, StringComparison.OrdinalIgnoreCase))
                        {
                            screenshotsSinceLastMutation = 0;
                        }
                    }

                    string observation = result.ToObservation(policy.ObservationChars);
                    if (reply.ObservationNote is { Length: > 0 } observationNote)
                        observation = observationNote + "\n" + observation;
                    if (result.Succeeded)
                    {
                        string? churnNote = null;
                        if (call.Tool.Equals(AgentToolNames.WriteFile, StringComparison.OrdinalIgnoreCase)
                            || call.Tool.Equals(AgentToolNames.EditFile, StringComparison.OrdinalIgnoreCase))
                        {
                            churnNote = churn.NoteChange(call.Arg("path"));
                        }
                        else if (call.Tool.Equals(AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase))
                        {
                            string command = call.Arg("command");
                            IReadOnlyList<string> written = AgentChurn.FilesWrittenByCommand(command);
                            foreach (string file in written)
                                churnNote ??= churn.NoteChange(file);
                            if (written.Count == 0 && AgentChurn.IsFileReadingCommand(command))
                            {
                                // Each shell command costs a PowerShell start and a model turn.
                                if (!shellReadTipShown)
                                {
                                    shellReadTipShown = true;
                                    observation += "\n[TIP: read_file, search_text and list_directory read and search files without starting PowerShell, "
                                        + "and edit_file changes a few lines in place. Use them instead of Select-String, Get-Content or inline scripts.]";
                                }
                            }
                            else if (written.Count == 0)
                            {
                                churn.NoteCheck();
                            }
                        }
                        else if (call.Tool.Equals(AgentToolNames.TakeScreenshot, StringComparison.OrdinalIgnoreCase)
                            || call.Tool.Equals(AgentToolNames.BrowserControl, StringComparison.OrdinalIgnoreCase)
                            || call.Tool.Equals(AgentToolNames.CheckBackgroundTask, StringComparison.OrdinalIgnoreCase))
                        {
                            churn.NoteCheck();
                        }
                        if (churnNote != null)
                            observation += churnNote;
                    }
                    if (consecutiveIdenticalCalls == 1)
                    {
                        observation += "\n[WARNING: You executed the identical tool call with the identical arguments twice in a row. Do not repeat this action again. If the desired folder or state already exists, proceed immediately to writing files using write_file.]";
                    }
                    if (_maxSteps >= 3 && step == stepLimit - 2
                        && (autonomy == null || extensions >= autonomy.BudgetExtensions))
                    {
                        observation += policy.AnswerOnly
                            ? "\n[LAST CHECK USED: Do NOT call any more tools. Answer the user's question now, in words.]"
                            : "\n[FINAL STEP WARNING: You have only 1 step left in your step budget. Do NOT call any more tools — reply on your next turn with your complete, structured Markdown summary of everything accomplished.]";
                    }
                    else if (policy.VerificationBudget > 0 && changedSomething && !IsProgressTool(call.Tool)
                        && stepsWithoutProgress == Math.Max(2, policy.VerificationBudget - 3))
                    {
                        observation += $"\n[WRAP-UP WARNING: {stepsWithoutProgress} steps have brought nothing new. If the work is verified, stop calling tools and write your final Markdown summary now. If something is actually broken, fix it or try a different approach. Only {policy.VerificationBudget - stepsWithoutProgress} more such steps are allowed.]";
                    }
                    else if (policy.VerificationBudget > 0 && changedSomething && stepsSinceLastChange > 0
                        && stepsSinceLastChange % (policy.VerificationBudget * 2) == 0)
                    {
                        observation += $"\n[CHECK-IN: {stepsSinceLastChange} steps since the last file change. If the work is finished and checked, give your final summary now; if work remains, carry on with it.]";
                    }
                    else if (policy.ExplorationBudget > 0 && !changedSomething && !explorationNudged
                        && steps.Count >= policy.ExplorationBudget)
                    {
                        explorationNudged = true;
                        observation += AgentQualityGates.ExplorationNudge(steps.Count);
                    }

                    // Claude Code re-shows a stale todo list; models forget the plan they wrote.
                    if (Plan.HasOpenItems && ++stepsSincePlanUpdate % PlanReminderInterval == 0)
                        observation += Plan.StaleReminder(stepsSincePlanUpdate);
                    history.Add(new AgentExchange(call, observation, result.ImageDataUrl));
                }
            }
            catch (OperationCanceledException)
            {
                reportActivity?.Invoke(null);
                return new AgentRunResult("Stopped.", steps, false, true, history);
            }

            // The run is out of room (or was told to stop checking). It still owes the user an
            // account of what it did: one last turn is spent asking for the summary, and if the
            // model answers with yet another tool call Axiom writes the summary from the steps.
            bool hitStepLimit = wrapUpReason == null;
            string? closing = await RequestClosingSummaryAsync(
                goal, model, history, reportActivity, token, policy,
                hitStepLimit ? $"You have used all {stepLimit} steps available for this turn" : $"This turn is being closed because {wrapUpReason}")
                .ConfigureAwait(false);
            if (closing == CancelledMarker)
                return new AgentRunResult("Stopped.", steps, false, true, history);

            reportActivity?.Invoke(null);
            string fallback = AgentFollowUp.BuildStepLimitSummary(steps, stepLimit);
            if (!hitStepLimit)
            {
                // Not a ceiling: the work is most likely done and the model was only circling.
                return new AgentRunResult(
                    string.IsNullOrWhiteSpace(closing)
                        ? fallback.Replace($"I reached the {stepLimit}-step limit for this model before finishing. Ask me to continue if the work so far looks right.",
                            $"I stopped here because {wrapUpReason}. This is what the run did:", StringComparison.Ordinal)
                        : closing!,
                    steps,
                    false,
                    false,
                    history);
            }

            return new AgentRunResult(
                string.IsNullOrWhiteSpace(closing)
                    ? fallback
                    : $"I reached the {stepLimit}-step limit for this model before finishing. Ask me to continue if the work so far looks right.\n\n{closing}",
                steps,
                true,
                false,
                history);
        }

        private const string CancelledMarker = "\u0001cancelled";

        private string InspectionPath(string requested)
        {
            try
            {
                return System.IO.Path.GetFullPath(System.IO.Path.Combine(_scope.WorkingDirectory,
                    Environment.ExpandEnvironmentVariables(requested.Trim().Trim('"'))));
            }
            catch { return requested; }
        }

        /// <summary>How many refused tool calls in a row end the tool-calling part of a run.</summary>
        private const int MaxBlockedCallsInARow = 3;

        /// <summary>Reads that showed nothing new before a file's seen lines are refused.</summary>
        private const int MaxRereads = 6;

        /// <summary>A result with its timing removed, so an identical answer compares equal.</summary>
        private static string ResultFingerprint(AgentToolResult result) =>
            System.Text.RegularExpressions.Regex.Replace(
                result.Succeeded ? result.Output : "ERROR: " + result.Error, @"Duration: \d+ms|\(\d+ms\)", string.Empty);
        internal const int MaxRecallsInARow = 3;

        /// <summary>The pseudo-tool name the closing-summary request is recorded under.</summary>
        internal const string WrapUpTool = "(wrap_up)";

        /// <summary>
        /// Asks the model, once, for its final summary with no further tool calls.
        /// Returns null when it did not produce one.
        /// </summary>
        private static async Task<string?> RequestClosingSummaryAsync(
            string goal,
            IAgentModel model,
            List<AgentExchange> history,
            AgentActivityReporter? reportActivity,
            CancellationToken token,
            AgentTurnPolicy policy,
            string reason)
        {
            history.Add(new AgentExchange(
                new AgentToolCall(WrapUpTool, new Dictionary<string, string>()),
                policy.AnswerOnly
                    ? $"{reason}. Do NOT call a tool. Answer the user's question now, in words, from what you know."
                    : $"{reason}. Do NOT call a tool — no tool call will be run. Reply now with your final Markdown summary of THIS turn only: "
                      + "(1) what you built or changed, (2) the exact files created or edited, (3) what you checked and what it showed, "
                      + "(4) what is still unfinished or unverified, and (5) how to run it."));

            reportActivity?.Invoke("Writing the summary");
            try
            {
                AgentModelReply reply = await model.NextAsync(goal, history, token).ConfigureAwait(false);
                if (reply.ProtocolError != null)
                    return null;
                if (reply.Call == null)
                    return string.IsNullOrWhiteSpace(reply.FinalText) ? null : reply.FinalText.Trim();
                if (string.Equals(reply.Call.Tool, AgentToolNames.Finish, StringComparison.OrdinalIgnoreCase))
                {
                    string summary = reply.Call.Arg("summary");
                    return string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();
                }

                return null;
            }
            catch (OperationCanceledException)
            {
                return CancelledMarker;
            }
            catch
            {
                // A summary is a courtesy; a failed request for one must not lose the run.
                return null;
            }
            finally
            {
                reportActivity?.Invoke(null);
            }
        }

        /// <summary>Tools that change the project, as opposed to looking at it.</summary>
        internal static bool IsProgressTool(string? tool) =>
            string.Equals(tool, AgentToolNames.WriteFile, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tool, AgentToolNames.AppendFile, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tool, AgentToolNames.EditFile, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tool, AgentToolNames.StartBackgroundTask, StringComparison.OrdinalIgnoreCase);

        /// <summary>What a turn that only answers a question may still call.</summary>
        internal static bool IsAllowedInAnswerOnlyTurn(string? tool) =>
            string.Equals(tool, AgentToolNames.ReadFile, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tool, AgentToolNames.ListDirectory, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tool, AgentToolNames.FindFiles, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tool, AgentToolNames.SearchText, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tool, AgentToolNames.CheckBackgroundTask, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tool, AgentToolNames.UseSkill, StringComparison.OrdinalIgnoreCase)
            || string.Equals(tool, AgentToolNames.Finish, StringComparison.OrdinalIgnoreCase);

        private static readonly System.Text.RegularExpressions.Regex SleepOnlyCommandRegex = new(
            @"^\s*(?:Start-Sleep|sleep|timeout)\b[^;|&]*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>A command that does nothing but wait. All of them count as one repeated call.</summary>
        internal static bool IsSleepOnlyCommand(string? command) =>
            !string.IsNullOrWhiteSpace(command) && SleepOnlyCommandRegex.IsMatch(command);

        internal const int MaxTimeoutsPerCommandFamily = 2;

        internal static bool IsCommandTimeout(AgentToolCall call, AgentToolResult result) =>
            !result.Succeeded
            && string.Equals(call.Tool, AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase)
            && (result.Error ?? string.Empty).StartsWith("The command timed out", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The program a command runs, plus its subcommand when it has one ("npm|run",
        /// "dotnet|build", "msedge"). Paths, quotes, flags and arguments are left out, so
        /// variations of the same stuck command count together.
        /// </summary>
        internal static string CommandFamily(string? command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return string.Empty;

            var tokens = System.Text.RegularExpressions.Regex.Matches(command.Trim(), "\"[^\"]*\"|'[^']*'|\\S+")
                .Select(m => m.Value.Trim('"', '\''))
                .Where(t => t.Length > 0 && t != "&" && t != ".")
                .ToList();
            if (tokens.Count == 0)
                return string.Empty;

            string program = tokens[0].Replace('/', '\\');
            int slash = program.LastIndexOf('\\');
            if (slash >= 0)
                program = program[(slash + 1)..];
            program = System.Text.RegularExpressions.Regex.Replace(program, "\\.(exe|cmd|bat|ps1)$", string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase).ToLowerInvariant();
            if (program.Length == 0)
                return string.Empty;

            if (tokens.Count > 1)
            {
                string next = tokens[1];
                if (System.Text.RegularExpressions.Regex.IsMatch(next, "^[A-Za-z][A-Za-z0-9_-]{1,24}$"))
                    return program + "|" + next.ToLowerInvariant();
            }

            return program;
        }

        internal static string RepeatedTimeoutMessage(string family, int timeouts)
        {
            string program = family.Split('|')[0];
            bool browser = program is "msedge" or "chrome" or "chromium" or "firefox" or "brave";
            return $"Blocked: '{family.Replace('|', ' ')}' has timed out {timeouts} times in this run, with small changes each time. "
                + (browser
                    ? "Do not launch a browser from run_command again. To see a page, use take_screenshot with url set to its file:/// or http address; it renders in a background browser."
                    : "Do not run it again with small tweaks. If it is a server or watcher, use start_background_task; otherwise find out why it hangs (read its config or logs) or take a different approach.");
        }

        /// <summary>The pseudo-tool name a user's mid-run message is recorded under in the history.</summary>
        internal const string UserMessageTool = "(user)";

        /// <summary>The pseudo-tool name a background wake/completion notification is recorded under.</summary>
        internal const string BackgroundWakeTool = "(background_wake)";

        private static string Clip(string text, int max) =>
            text.Length <= max ? text : text[..max] + "…";

        /// <summary>Commands the user chose to stop being asked about during this run.</summary>
        public IReadOnlyList<string> SessionAllowList => _sessionAllowList;

        internal const string DesktopIsolationMessage =
            "Blocked: Agent Access commands must not hide, minimize, close, reposition, or focus desktop windows (including Axiom). "
            + "Do not use WScript.Shell, AppActivate, SendKeys or native window-control APIs. "
            + "For a generated page, use take_screenshot with url set to its file:/// or HTTP URL; it renders in a background browser and appears inside Axiom. "
            + "For an existing app, use take_screenshot with window set to its title. Neither requires changing focus. Desktop input belongs to explicit @ComputerUse sessions.";

        internal static bool IsUiFocusAutomationCommand(string? command) =>
            !string.IsNullOrWhiteSpace(command)
            && System.Text.RegularExpressions.Regex.IsMatch(command,
                @"\b(?:WScript\.Shell|AppActivate|SendKeys|ShowWindow(?:Async)?|SetForegroundWindow|SetWindowPlacement|SetWindowPos|BringWindowToTop|SwitchToThisWindow|ShowDesktop|ToggleDesktop|MinimizeAll|CloseMainWindow|SendInput|mouse_event|keybd_event)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        internal static string CallSignature(AgentToolCall call)
        {
            if (string.Equals(call.Tool, AgentToolNames.TakeScreenshot, StringComparison.OrdinalIgnoreCase))
                return AgentToolNames.TakeScreenshot;
            if (string.Equals(call.Tool, AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase)
                && IsUiFocusAutomationCommand(call.Arg("command")))
                return "run_command|ui_focus_automation";
            // Waiting 2 seconds and waiting 3 seconds are the same non-action.
            if (string.Equals(call.Tool, AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase)
                && IsSleepOnlyCommand(call.Arg("command")))
                return "run_command|sleep";

            return call.Tool.ToLowerInvariant() + "|" + string.Join("|", call.Arguments
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => pair.Key.ToLowerInvariant() + "=" + pair.Value));
        }

        /// <summary>
        /// Calls that only look at something that can change between steps: the open browser
        /// page, a folder listing, background task status.
        /// </summary>
        internal static bool IsStateObservation(AgentToolCall call)
        {
            if (string.Equals(call.Tool, AgentToolNames.ListDirectory, StringComparison.OrdinalIgnoreCase)
                || string.Equals(call.Tool, AgentToolNames.CheckBackgroundTask, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.Equals(call.Tool, AgentToolNames.BrowserControl, StringComparison.OrdinalIgnoreCase))
                return false;
            string action = call.Arg("action").Trim().ToLowerInvariant();
            return action is "inspect" or "status" or "detect"
                || (action is "read" or "read_page" or "fetch" && string.IsNullOrWhiteSpace(call.Arg("url")));
        }

        internal static bool AreCallsIdentical(AgentToolCall? a, AgentToolCall? b)
        {
            if (a == null || b == null)
                return false;
            if (!string.Equals(a.Tool, b.Tool, StringComparison.OrdinalIgnoreCase))
                return false;
            if (a.Arguments.Count != b.Arguments.Count)
                return false;
            foreach (var kvp in a.Arguments)
            {
                if (!b.Arguments.TryGetValue(kvp.Key, out string? val) || !string.Equals(kvp.Value, val, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }
    }
}
