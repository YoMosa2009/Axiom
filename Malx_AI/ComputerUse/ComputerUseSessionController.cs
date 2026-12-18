using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Malx_AI.ComputerUse
{
    internal sealed class ComputerUseSessionRequest
    {
        public required string Goal { get; init; }
        public required Window HostWindow { get; init; }
        public required ComputerUseMode InitialMode { get; init; }
        public required string ActingModelLabel { get; init; }
        public required string ExecutionSurface { get; init; }
        public required Func<string, string, ComputerUseCapture, CancellationToken, Task<string>> InferAsync { get; init; }
        public required Func<string, string, ComputerUseCapture, CancellationToken, Task<string>> VerifyAsync { get; init; }
        public required Func<string, string, ComputerUseCapture, CancellationToken, Task<string>> PlanAsync { get; init; }
        public string NavigationContext { get; init; } = "";
        public string InitialApplication { get; init; } = "";
        public Action<string>? OnApplication { get; init; }
        public Action<string, string>? OnEvidence { get; init; }
        public Action<ComputerUseCapture>? OnCapture { get; init; }
        public Action<string>? OnChat { get; init; }
        public Action? OnStop { get; init; }
    }

    internal sealed class ComputerUseSessionResult
    {
        public bool Completed { get; init; }
        public string Summary { get; init; } = "";
        public int Steps { get; init; }
    }

    internal static partial class ComputerUseSessionController
    {
        private const int RepeatAbortCount = 3;
        // Outer watchdog only. The chat transport already enforces its own first-byte, idle and
        // no-content limits (and a local runner reports its own failures), so this must sit ABOVE
        // those to let the specific, actionable error surface first. A single turn may also spend
        // one format-recovery retry inside this budget. Too small a value here turns a healthy but
        // slow model into a permanent "interrupted" loop on modest hardware.
        private static readonly TimeSpan ModelTurnTimeout = TimeSpan.FromSeconds(240);

        // Planning sends no screenshot and caps its output at a couple of thousand tokens, so the
        // vision-sized budget above does not apply to it: a healthy plan comes back in seconds.
        // It is still above the transport's own 90s stall detection, so a stalled stream reports
        // its specific error first — this only bounds the case the transport cannot see, where the
        // server accepts the connection and never sends response headers at all. Nothing is
        // visible on screen during planning, so a long silent wait here reads as a dead app.
        private static readonly TimeSpan PlanningTurnTimeout = TimeSpan.FromSeconds(120);

        public static async Task<ComputerUseSessionResult> RunAsync(ComputerUseSessionRequest request, CancellationToken token)
        {
            try
            {
                var result = await RunCoreAsync(request, token).ConfigureAwait(true);
                await BackendLogService.LogEventAsync("ComputerUse.SessionEnded",
                    $"Completed:{result.Completed}; steps:{result.Steps}; {result.Summary}").ConfigureAwait(true);
                return result;
            }
            catch (Exception ex)
            {
                // Every session records how it ended, including the ways that were never meant to
                // happen. Without this an unhandled fault leaves the session log simply stopping
                // mid-run, and the only trace is in a separate error log — which is exactly how a
                // crash here read as "it just closed on its own".
                await BackendLogService.LogEventAsync("ComputerUse.SessionEnded",
                    $"Completed:False; ended by {ex.GetType().Name}: {ex.Message}").ConfigureAwait(true);
                throw;
            }
        }

        private static async Task<ComputerUseSessionResult> RunCoreAsync(ComputerUseSessionRequest request, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(request);
            // Keep the host visible throughout the session. Captures can read the external
            // work window behind it; only executing an action activates the target application.
            ComputerUseSessionWindow? hud = null;
            ComputerUsePointerWindow? pointer = null;
            ComputerUseScreenGlowWindow? glow = null;
            ComputerUseMode mode = request.InitialMode;
            // Instructions the user types into the panel while the session runs. They reach the
            // model on its next turn and stay in every later payload (see GoalWithUserNotes).
            var pendingUserMessages = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var userNotes = new List<string>();
            // Instructions (not questions) the user added while a task ran. The task's outcome plan
            // is fixed when it starts, so added work runs as the next task once this one finishes
            // instead of being dropped when the plan completes.
            var followUps = new List<string>();
            var finishedTasks = new List<string>();
            // The task being worked on: the request, then each follow-up or spoken next task.
            string activeGoal = request.Goal;
            int taskStartStep = 0;
            var transcript = new StringBuilder();
            int steps = 0;
            string summary = "Computer Use stopped.";

            try
            {
                hud = new ComputerUseSessionWindow();
                if (mode == ComputerUseMode.Autopilot)
                    hud.AutopilotModeRadio.IsChecked = true;
                else
                    hud.AskModeRadio.IsChecked = true;
                hud.ModeChanged += next => mode = next;
                hud.UserMessageSubmitted += text =>
                {
                    pendingUserMessages.Enqueue(text);
                    _ = BackendLogService.LogEventAsync("ComputerUse.UserMessage", Clip(text, 400));
                };
                hud.StopRequested += () =>
                {
                    try { request.OnStop?.Invoke(); } catch { }
                    try { request.OnChat?.Invoke("Computer Use stop requested."); } catch { }
                };
                hud.Show();
                glow = ComputerUseScreenGlowWindow.TryShow();
                pointer = new ComputerUsePointerWindow();
                pointer.Show();
                var cursor = ComputerUseNativeInput.GetCursor();
                pointer.PlaceAtScreen(cursor.X, cursor.Y);

                hud.SetStatus($"{request.ExecutionSurface} · {request.ActingModelLabel}");
                hud.AppendUserMessage(request.Goal);
                request.OnChat?.Invoke($"Computer Use started ({request.ExecutionSurface} / {request.ActingModelLabel}). Mode: {mode}.");

                string? lastObservation = null;
                ComputerUseAction? lastExecuted = null;
                var recentActions = new List<RecentAction>();
                // What the controller itself reported for the most recent executed action, kept
                // apart from lastObservation because that is rebuilt every turn.
                string lastActionResult = "";
                StepVerdict lastStepVerdict = StepVerdict.Confirmed;
                // An assessment is owed once per executed action. Re-running it on a turn where
                // nothing was sent costs a model request and, worse, used to overwrite the reason
                // an action had just been refused, so the model never learned why.
                bool assessmentDue = false;
                bool taskVisuallyComplete = false;
                string? trackedOutcome = null;
                var taskProgress = new ComputerUseTaskProgress();
                ComputerUseTaskContract? taskContract = null;
                string? pendingApplicationLaunch = null;
                bool applicationLaunchRecoveryRequired = false;
                int? pendingNewTabCount = null;
                bool separateTabRecoveryRequired = false;
                string? typedBrowserUrl = null;
                bool addressEntryExpected = false;
                string? pendingBrowserUrl = null;
                PendingActionEvidence? pendingActionEvidence = null;
                var executionLedger = new ComputerUseExecutionLedger();
                bool lastActionProducedVisualEvidence = true;
                // Whether the SCREEN changed, measured by the controller itself. Distinct from the
                // line above, which is whether the observer was willing to certify the expected
                // state. Conflating them made an unconfirmable-but-successful click — selecting a
                // small toolbar tool, whose only visible effect is a highlight — look like a
                // pointer that had missed, and three of those ended the session.
                bool screenChangedAfterLastAction = true;
                int repeatCount = 0;
                // Same target again with no outcome advancing, even though pixels changed. An
                // animated page defeats the screen-change test: owner logs show six clicks on the
                // same "Next" button, each "screen changed", none of them working.
                int sameTargetNoProgress = 0;
                int completedAtLastAction = 0;
                int turnsWithoutInput = 0;
                int inferenceFailures = 0;
                int actionsWithoutEffect = 0;
                int visionDetailLevel = 0;
                int turnsSinceDetailReduction = 0;
                int? lastKnownTabCount = null;
                int? tabCountBeforeAction = null;
                string? refusedOutcome = null;
                int outcomeRefusals = 0;
                // Ends the current task. Returns true when there is a next one to start in this same
                // session: work the user added while this one ran, or (in voice mode) the next
                // thing they say within a few minutes of being told it is done.
                async Task<bool> ContinueWithNextTaskAsync(string finished)
                {
                    while (pendingUserMessages.TryDequeue(out string? late))
                        followUps.Add(late);
                    string? next = followUps.Count > 0 ? string.Join("\n", followUps) : null;
                    if (next == null && hud.VoiceMode && !token.IsCancellationRequested)
                    {
                        hud.Say(finished);
                        hud.SetStatus("Done · listening for your next task");
                        DateTime until = DateTime.UtcNow.AddMinutes(3);
                        while (next == null && DateTime.UtcNow < until && !token.IsCancellationRequested && hud.VoiceMode)
                        {
                            if (pendingUserMessages.TryDequeue(out string? spoken))
                                next = spoken;
                            else
                                await Task.Delay(200, token).ConfigureAwait(true);
                        }
                        if (next == null && !token.IsCancellationRequested)
                            hud.AppendLog("No new task for 3 minutes, so this session has ended.");
                    }
                    if (string.IsNullOrWhiteSpace(next) || token.IsCancellationRequested)
                        return false;

                    finishedTasks.Add(finished);
                    followUps.Clear();
                    userNotes.Clear();
                    recentActions.Clear();
                    activeGoal = next + "\n\n(Earlier in this session: " + finished
                        + " Keep that work; do only what this new request still needs.)";
                    taskContract = null;
                    taskProgress = new ComputerUseTaskProgress();
                    taskVisuallyComplete = false;
                    trackedOutcome = null;
                    refusedOutcome = null;
                    outcomeRefusals = 0;
                    sameTargetNoProgress = 0;
                    completedAtLastAction = 0;
                    turnsWithoutInput = 0;
                    actionsWithoutEffect = 0;
                    repeatCount = 0;
                    assessmentDue = false;
                    taskStartStep = steps;
                    lastObservation = "[NEW TASK] The previous task is finished. Work on the new request now.";
                    hud.SetStatus("Next task");
                    hud.AppendLog("[NEXT TASK] " + next);
                    request.OnChat?.Invoke("Computer Use next task: " + next);
                    await BackendLogService.LogEventAsync("ComputerUse.NextTask", Clip(next, 400)).ConfigureAwait(true);
                    return true;
                }

                string Combined(string last) => finishedTasks.Count == 0
                    ? last
                    : string.Join(" ", finishedTasks.Select((t, i) => $"Task {i + 1}: {t}")) + $" Task {finishedTasks.Count + 1}: {last}";

                while (!token.IsCancellationRequested && steps - taskStartStep < MaxSteps)
                {
                    if (++turnsWithoutInput > 5)
                    {
                        summary = "Computer Use stopped without completing the task after five turns without desktop input. " + lastObservation;
                        return new ComputerUseSessionResult { Completed = false, Summary = summary, Steps = steps };
                    }
                    steps++;
                    try
                    {
                    hud.SetStatus($"Step {steps}/{MaxSteps} · capturing");
                    ComputerUseCapture capture = ComputerUseScreenCapture.CaptureDesktopForApplication(
                        visionDetailLevel, lastExecuted == null ? request.InitialApplication : "", hud, pointer);
                    request.OnCapture?.Invoke(capture);
                    if (!string.IsNullOrWhiteSpace(capture.ForegroundProcessName)
                        && (lastExecuted != null || !string.IsNullOrWhiteSpace(request.InitialApplication)))
                        request.OnApplication?.Invoke(capture.ForegroundProcessName);
                    if (taskContract == null)
                    {
                        hud.BeginWait("Defining requested outcomes");
                        // Recorded before the call, so a turn that never comes back leaves a trace
                        // instead of an unexplained gap between session start and nothing at all.
                        await BackendLogService.LogEventAsync("ComputerUse.PlanStarted", activeGoal).ConfigureAwait(true);
                        ComputerUsePlanning.Result plan;
                        try
                        {
                            plan = await ComputerUsePlanning.CreateAsync(activeGoal, request.NavigationContext,
                                (system, payload, ct) => InferTurnWithTimeoutAsync(request, system, payload, capture, ct, planning: true),
                                token, async (attempt, error, raw) =>
                                {
                                    hud.BeginWait(attempt < 3 ? $"Correcting outcome plan ({attempt + 1}/3)" : "Outcome planning failed");
                                    hud.AppendLog($"Plan attempt {attempt}: {error}");
                                    await BackendLogService.LogEventAsync("ComputerUse.PlanRejected",
                                        $"Attempt {attempt}: {error}\nResponse: {raw[..Math.Min(raw.Length, 16000)]}").ConfigureAwait(true);
                                }).ConfigureAwait(true);
                        }
                        finally
                        {
                            hud.EndWait();
                        }
                        taskContract = plan.Contract;
                        if (taskContract == null)
                        {
                            string failure = ComputerUsePlanning.IsPlannerRefusal(plan.Error)
                                ? "Computer Use needs a clearer request before it starts: "
                                  + plan.Error[ComputerUsePlanning.PlannerRefusalPrefix.Length..].Trim()
                                  + " Say exactly what to open or do, then try again. No desktop input was sent."
                                : $"Computer Use could not start after {plan.Attempts} planning attempts: {plan.Error} No desktop input was sent.";
                            hud.AppendLog(failure);
                            return new ComputerUseSessionResult { Completed = false, Steps = steps,
                                Summary = failure };
                        }
                        taskProgress = taskContract!.Progress(taskProgress.Completed);
                        // A salvaged plan runs, but never silently: if coverage of the request
                        // could not be fully established, the user is told before anything happens.
                        if (!string.IsNullOrWhiteSpace(plan.Warning))
                        {
                            hud.AppendLog("[PLAN WARNING] " + plan.Warning);
                            request.OnChat?.Invoke("Computer Use plan warning: " + plan.Warning);
                        }

                        hud.AppendLog(taskContract.Describe());
                        await BackendLogService.LogEventAsync("ComputerUse.Plan", plan.RawPlan).ConfigureAwait(true);
                        request.OnEvidence?.Invoke("plan", plan.RawPlan);
                        // Planning may take time. Refresh the screen before asking for input.
                        continue;
                    }
                    if (capture.BrowserState?.HasTabTelemetry == true)
                    {
                        int observedTabCount = capture.BrowserState.TabCount;
                        // Say so plainly when a tab appears, however it was opened. Without this a
                        // tab created by clicking "+" at coordinates goes uncredited, the model
                        // reads its own successful action as a failure, and opens another one.
                        if (tabCountBeforeAction is int before && observedTabCount > before)
                        {
                            string tabObservation = $"[BROWSER VERIFIED] A new tab is open (tab count went from {before} to {observedTabCount}). Do not open another.";
                            lastObservation = string.IsNullOrWhiteSpace(lastObservation)
                                ? tabObservation
                                : lastObservation + "\n" + tabObservation;
                            hud.AppendLog(tabObservation);
                            separateTabRecoveryRequired = false;
                            pendingNewTabCount = null;
                        }

                        lastKnownTabCount = observedTabCount;
                        tabCountBeforeAction = null;
                    }
                    pointer.PlaceAtScreen(ComputerUseNativeInput.GetCursor().X, ComputerUseNativeInput.GetCursor().Y);
                    glow?.CoverScreen(capture.ScreenX, capture.ScreenY, capture.ScreenWidth, capture.ScreenHeight);

                    string applicationVerification = ReconcileApplicationLaunch(
                        capture,
                        ref pendingApplicationLaunch,
                        ref applicationLaunchRecoveryRequired,
                        ref taskProgress);
                    if (!string.IsNullOrWhiteSpace(applicationVerification))
                    {
                        lastObservation = string.IsNullOrWhiteSpace(lastObservation)
                            ? applicationVerification
                            : lastObservation + "\n" + applicationVerification;
                        hud.AppendLog(applicationVerification);
                    }

                    string verification = ReconcileBrowserState(
                        capture,
                        ref pendingNewTabCount,
                        ref pendingBrowserUrl,
                        ref separateTabRecoveryRequired,
                        ref taskProgress,
                        taskContract);
                    if (!string.IsNullOrWhiteSpace(verification))
                    {
                        lastObservation = string.IsNullOrWhiteSpace(lastObservation)
                            ? verification
                            : lastObservation + "\n" + verification;
                        hud.AppendLog(verification);
                    }

                    ComputerUseTaskContract.Outcome? completedOutcome = taskContract.Current;
                    string outcomeObservation = taskContract.ObserveCurrentOutcome(capture);
                    // The work log and the no-effect count belong to one outcome. Carrying them
                    // into the next would charge it with the previous outcome's misses.
                    if (!string.Equals(trackedOutcome, taskContract.Current?.Description, StringComparison.Ordinal))
                    {
                        trackedOutcome = taskContract.Current?.Description;
                        recentActions.Clear();
                        actionsWithoutEffect = 0;
                    }
                    if (!string.IsNullOrWhiteSpace(outcomeObservation))
                    {
                        if (outcomeObservation.StartsWith("[OUTCOME VERIFIED]", StringComparison.Ordinal))
                        {
                            if (completedOutcome != null)
                            {
                                taskProgress = AddVerifiedCompletion(taskProgress, completedOutcome.Description);
                                // A desktop outcome has no destination; "Opened " alone landed in the completed list.
                                if (!string.IsNullOrWhiteSpace(completedOutcome.Destination))
                                    taskProgress = AddVerifiedCompletion(taskProgress, "Opened " + completedOutcome.Destination);
                            }

                            taskProgress = taskContract.Progress(taskProgress.Completed);
                            // The destination is settled, so any half-entered address for it is
                            // stale bookkeeping that would otherwise block the next outcome.
                            typedBrowserUrl = null;
                            pendingBrowserUrl = null;
                            addressEntryExpected = false;
                            await BackendLogService.LogEventAsync("ComputerUse.Outcome",
                                $"Step {steps}; accepted=True (controller evidence); {outcomeObservation}\n{taskContract.Describe()}").ConfigureAwait(true);
                        }

                        lastObservation = string.IsNullOrWhiteSpace(lastObservation)
                            ? outcomeObservation
                            : lastObservation + "\n" + outcomeObservation;
                        hud.AppendLog(outcomeObservation);
                    }

                    // Every requested outcome has been verified from real evidence at the moment it
                    // happened, so the task is done and the session ends here. It must NOT wait for
                    // the model to volunteer "done" and then have that judged by an observer: one
                    // screenshot shows one tab, so a finished multi-tab request reads as unfinished
                    // forever, and a completed run loops on "task complete / not complete" instead
                    // of stopping.
                    if (taskContract.Complete)
                    {
                        summary = taskProgress.Completed.Count > 0
                            ? "Computer Use finished every requested outcome: " + string.Join("; ", taskProgress.Completed)
                            : "Computer Use finished every requested outcome.";
                        hud.SetStatus("Done");
                        hud.AppendLog(summary);
                        await BackendLogService.LogEventAsync("ComputerUse.TaskComplete",
                            $"Step {steps}; {summary}").ConfigureAwait(true);
                        if (await ContinueWithNextTaskAsync(summary).ConfigureAwait(true))
                            continue;
                        return new ComputerUseSessionResult { Completed = true, Summary = Combined(summary), Steps = steps };
                    }

                    string actionEvidence = ReconcileActionEvidence(capture, ref pendingActionEvidence, executionLedger, ref screenChangedAfterLastAction);
                    lastActionProducedVisualEvidence = screenChangedAfterLastAction;
                    if (!string.IsNullOrWhiteSpace(actionEvidence))
                    {
                        lastObservation = string.IsNullOrWhiteSpace(lastObservation)
                            ? actionEvidence
                            : lastObservation + "\n" + actionEvidence;
                        hud.AppendLog(actionEvidence);
                    }

                    if (executionLedger.State != ComputerUseActionEvidenceState.None && assessmentDue)
                    {
                        assessmentDue = false;
                        taskVisuallyComplete = false;
                        hud.BeginWait($"Step {steps}/{MaxSteps} · verifying visible outcome");
                        // The observer is told never to override an unresolved controller
                        // constraint, so only constraints bearing on the CURRENT outcome may be
                        // shown to it. A pending browser navigation belonging to a later outcome
                        // otherwise suppresses completion of an application launch that is plainly
                        // done, and the contract stalls there for the rest of the run.
                        string assessmentConstraints = taskContract.Describe()
                            + "\n" + applicationVerification
                            + (taskContract.Current?.Kind == "browser" ? "\n" + verification : "");
                        string assessmentRaw = await InferTurnWithTimeoutAsync(request,
                                ComputerUseVisualAssessment.SystemPrompt,
                                ComputerUseVisualAssessment.BuildPayload(activeGoal, taskProgress, capture,
                                    executionLedger, assessmentConstraints, lastActionResult,
                                    recentActions.Select(action => action.Render()).ToList()),
                                capture, token, verification: true).ConfigureAwait(true);
                        hud.EndWait();
                        var assessment = ComputerUseVisualAssessment.Parse(assessmentRaw);
                        // An unconfirmed tab only blocks completion when an outcome actually
                        // requires a separate tab. Otherwise it is bookkeeping for a tab the model
                        // opened on its own, and letting it gate completion strands every outcome
                        // behind an action the task never asked for.
                        bool unresolved = applicationLaunchRecoveryRequired || separateTabRecoveryRequired
                            || (pendingNewTabCount.HasValue && taskContract.Current?.SeparateTab == true)
                            || !string.IsNullOrWhiteSpace(pendingBrowserUrl)
                            || capture.BrowserState?.IsErrorPage == true;
                        // Judged once per executed action (actionEvidence is only present on the
                        // turn right after one), from the strongest evidence available: what the
                        // controller measured, then what the observer saw, then whether the screen
                        // reacted at all. See JudgeStep for why the observer alone is not enough.
                        if (!string.IsNullOrWhiteSpace(actionEvidence))
                        {
                            lastStepVerdict = JudgeStep(lastActionResult, screenChangedAfterLastAction,
                                assessment.ActionSucceeded && !unresolved);
                            if (lastStepVerdict == StepVerdict.Confirmed)
                                executionLedger.AssessExpectedState(true, FirstNonEmpty(assessment.Evidence, lastActionResult));
                            else if (lastStepVerdict == StepVerdict.Delivered)
                                executionLedger.MarkDelivered();
                            else
                                executionLedger.AssessExpectedState(false, assessment.Evidence);

                            if (recentActions.Count > 0)
                                recentActions[^1] = recentActions[^1] with { Verdict = VerdictWord(lastStepVerdict) };

                            if (lastStepVerdict != StepVerdict.NoEffect)
                                actionsWithoutEffect = 0;
                            else if (++actionsWithoutEffect >= 6)
                                return new ComputerUseSessionResult { Completed = false, Steps = steps,
                                    Summary = "Computer Use stopped after six actions in a row that changed nothing on screen. " + assessment.Evidence };
                        }

                        lastActionProducedVisualEvidence = lastStepVerdict != StepVerdict.NoEffect;
                        lastObservation = DescribeStepVerdict(lastStepVerdict, executionLedger.ActionLabel)
                            + (string.IsNullOrWhiteSpace(lastActionResult) ? "" : "\n" + lastActionResult)
                            + (string.IsNullOrWhiteSpace(assessment.Evidence) ? "" : "\n[WHAT THE SCREENSHOT SHOWS] " + assessment.Evidence)
                            + (unresolved ? "\nController constraints remain unresolved; no completion accepted." : "");
                        hud.AppendLog(lastObservation);
                        await BackendLogService.LogEventAsync("ComputerUse.StepVerdict",
                            $"Step {steps}; {executionLedger.ActionLabel}; verdict:{lastStepVerdict}; screenChanged:{screenChangedAfterLastAction}; observer:{assessment.ActionSucceeded}; noEffectStreak:{actionsWithoutEffect}").ConfigureAwait(true);
                        var requiredOutcome = taskContract.Current;
                        if (!unresolved && string.IsNullOrWhiteSpace(typedBrowserUrl) && requiredOutcome != null)
                        {
                            bool accepted = taskContract.TryComplete(capture, assessment, out string outcomeEvidence);
                            if (accepted)
                            {
                                refusedOutcome = null;
                                outcomeRefusals = 0;
                            }
                            else
                            {
                                if (!string.Equals(refusedOutcome, requiredOutcome.Description, StringComparison.Ordinal))
                                {
                                    refusedOutcome = requiredOutcome.Description;
                                    outcomeRefusals = 0;
                                }

                                // The destination is confirmed loaded and the observer still will
                                // not sign the outcome off. Repeating the navigation cannot change
                                // that, and silently retrying it forever is what a stalled run
                                // looks like from outside. Name the situation so the agent can
                                // either do what remains or finish the outcome as blocked.
                                if (++outcomeRefusals >= 4 && taskContract.CurrentDestinationReached)
                                {
                                    outcomeEvidence += "\n[OUTCOME STALLED] The required destination is confirmed loaded, "
                                        + $"but this outcome has not been accepted after {outcomeRefusals} checks. Do NOT navigate to it again. "
                                        + "If it requires anything beyond arriving, do that now; otherwise return done with outcome=blocked and say what is missing.";
                                    await BackendLogService.LogEventAsync("ComputerUse.OutcomeStalled",
                                        $"Step {steps}; refusals:{outcomeRefusals}; {taskContract.Describe()}\nAssessment: {assessment.Evidence}").ConfigureAwait(true);
                                }
                            }
                            hud.AppendLog(outcomeEvidence);
                            // The outcome check repeats the observer's description; say it once.
                            lastObservation += "\n" + (accepted || string.IsNullOrWhiteSpace(assessment.Evidence)
                                ? outcomeEvidence
                                : "[OUTCOME PROGRESS] The current outcome is not complete yet, which is expected while steps remain. Everything already done stays done — do not redo it. Do the next missing part now.");
                            if (accepted)
                            {
                                taskProgress = AddVerifiedCompletion(taskProgress, requiredOutcome.Description);
                                if (requiredOutcome.Kind == "browser")
                                    taskProgress = AddVerifiedCompletion(taskProgress, "Opened " + requiredOutcome.Destination);
                                taskProgress = taskContract.Progress(taskProgress.Completed);
                            }
                            await BackendLogService.LogEventAsync("ComputerUse.Outcome",
                                $"Step {steps}; accepted={accepted}; {outcomeEvidence}\n{taskContract.Describe()}").ConfigureAwait(true);
                        }
                        taskVisuallyComplete = !unresolved && assessment.TaskCompleted
                            && taskContract.Complete
                            && string.IsNullOrWhiteSpace(typedBrowserUrl)
                            && string.IsNullOrWhiteSpace(taskProgress.Current)
                            && string.IsNullOrWhiteSpace(taskProgress.Next) && taskProgress.Remaining.Count == 0;
                    }

                    bool newUserMessage = false;
                    bool askedQuestion = false;
                    while (pendingUserMessages.TryDequeue(out string? userMessage))
                    {
                        userNotes.Add(userMessage);
                        newUserMessage = true;
                        if (ComputerUseVoiceText.IsQuestion(userMessage))
                            askedQuestion = true;
                        else
                            followUps.Add(userMessage);
                    }
                    if (userNotes.Count > 6)
                        userNotes.RemoveRange(0, userNotes.Count - 6);
                    if (newUserMessage)
                    {
                        lastObservation = (lastObservation ?? "") + (askedQuestion
                            ? "\n[USER MESSAGE] The user just asked: \"" + userNotes[^1] + "\". Answer it in reply (one or two short sentences, from what you can see and have done), then carry on with the task."
                            : "\n[USER MESSAGE] The user just said: \"" + userNotes[^1] + "\". Follow it from this turn: a change to the current work overrides the original goal where they conflict; new work is done after the current task (the controller queues it). Say briefly in reply what you will do.");
                        turnsWithoutInput = 0;
                    }

                    string userPayload = BuildUserPayload(GoalWithUserNotes(activeGoal, userNotes), request.NavigationContext, capture,
                        taskContract.Describe() + "\n" + lastObservation,
                        recentActions.Select(action => action.Render()).ToList(), taskProgress, executionLedger, steps, mode);
                    hud.BeginWait($"Step {steps}/{MaxSteps} · thinking");
                    string raw;
                    try
                    {
                        raw = await InferTurnWithTimeoutAsync(
                            request,
                            BuildSystemPrompt(capture, mode),
                            userPayload,
                            capture,
                            token).ConfigureAwait(true);
                    }
                    finally
                    {
                        hud.EndWait();
                    }

                    inferenceFailures = 0;
                    // A turn completed at the reduced payload. Only climb back toward full detail
                    // after the provider has proven stable, so recovery never oscillates.
                    if (visionDetailLevel > 0 && ++turnsSinceDetailReduction >= 4)
                    {
                        visionDetailLevel--;
                        turnsSinceDetailReduction = 0;
                        hud.AppendLog($"Model stable again — restoring screenshot detail to {ComputerUseImageGeometry.MaxEdgeForDetailLevel(visionDetailLevel)}px.");
                    }
                    ComputerUseTurn turn = ComputerUseActionParser.Parse(raw);
                    if (!string.IsNullOrWhiteSpace(turn.Thinking))
                        hud.AppendThought(turn.Thinking);
                    if (!string.IsNullOrWhiteSpace(turn.Reply))
                    {
                        // Words for the user: shown in the panel, read aloud in voice mode, and
                        // copied to the Workplace run card.
                        hud.AppendReply(turn.Reply);
                        request.OnChat?.Invoke("Computer Use: " + turn.Reply);
                    }

                    // The session log recorded outcome checks but never the actions themselves, so a
                    // run that "did nothing" left no way to tell whether the model chose nothing,
                    // chose the wrong thing, or chose the right thing and was refused.
                    await BackendLogService.LogEventAsync("ComputerUse.Turn",
                        $"Step {steps}; parsed:{turn.Parsed}; chose: {(turn.Parsed ? turn.Action.ShortLabel : "(unparseable)")}"
                        + (turn.Parsed && turn.Action.Type == ComputerUseActionType.Drag
                            ? $" [{turn.Action.X},{turn.Action.Y} -> {turn.Action.X2},{turn.Action.Y2}]\nRaw: {Clip(ExtractActionJson(raw), 500)}"
                            : "")
                        + $"\nThinking: {Clip(turn.Thinking, 400)}").ConfigureAwait(true);
                    request.OnEvidence?.Invoke("model action", ExtractActionJson(raw));

                    if (!turn.Parsed)
                    {
                        lastObservation = "[COMPUTER USE PARSE ERROR]\nReturn only the required JSON object. " + turn.ParseError;
                        hud.AppendLog("Could not parse an action. Asking the model to retry.");
                        continue;
                    }

                    taskProgress = MergeTaskProgress(taskProgress, turn.Progress);
                    if (turn.Action.Type == ComputerUseActionType.RecallContext)
                    {
                        lastObservation = ConversationEvidence.Current?.Read(turn.Action.Text, turn.Action.ContextOffset)
                            ?? "No earlier evidence archive is available for this chat.";
                        hud.AppendLog("Recalled earlier task evidence; no desktop input sent.");
                        continue;
                    }
                    if (!taskProgress.PlanInitialized && turn.Action.Type != ComputerUseActionType.Done)
                    {
                        lastObservation = "[PLAN REQUIRED] Enumerate the requested outcomes in task_progress.current, next, and remaining before acting.";
                        continue;
                    }

                    ComputerUseSafetyVerdict safety = ComputerUseSafety.Evaluate(turn.Action, turn.Safety);
                    hud.AppendAction(turn.Action.ShortLabel, $"Risk {safety.Risk}. {safety.Reason}".Trim());

                    if (turn.Action.Type == ComputerUseActionType.Done)
                    {
                        if (string.Equals(turn.Action.Outcome, "blocked", StringComparison.OrdinalIgnoreCase))
                        {
                            string blocked = "Computer Use could not complete the task: " + turn.Action.Summary;
                            hud.AppendLog(blocked);
                            if (await ContinueWithNextTaskAsync(blocked).ConfigureAwait(true))
                                continue;
                            return new ComputerUseSessionResult { Completed = false, Steps = steps, Summary = Combined(blocked) };
                        }
                        // A complete contract is proof in its own right; the visual assessment is
                        // only needed while outcomes remain unverified.
                        if (!taskContract.Complete
                            && (!taskVisuallyComplete || !string.IsNullOrWhiteSpace(typedBrowserUrl)
                                || separateTabRecoveryRequired))
                        {
                            lastObservation = "[COMPLETION NOT VERIFIED] The full user request is not supported by fresh evidence. Continue the unfinished goal or return done with outcome=blocked and explain what remains.";
                            continue;
                        }
                        if (applicationLaunchRecoveryRequired)
                        {
                            lastObservation = "[APP LAUNCH VERIFICATION FAILED] The requested app is not the visible foreground window. Do not report success; retry type=open or use a visible launch recovery.";
                            hud.AppendLog("Blocked Done: requested app launch remains unverified.");
                            continue;
                        }
                        if (!executionLedger.CanFinish)
                        {
                            lastObservation = "[EXECUTION LEDGER BLOCK] The previous action is still " + executionLedger.State.ToString().ToLowerInvariant() + ". " +
                                "Capture and inspect its result or perform a recovery action before reporting completion.";
                            hud.AppendLog("Blocked Done: an action is unresolved in the execution ledger.");
                            continue;
                        }
                        if (capture.BrowserState?.IsErrorPage == true)
                        {
                            lastObservation = "[BROWSER VERIFICATION FAILED] The current browser page is an error page. Do not report success; recover the correct destination or finish as blocked.";
                            hud.AppendLog("Blocked Done: the visible browser page is an error.");
                            continue;
                        }
                        if (pendingNewTabCount.HasValue || !string.IsNullOrWhiteSpace(pendingBrowserUrl))
                        {
                            lastObservation = "[BROWSER VERIFICATION PENDING] A requested tab or URL has not been verified in a fresh browser observation. Do not report success yet.";
                            hud.AppendLog("Blocked Done: browser verification is pending.");
                            continue;
                        }
                        if (!lastActionProducedVisualEvidence)
                        {
                            lastObservation = "[POST-ACTION VERIFICATION FAILED] The screenshot did not visibly change after the last action. Do not report completion; inspect the current screen and choose a recovery action.";
                            hud.AppendLog("Blocked Done: no post-action visual evidence.");
                            continue;
                        }
                        summary = string.IsNullOrWhiteSpace(turn.Action.Summary) ? "Computer Use finished." : turn.Action.Summary;
                        hud.SetStatus("Done");
                        hud.AppendLog(summary);
                        if (await ContinueWithNextTaskAsync(summary).ConfigureAwait(true))
                            continue;
                        return new ComputerUseSessionResult { Completed = true, Summary = Combined(summary), Steps = steps };
                    }

                    if (turn.Action.Type == ComputerUseActionType.Screenshot)
                    {
                        lastObservation = "Screenshot captured. Choose the next GUI action.";
                        assessmentDue = true;
                        continue;
                    }

                    if (taskContract.BlocksAction(turn.Action, capture, out string contractBlock, addressEntryExpected))
                    {
                        lastObservation = contractBlock;
                        hud.AppendLog(contractBlock);
                        continue;
                    }

                    if (applicationLaunchRecoveryRequired && IsBlockedWhileRecoveringApplicationLaunch(turn.Action))
                    {
                        lastObservation =
                            "[APP LAUNCH RECOVERY REQUIRED] The requested app has not appeared as the foreground window. Do not type text or send app-specific shortcuts to the desktop. " +
                            "Retry type=open with the requested app, or use a visible launch control.";
                        hud.AppendLog("Blocked input while the requested app launch remains unverified.");
                        continue;
                    }

                    if (separateTabRecoveryRequired && IsBlockedWhileRecoveringSeparateTab(turn.Action, capture))
                    {
                        lastObservation =
                            "[TAB RECOVERY REQUIRED] A requested separate browser tab was not observed. Do not focus an address bar, type a URL/query, press Enter, or navigate the existing tab. " +
                            "Retry Ctrl+T after browser focus is confirmed, or click only the accessible control explicitly named New tab using its target_id.";
                        hud.AppendLog("Blocked same-tab navigation while the requested tab remains unresolved.");
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(typedBrowserUrl) && IsBlockedBeforeAddressCommit(turn.Action))
                    {
                        lastObservation =
                            "[ADDRESS COMMIT REQUIRED] A complete URL was just typed into the address bar. Press Enter and inspect the fresh browser state before typing anything else. " +
                            "Do not append a query or another URL to the address field.";
                        hud.AppendLog("Blocked additional typing before the address-bar URL was committed.");
                        continue;
                    }

                    if (turn.Action.Type == ComputerUseActionType.Type
                        && capture.BrowserState?.AddressHasFocus == true
                        && ComputerUseTrustedNavigation.IsUnverifiedOwnedRepositoryNavigation(activeGoal, request.NavigationContext, turn.Action.Text))
                    {
                        lastObservation = "[OWNED RESOURCE EVIDENCE REQUIRED] This task names an owned GitHub repository, but its exact URL is not controller-verified. Do not type a guessed github.com owner/path. Finish this sub-goal as blocked and ask the user for the repository URL.";
                        hud.AppendLog("Blocked an inferred GitHub repository address without evidence.");
                        continue;
                    }

                    // In Autopilot mode, if the action is safe and not flagged dangerous, synthesize
                    // missing safety causes/effects from the action metadata instead of halting the run.
                    if (mode == ComputerUseMode.Autopilot && !safety.Dangerous
                        && (string.IsNullOrWhiteSpace(turn.Safety.Causes) || string.IsNullOrWhiteSpace(turn.Safety.Effects)))
                    {
                        string synthesizedCause = FirstNonEmpty(turn.Action.Explanation, turn.Action.ShortLabel, "Executes the next GUI step");
                        string synthesizedEffect = FirstNonEmpty(turn.Action.ExpectedState, "Updates the focused window");
                        safety = new ComputerUseSafetyVerdict
                        {
                            Ok = true,
                            Dangerous = false,
                            RequiresAsk = false,
                            Risk = safety.Risk == "unknown" ? "low" : safety.Risk,
                            Causes = FirstNonEmpty(turn.Safety.Causes, synthesizedCause),
                            Effects = FirstNonEmpty(turn.Safety.Effects, synthesizedEffect),
                            Reason = FirstNonEmpty(turn.Safety.Reason, "Synthesized from action intent in Autopilot mode.")
                        };
                    }

                    if (safety.Dangerous)
                    {
                        lastObservation = ComputerUseSafety.BuildRefusalObservation(turn.Action, safety);
                        hud.AppendLog("Blocked as dangerous. Use type=open with the app name instead of Win+R or taskbar icons.");
                        continue;
                    }

                    if ((turn.Action.Type is ComputerUseActionType.Click or ComputerUseActionType.DoubleClick or ComputerUseActionType.RightClick)
                        && ComputerUseCoordinateMapper.IsLikelyTaskbarClick(capture, turn.Action.X, turn.Action.Y))
                    {
                        lastObservation =
                            "[COMPUTER USE TASKBAR BLOCK]\nTaskbar icon clicks are too imprecise and hit neighboring apps.\n" +
                            "Use type=open with text set to the exact app name, for example {\"type\":\"open\",\"text\":\"Microsoft Edge\"}.";
                        hud.AppendLog("Blocked a taskbar-icon click. Use open instead.");
                        continue;
                    }

                    if (lastExecuted != null && screenChangedAfterLastAction && IsRepeatSensitiveAction(turn.Action)
                        && ComputerUseCoordinateMapper.IsSameTarget(lastExecuted, turn.Action)
                        && taskProgress.Completed.Count == completedAtLastAction)
                    {
                        // Loose on purpose: a wizard's "Next" or a "+" button is legitimately pressed
                        // at the same spot several times before any checklist item completes.
                        if (++sameTargetNoProgress >= 4)
                        {
                            if (sameTargetNoProgress >= 6)
                            {
                                summary = "Computer Use stopped: it kept choosing the same spot and nothing it was asked to do moved forward.";
                                hud.AppendLog(summary);
                                return new ComputerUseSessionResult { Completed = false, Summary = summary, Steps = steps };
                            }

                            lastObservation =
                                "[COMPUTER USE REPEAT BLOCK]\nYou already acted on this same spot and no requested outcome advanced, even though the screen changed (animations and hover effects do that). "
                                + "Do not act on it again. Zoom in to find the real control, choose a different target, or use the keyboard (Tab, Enter, arrow keys, shortcuts).";
                            hud.AppendLog("Blocked another action on the same spot: several tries there have not moved the task forward.");
                            continue;
                        }
                    }
                    else if (lastExecuted == null || !ComputerUseCoordinateMapper.IsSameTarget(lastExecuted, turn.Action))
                    {
                        sameTargetNoProgress = 0;
                    }

                    if (lastExecuted != null && !screenChangedAfterLastAction && IsRepeatSensitiveAction(turn.Action)
                        && ComputerUseCoordinateMapper.IsSameTarget(lastExecuted, turn.Action))
                    {
                        repeatCount++;
                        if (repeatCount >= RepeatAbortCount)
                        {
                            summary = "Computer Use stopped after repeating the same missed target. Use a keyboard shortcut on the next run if the click target is small.";
                            hud.AppendLog(summary);
                            return new ComputerUseSessionResult { Completed = false, Summary = summary, Steps = steps };
                        }

                        lastObservation =
                            "[COMPUTER USE REPEAT BLOCK]\nThe last pointer/type action used the same target and did not establish progress.\n" +
                            "Do not repeat it blindly; inspect the fresh screenshot and use a different target or recovery method.";
                        hud.AppendLog("Blocked a repeated missed pointer/type action.");
                        continue;
                    }

                    if (mode == ComputerUseMode.Ask || safety.RequiresAsk && mode == ComputerUseMode.Ask)
                    {
                        string explanation = FirstNonEmpty(
                            turn.Action.Explanation,
                            turn.Action.ShortLabel + " — " + safety.Effects,
                            turn.Action.ShortLabel);
                        hud.SetStatus("Waiting for permission");
                        bool allowed = await hud.RequestPermissionAsync(explanation).ConfigureAwait(true);
                        if (token.IsCancellationRequested)
                            break;
                        if (!allowed)
                        {
                            lastObservation = "[COMPUTER USE DENIED BY USER]\nThe user denied: " + turn.Action.ShortLabel + ". Choose a different action or type=done.";
                            hud.AppendLog("User denied this action.");
                            continue;
                        }
                    }

                    hud.SetStatus($"Step {steps}/{MaxSteps} · {turn.Action.Type}");
                    bool isAddressTypeAction = turn.Action.Type == ComputerUseActionType.Type
                        && (addressEntryExpected || capture.BrowserState?.AddressHasFocus == true);
                    bool autoCommittedAddress = false;
                    try
                    {
                        lastObservation = await ExecuteActionAsync(turn.Action, capture, hud, pointer, isAddressTypeAction, token).ConfigureAwait(true);
                        request.OnEvidence?.Invoke("action result", lastObservation);
                        if (isAddressTypeAction
                            && !lastObservation.StartsWith("[ACTION NOT SENT]", StringComparison.Ordinal)
                            && TryLookLikeNavigationAddress(turn.Action.Text))
                        {
                            autoCommittedAddress = true;
                        }
                        await BackendLogService.LogEventAsync("ComputerUse.Action",
                            $"Step {steps}; {turn.Action.ShortLabel}; target window: {capture.ForegroundProcessName}: {Clip(capture.ForegroundWindowTitle, 80)}"
                            + $"\nResult: {Clip(lastObservation, 400)}").ConfigureAwait(true);
                    }
                    catch (Exception actionEx) when (actionEx is not OperationCanceledException)
                    {
                        // One action failing is not a reason to destroy a session that has already
                        // verified work. Sending input touches native APIs, window handles and UI
                        // objects, so a fault here is a normal hazard and belongs in the loop's
                        // recovery path — the run reports what went wrong and picks a different
                        // approach, rather than the panel vanishing with no summary at all.
                        lastObservation = "[ACTION NOT SENT] " + turn.Action.ShortLabel
                            + " could not be carried out: " + actionEx.Message
                            + " Inspect the fresh screenshot and try a different approach.";
                        hud.AppendLog(lastObservation);
                        await BackendLogService.LogErrorAsync("ComputerUse.ActionFailed", actionEx).ConfigureAwait(true);
                        continue;
                    }
                    if (lastObservation.StartsWith("[ACTION NOT SENT]", StringComparison.Ordinal))
                    {
                        hud.AppendLog(lastObservation);
                        continue;
                    }
                    lastActionResult = lastObservation;
                    assessmentDue = true;
                    if (RequiresVisualEvidence(turn.Action))
                        turnsWithoutInput = 0;
                    TrackApplicationLaunch(turn.Action, ref pendingApplicationLaunch);
                    TrackBrowserIntent(turn.Action, capture, ref pendingNewTabCount, ref typedBrowserUrl,
                        ref pendingBrowserUrl, addressEntryExpected, lastKnownTabCount);
                    if (autoCommittedAddress)
                    {
                        TrackBrowserIntent(new ComputerUseAction { Type = ComputerUseActionType.Key, Keys = "Enter" },
                            capture, ref pendingNewTabCount, ref typedBrowserUrl, ref pendingBrowserUrl, addressEntryExpected, lastKnownTabCount);
                        addressEntryExpected = false;
                    }
                    else
                    {
                        addressEntryExpected = UpdateAddressEntryIntent(addressEntryExpected, turn.Action, capture);
                    }
                    tabCountBeforeAction = lastKnownTabCount;
                    pendingActionEvidence = RequiresVisualEvidence(turn.Action)
                        ? new PendingActionEvidence
                        {
                            BeforeScreenshot = capture.JpegBytes,
                            ActionLabel = turn.Action.ShortLabel,
                            ExpectedState = GetImmediateExpectedState(turn.Action),
                            ControllerResult = lastActionResult
                        }
                        : null;
                    if (RequiresVisualEvidence(turn.Action))
                        executionLedger.BeginAction(turn.Action, GetImmediateExpectedState(turn.Action));
                    lastExecuted = turn.Action;
                    repeatCount = 0;
                    completedAtLastAction = taskProgress.Completed.Count;
                    transcript.AppendLine(turn.Action.ShortLabel);
                    recentActions.Add(new RecentAction(steps, turn.Action.ShortLabel, Clip(lastObservation, 220),
                        RequiresVisualEvidence(turn.Action) ? "pending" : "done"));
                    if (recentActions.Count > 10)
                        recentActions.RemoveAt(0);
                    await Task.Delay(GetPostActionSettleDelay(turn.Action), token).ConfigureAwait(true);
                    if (RequiresVisualEvidence(turn.Action))
                    {
                        hud.BeginWait($"Step {steps}/{MaxSteps} · waiting for the screen to settle");
                        try
                        {
                            await WaitForScreenToSettleAsync(visionDetailLevel, hud, pointer, token).ConfigureAwait(true);
                        }
                        finally
                        {
                            hud.EndWait();
                        }
                    }
                    }
                    catch (ComputerUseInferenceInterruptedException ex)
                    {
                        hud.EndWait();
                        inferenceFailures++;
                        turnsWithoutInput = 0;
                        // Resending the payload that just killed the provider will kill it again.
                        // Step the screenshot down the detail ladder so each retry is materially
                        // cheaper than the request that failed. This is provider-agnostic: it
                        // helps a memory-starved local runner, an over-long context, and a
                        // request-size rejection alike.
                        string detailNote = "";
                        if (ComputerUseImageGeometry.CanReduceDetail(visionDetailLevel))
                        {
                            visionDetailLevel++;
                            turnsSinceDetailReduction = 0;
                            detailNote = $" Retrying with a smaller {ComputerUseImageGeometry.MaxEdgeForDetailLevel(visionDetailLevel)}px screenshot.";
                        }
                        lastObservation = "[INFERENCE INTERRUPTED] " + ex.Message + " Progress is retained. Inspect the fresh screenshot before choosing the next action.";
                        hud.AppendLog(lastObservation + detailNote);
                        await BackendLogService.LogEventAsync("ComputerUse.InferenceRecovery",
                            $"Step:{steps}; attempt:{inferenceFailures}; detail:{visionDetailLevel}; ledger:{executionLedger.State}; {ex}").ConfigureAwait(true);
                        if (inferenceFailures <= 3)
                        {
                            hud.SetStatus($"Model interrupted — retrying observation ({inferenceFailures}/3)");
                            await Task.Delay(TimeSpan.FromSeconds(inferenceFailures * 2), token).ConfigureAwait(true);
                        }
                        else
                        {
                            bool retry = await hud.RequestRecoveryAsync(ex.Message, token).ConfigureAwait(true);
                            if (!retry)
                            {
                                summary = "Computer Use stopped by the user while model inference was unavailable. The task remains unfinished.";
                                break;
                            }
                            inferenceFailures = 0;
                        }
                    }
                }

                if (steps - taskStartStep >= MaxSteps)
                    summary = Combined("Computer Use reached the step limit.");
                else if (token.IsCancellationRequested)
                    summary = "Computer Use stopped by the user.";

                hud?.AppendLog(summary);
                return new ComputerUseSessionResult { Completed = false, Summary = summary, Steps = steps };
            }
            finally
            {
                try { pointer?.Close(); } catch { }
                try { glow?.Close(); } catch { }
                try { hud?.ClearPermission(); hud?.Close(); } catch { }
            }
        }

        /// <summary>
        /// The goal plus what the user added from the panel during the run, newest last.
        /// </summary>
        internal static string GoalWithUserNotes(string goal, IReadOnlyList<string> notes)
        {
            if (notes.Count == 0)
                return goal;
            var text = new StringBuilder(goal);
            text.Append("\n\nLater instructions from the user during this session (newest last). ")
                .Append("Follow them; where they conflict with the goal above, the newest instruction wins:");
            foreach (string note in notes)
                text.Append("\n- ").Append(note);
            return text.ToString();
        }

        private static async Task<string> InferTurnWithTimeoutAsync(
            ComputerUseSessionRequest request,
            string systemPrompt,
            string userPayload,
            ComputerUseCapture capture,
            CancellationToken token,
            bool verification = false,
            bool planning = false)
        {
            return await ComputerUseInference.RunAsync(
                ct => (planning ? request.PlanAsync : verification ? request.VerifyAsync : request.InferAsync)(systemPrompt, userPayload, capture, ct),
                planning ? PlanningTurnTimeout : ModelTurnTimeout, token).ConfigureAwait(true);
        }

        private static async Task<string> ExecuteActionAsync(
            ComputerUseAction action,
            ComputerUseCapture capture,
            ComputerUseSessionWindow hud,
            ComputerUsePointerWindow pointer,
            bool replaceAndCommitAddress,
            CancellationToken token)
        {
            if (capture.TargetWindowHandle == IntPtr.Zero
                && action.Type is not (ComputerUseActionType.Open or ComputerUseActionType.Wait or ComputerUseActionType.Screenshot))
                return "[ACTION NOT SENT] The intended work application is unavailable. Restore/open that application first; no input was sent to an unrelated foreground window.";
            int actionX = action.X;
            int actionY = action.Y;
            // Only a pointer action aims at a control. Ctrl+T has nowhere to land and a drag is
            // aimed by its own points, so a target id that arrived on either is noise: it must not
            // be able to veto the keystroke or move the stroke onto a toolbar button.
            ComputerUseUiTarget? aimTarget = null;
            bool aimNamed = false;
            string aimNote = "";
            if (RequiresPointerTarget(action))
            {
                if (!TryResolvePointerAim(action, capture, out PointerAim aim, out string refusal))
                    return refusal;
                if (IsRedundantSelection(action, aim) && aim.Target!.Role is "Button" or "RadioButton" or "TabItem")
                {
                    return $"[ACTION NOT SENT] '{aim.Target!.Name}' ({aim.Target.Id}) is ALREADY selected — the application itself reports it. "
                        + "Clicking it again does nothing. Use it now: for a drawing tool, send a drag with strokes on the canvas.";
                }

                (actionX, actionY, aimTarget, aimNamed, aimNote) = (aim.ImageX, aim.ImageY, aim.Target, aim.Named, aim.Note);
            }

            bool useTarget = aimTarget != null;
            string requestedTargetId = aimTarget?.Id ?? "";
            string resolvedTargetName = aimTarget?.Name ?? "";
            (int x, int y) = ComputerUseCoordinateMapper.MapToScreen(capture, actionX, actionY);
            bool hudWasVisible = hud.IsVisible;
            bool pointerWasVisible = pointer.IsVisible;
            try
            {
                if (hudWasVisible)
                    hud.Hide();
                if (pointerWasVisible)
                    pointer.Hide();
                if (capture.TargetWindowHandle != IntPtr.Zero)
                {
                    if (!ComputerUseNativeInput.ActivateWindow(capture.TargetWindowHandle))
                        return "[ACTION NOT SENT] The captured target window could not be activated. Capture again and recover.";
                    await Task.Delay(120, token).ConfigureAwait(true);
                }

                if (useTarget)
                {
                    // Re-read the control just before clicking: it may have moved since the
                    // screenshot. The fresh catalog is in screen pixels relative to the monitor.
                    var matches = ComputerUseUiCatalog.Capture(capture.TargetWindowHandle,
                        capture.ScreenX, capture.ScreenY, capture.ScreenWidth, capture.ScreenHeight)
                        .Where(target => target.Name == aimTarget!.Name && target.Role == aimTarget.Role).ToList();
                    ComputerUseUiTarget? live = PickLiveTarget(matches, x - capture.ScreenX, y - capture.ScreenY);
                    if (live != null)
                        (x, y) = (capture.ScreenX + live.ImageX, capture.ScreenY + live.ImageY);
                    else if (aimNamed)
                        return "[ACTION NOT SENT] The accessible target changed or is ambiguous. Capture again before clicking.";
                    else
                        useTarget = false; // Inferred from coordinates only; the coordinates still stand.
                }

                switch (action.Type)
                {
                    case ComputerUseActionType.Move:
                        await MovePointerAsync(pointer, x, y, token).ConfigureAwait(true);
                        return $"Moved pointer to image ({actionX},{actionY}) / screen ({x},{y}).";
                    case ComputerUseActionType.Click:
                        await MovePointerAsync(pointer, x, y, token).ConfigureAwait(true);
                        ComputerUseNativeInput.LeftClickAt(x, y);
                        return useTarget
                            ? $"[TARGET CLICKED] The click was delivered to the centre of the accessible control '{resolvedTargetName}' ({requestedTargetId}) at image ({actionX},{actionY}). The control was hit; do not click it again to make sure. If its effect is not visible yet, continue with the next step.{aimNote}"
                            : $"Clicked at image ({actionX},{actionY}) / screen ({x},{y}).{aimNote}";
                    case ComputerUseActionType.DoubleClick:
                        await MovePointerAsync(pointer, x, y, token).ConfigureAwait(true);
                        ComputerUseNativeInput.DoubleClickAt(x, y);
                        return $"Double-clicked at image ({actionX},{actionY}) / screen ({x},{y}).";
                    case ComputerUseActionType.RightClick:
                        await MovePointerAsync(pointer, x, y, token).ConfigureAwait(true);
                        ComputerUseNativeInput.RightClickAt(x, y);
                        return $"Right-clicked at image ({actionX},{actionY}) / screen ({x},{y}).";
                    case ComputerUseActionType.Drag:
                    {
                        int endImageX = Math.Clamp(action.X2, 0, Math.Max(0, capture.ImageWidth - 1));
                        int endImageY = Math.Clamp(action.Y2, 0, Math.Max(0, capture.ImageHeight - 1));
                        (int endX, int endY) = ComputerUseCoordinateMapper.MapToScreen(capture, endImageX, endImageY);
                        // Every path in screen pixels. A path whose points all map to one pixel
                        // would press and release in place, so it is dropped rather than sent.
                        var screenPaths = action.DragPaths
                            .Select(path => (IReadOnlyList<(int X, int Y)>)path
                                .Select(point => ComputerUseCoordinateMapper.MapToScreen(capture, point.X, point.Y))
                                .Select(point => (X: point.ScreenX, Y: point.ScreenY))
                                .ToList())
                            .Where(path => path.Count >= 2 && path.Any(point => point != path[0]))
                            .ToList();
                        if (screenPaths.Count == 0)
                        {
                            // The same abstract rule, repeated, changed nothing: the model sent the
                            // identical zero-length drag three times running. A worked example built
                            // from its own point does — it treats that point as the centre it meant
                            // and shows the two corners a shape there would need.
                            int half = Math.Max(24, Math.Min(capture.ImageWidth, capture.ImageHeight) / 7);
                            int left = Math.Clamp(actionX - half, 0, Math.Max(0, capture.ImageWidth - 1));
                            int top = Math.Clamp(actionY - half, 0, Math.Max(0, capture.ImageHeight - 1));
                            int right = Math.Clamp(actionX + half, 0, Math.Max(0, capture.ImageWidth - 1));
                            int bottom = Math.Clamp(actionY + half, 0, Math.Max(0, capture.ImageHeight - 1));
                            return $"[ACTION NOT SENT] That drag starts and ends at the same point ({actionX}, {actionY}), so it would draw nothing. "
                                + "A drag presses at one point and releases at a DIFFERENT one; a shape tool draws the box between them. "
                                + $"To draw a shape centred on ({actionX}, {actionY}), drag corner to corner, for example "
                                + $"{{\"type\":\"drag\",\"x\":{left},\"y\":{top},\"x2\":{right},\"y2\":{bottom}}}. "
                                + "Pick the corners for the size you want.";
                        }

                        // Measure the area the strokes cross, before and after, at native
                        // resolution. This is the controller's own proof that the drag drew
                        // something — the model's screenshot is too coarse to show a thin line,
                        // and an observer that could not see one reported real strokes as failed.
                        var area = ComputerUseStrokeGeometry.Bounds(screenPaths, 14,
                            capture.ScreenX, capture.ScreenY, capture.ScreenWidth, capture.ScreenHeight);
                        int[]? before = ComputerUseScreenCapture.CaptureRegionArgb(area.Left, area.Top, area.Width, area.Height);
                        bool accepted = true;
                        foreach (IReadOnlyList<(int X, int Y)> path in screenPaths)
                        {
                            await MovePointerAsync(pointer, path[0].X, path[0].Y, token).ConfigureAwait(true);
                            accepted &= await ComputerUseNativeInput.DragPathAsync(path, PointerStep(pointer), token).ConfigureAwait(true);
                            await Task.Delay(70, token).ConfigureAwait(true);
                        }

                        if (!accepted)
                        {
                            return "[ACTION NOT SENT] Windows refused the mouse input for this drag. The target application may be running as administrator, "
                                + "which blocks input from Axiom. Report this as blocked rather than repeating the drag.";
                        }

                        await Task.Delay(220, token).ConfigureAwait(true);
                        int[]? after = ComputerUseScreenCapture.CaptureRegionArgb(area.Left, area.Top, area.Width, area.Height);
                        int changedPixels = ComputerUseObservationEvidence.CountChangedPixels(before, after);
                        double pathLength = screenPaths.Sum(ComputerUseStrokeGeometry.Length);
                        string what = screenPaths.Count == 1
                            ? $"the drag from image ({actionX},{actionY}) to ({endImageX},{endImageY})"
                            : $"{screenPaths.Count} strokes starting at image ({actionX},{actionY})";
                        if (ComputerUseObservationEvidence.IsDragEffectVisible(changedPixels, pathLength))
                        {
                            return $"{DragVerifiedTag} The controller sent {what} and measured {(changedPixels < 0 ? "a change" : changedPixels + " changed pixels")} along the path, "
                                + "so it left a visible mark. These strokes are DONE — do not draw them again. Add only what is still missing, or finish.";
                        }

                        string surface = capture.Regions.Count > 0
                            ? "The application reports this work area: " + capture.Regions[0].Describe() + ". Keep every point inside it."
                            : "Check where the blank canvas really is in this screenshot and keep clear of toolbars and panels.";
                        return $"{DragNoEffectTag} The controller sent {what}, but nothing changed along the path ({Math.Max(0, changedPixels)} pixels). "
                            + "Either the points are not on the drawing surface, or no drawing tool is active (select a brush once, using its target_id). "
                            + surface + " Fix that, then send the strokes again.";
                    }
                    case ComputerUseActionType.Scroll:
                        if (actionX != 0 || actionY != 0)
                            await MovePointerAsync(pointer, x, y, token).ConfigureAwait(true);
                        ComputerUseNativeInput.Scroll(action.Dx, action.Dy == 0 ? -3 : action.Dy);
                        return $"Scrolled dx={action.Dx} dy={(action.Dy == 0 ? -3 : action.Dy)} at screen ({x},{y}).";
                    case ComputerUseActionType.Zoom:
                        if (actionX != 0 || actionY != 0)
                            await MovePointerAsync(pointer, x, y, token).ConfigureAwait(true);
                        ComputerUseNativeInput.Zoom(action.Dy == 0 ? 1 : action.Dy);
                        return $"Zoomed {(action.Dy < 0 ? "out" : "in")} at screen ({x},{y}).";
                    case ComputerUseActionType.Type:
                        if (replaceAndCommitAddress)
                        {
                            ComputerUseNativeInput.PressCombo("Ctrl+A");
                            await Task.Delay(40, token).ConfigureAwait(true);
                        }
                        await ComputerUseNativeInput.TypeTextAsync(action.Text, token).ConfigureAwait(true);
                        if (replaceAndCommitAddress && TryLookLikeNavigationAddress(action.Text))
                        {
                            await Task.Delay(50, token).ConfigureAwait(true);
                            ComputerUseNativeInput.PressCombo("Enter");
                            return $"Entered address ({action.Text.Length} character(s)) and pressed Enter.";
                        }
                        return $"Typed {action.Text.Length} character(s).";
                    case ComputerUseActionType.Key:
                        ComputerUseNativeInput.PressCombo(action.Keys);
                        return $"Pressed {action.Keys}.";
                    case ComputerUseActionType.Open:
                        string appName = string.IsNullOrWhiteSpace(action.Text) ? action.Keys : action.Text;
                        if (string.IsNullOrWhiteSpace(appName))
                            return "[ACTION NOT SENT] Missing app name. Resend type=open with text set to the app.";
                        await ComputerUseNativeInput.OpenAppAsync(appName, token).ConfigureAwait(true);
                        return $"Requested launch of \"{appName}\" through Search; foreground verification is pending.";
                    case ComputerUseActionType.Wait:
                        await Task.Delay(Math.Clamp(action.Ms <= 0 ? 400 : action.Ms, 50, 4000), token).ConfigureAwait(true);
                        return $"Waited {Math.Clamp(action.Ms <= 0 ? 400 : action.Ms, 50, 4000)} ms.";
                    default:
                        return "Screenshot taken.";
                }
            }
            finally
            {
                if (pointerWasVisible)
                    pointer.Show();
                if (hudWasVisible)
                    hud.Show();
            }
        }

        /// <summary>One executed action in the per-outcome work log, with its verdict once judged.</summary>
        private sealed record RecentAction(int Step, string Label, string Result, string Verdict)
        {
            public string Render() => $"{Step}. {Label} -> {Verdict}: {Result}";
        }

        // Just the "action" object from a model reply, for the log. The whole reply is long, and the
        // shape of this one object is what decides how a drag is read.
        private static string ExtractActionJson(string raw)
        {
            int start = raw.IndexOf("\"action\"", StringComparison.Ordinal);
            if (start < 0)
                return raw;
            int brace = raw.IndexOf('{', start);
            if (brace < 0)
                return raw[start..];

            int depth = 0;
            for (int i = brace; i < raw.Length; i++)
            {
                if (raw[i] == '{') depth++;
                else if (raw[i] == '}' && --depth == 0)
                    return raw[brace..(i + 1)];
            }

            return raw[brace..];
        }

        private static string Clip(string? text, int max)
        {
            string value = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return value.Length <= max ? value : value[..max] + "…";
        }

        private static int GetPostActionSettleDelay(ComputerUseAction action)
            => action.Type switch
            {
                ComputerUseActionType.Open => 1100,
                ComputerUseActionType.Click or ComputerUseActionType.DoubleClick or ComputerUseActionType.Key or ComputerUseActionType.Type => 500,
                ComputerUseActionType.Scroll or ComputerUseActionType.Zoom => 350,
                _ => 250
            };

        // How long a screen may keep changing after an action before the next screenshot is taken
        // anyway. A site that animates forever must not stall the session, and a site that takes a
        // couple of seconds to render must not be judged half-drawn.
        private static readonly TimeSpan MaxSettleWait = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan SettlePollInterval = TimeSpan.FromMilliseconds(400);

        /// <summary>
        /// Waits until the screen stops changing, or the budget runs out.
        /// </summary>
        /// <remarks>
        /// The fixed delay above is only a floor: it is what a local control needs to repaint, not
        /// what a page needs to load. Navigation, search and app launches all finish on their own
        /// schedule, and screenshotting at a fixed moment after the click means the model is often
        /// shown a blank or half-rendered page and reasons about that instead of the result. This
        /// is deliberately generic — it watches pixels, so it applies to any application, not just
        /// a browser.
        /// </remarks>
        private static async Task<int> WaitForScreenToSettleAsync(
            int visionDetailLevel,
            ComputerUseSessionWindow hud,
            ComputerUsePointerWindow pointer,
            CancellationToken token)
        {
            var deadline = DateTime.UtcNow + MaxSettleWait;
            byte[] previous = ComputerUseScreenCapture.CaptureDesktop(visionDetailLevel, hud, pointer).JpegBytes;
            int stableChecks = 0;
            int polls = 0;

            while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
            {
                await Task.Delay(SettlePollInterval, token).ConfigureAwait(true);
                byte[] current = ComputerUseScreenCapture.CaptureDesktop(visionDetailLevel, hud, pointer).JpegBytes;
                polls++;
                if (!ComputerUseObservationEvidence.HasVisualChange(previous, current))
                {
                    // Two consecutive quiet samples, so this is a settled screen rather than the
                    // gap between two frames of something still loading.
                    if (++stableChecks >= 2)
                        break;
                }
                else
                {
                    stableChecks = 0;
                }

                previous = current;
            }

            return polls;
        }

        /// <summary>
        /// A per-step callback that moves the pointer overlay from any thread.
        /// </summary>
        /// <remarks>
        /// Input movement runs its waits with ConfigureAwait(false), so the steps arrive on a
        /// thread-pool thread — and the overlay is a WPF window, which may only be touched on the
        /// thread that owns it. Every caller needs exactly this marshalling, so it lives here
        /// rather than being retyped at each call site and silently omitted at one of them.
        /// </remarks>
        private static Action<int, int> PointerStep(ComputerUsePointerWindow pointer)
            => (x, y) => pointer.Dispatcher.Invoke(() => pointer.PlaceAtScreen(x, y));

        private static async Task MovePointerAsync(ComputerUsePointerWindow pointer, int screenX, int screenY, CancellationToken token)
        {
            var current = ComputerUseNativeInput.GetCursor();
            await ComputerUseNativeInput.SmoothMoveAsync(
                current.X,
                current.Y,
                screenX,
                screenY,
                PointerStep(pointer),
                token).ConfigureAwait(true);
        }

    }
}
