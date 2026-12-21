using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Malx_AI.Agent
{
    /// <summary>
    /// Runs the agent on a cloud or Hybrid Local endpoint using the provider's own function
    /// calling, with the agent's tools and nothing else.
    /// </summary>
    /// <remarks>
    /// Deliberately does not go through the Workplace council executor. That path rewrites the
    /// system prompt with council role identity and advertises a different tool set
    /// (web_search, run_python, calculate), which is why the agent previously answered
    /// "I can't open Notepad, I'm running in a cloud environment" instead of calling a tool: the
    /// model was being told it was a council Builder with no machine access.
    /// </remarks>
    public sealed class CloudAgentModel : IAgentModel, IAgentSummarizer
    {
        private readonly OpenRouterChatService _service;
        private readonly string _modelId;
        private readonly string _systemPrompt;
        private readonly IReadOnlyList<string>? _imageDataUrls;
        private readonly bool _thinkingEnabled;
        private readonly List<OpenRouterMessage> _messages = new();
        private int _renderedExchanges;
        private int _seedMessageCount;
        private bool _rebuildPending;

        /// <summary>
        /// The provider id and reasoning each rendered tool call was sent with, so a rebuilt
        /// conversation (after compaction) sends the kept calls exactly as before. DeepSeek
        /// thinking mode rejects an assistant tool call that lost its reasoning_content.
        /// </summary>
        private readonly Dictionary<AgentToolCall, (OpenRouterToolCall Call, string? Reasoning)> _nativeCalls =
            new(ReferenceEqualityComparer.Instance);

        public CloudAgentModel(
            OpenRouterChatService service,
            string modelId,
            string systemPrompt,
            IReadOnlyList<(string Role, string Content)>? priorChatHistory = null,
            IReadOnlyList<string>? imageDataUrls = null,
            bool thinkingEnabled = false)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _modelId = modelId;
            // Reminders about tools this model has often called wrongly. Fixed for the whole run,
            // so the system prompt stays one cacheable prefix.
            string toolHabits = CloudToolReliability.BuildHints(modelId, AgentToolNames.All);
            _systemPrompt = toolHabits.Length == 0 ? systemPrompt : systemPrompt + "\n\n" + toolHabits;
            _imageDataUrls = imageDataUrls;
            _thinkingEnabled = thinkingEnabled;

            if (priorChatHistory != null && priorChatHistory.Count > 0)
            {
                // Seed recent turns (excluding the last one if it is the current query)
                var turnsToSeed = priorChatHistory.Take(Math.Max(0, priorChatHistory.Count - 1)).TakeLast(8);
                foreach (var (role, content) in turnsToSeed)
                {
                    if (string.IsNullOrWhiteSpace(content))
                        continue;
                    string normalizedRole = string.Equals(role, "user", StringComparison.OrdinalIgnoreCase)
                        ? "user"
                        : "assistant";
                    _messages.Add(new OpenRouterMessage(normalizedRole, content, PreserveFullText: true));
                }
            }

            _seedMessageCount = _messages.Count;
        }

        /// <inheritdoc />
        public void HistoryRewritten() => _rebuildPending = true;

        public string? Unavailable =>
            _service.HasCredentialForModel(_modelId)
                ? null
                : "Cloud mode needs an Axiom subscription, a valid OpenRouter API key, or a configured Hybrid Local endpoint in Settings.";

        public Action<int, int>? OnTokenUsageRecorded { get; set; }

        private volatile bool _composingToolCall;

        public bool IsComposingToolCall => _composingToolCall;

        // When the current turn first streamed anything (thinking, text or a call), or 0.
        private long _turnFirstOutputTicks;

        /// <summary>A turn that has streamed for this long is let finish before a user message is read.</summary>
        internal static readonly TimeSpan DeepTurnThreshold = TimeSpan.FromSeconds(20);

        public bool IsDeepInTurn
        {
            get
            {
                long first = Interlocked.Read(ref _turnFirstOutputTicks);
                return first != 0 && TimeSpan.FromTicks(DateTime.UtcNow.Ticks - first) >= DeepTurnThreshold;
            }
        }

        /// <summary>Each piece of the model's reasoning as it streams (the UI shows it live).</summary>
        public Action<string>? OnReasoning { get; set; }

        public async Task<AgentModelReply> NextAsync(string goal, IReadOnlyList<AgentExchange> history, CancellationToken token)
        {
            _composingToolCall = false;
            Interlocked.Exchange(ref _turnFirstOutputTicks, 0);
            if (_rebuildPending)
                _batchedCalls.Clear();
            SyncMessages(goal, history);

            // The rest of a batch of reads from the last reply runs without another request,
            // unless something interrupted it: the user wrote, or a read was refused or failed.
            if (_batchedCalls.Count > 0)
            {
                AgentExchange? last = history.Count > 0 ? history[^1] : null;
                bool interrupted = last == null
                    || last.Call.Tool.StartsWith('(')
                    || last.Observation.StartsWith("Blocked", StringComparison.OrdinalIgnoreCase)
                    || last.Observation.StartsWith("Refused", StringComparison.OrdinalIgnoreCase);
                if (interrupted)
                {
                    _batchedCalls.Clear();
                }
                else
                {
                    (OpenRouterToolCall nativeCall, AgentToolCall parsed) = _batchedCalls.Dequeue();
                    _pendingToolCall = nativeCall;
                    _pendingReasoning = null;
                    return AgentModelReply.Tool(parsed);
                }
            }

            return await NextAfterSyncAsync(token).ConfigureAwait(false);
        }

        private readonly Queue<(OpenRouterToolCall Call, AgentToolCall Parsed)> _batchedCalls = new();

        /// <summary>
        /// Keeps the other calls of a reply that asked for several reads at once. Until now
        /// every call after the first was dropped and the model had to ask for it again, one
        /// request each. Only a reply made entirely of reads is batched.
        /// </summary>
        private void QueueBatchedReads(IReadOnlyList<OpenRouterToolCall>? toolCalls)
        {
            _batchedCalls.Clear();
            foreach (var entry in SelectBatchedReads(toolCalls))
                _batchedCalls.Enqueue(entry);
        }

        /// <summary>The calls after the first that may run without another request, in order.</summary>
        internal static List<(OpenRouterToolCall Call, AgentToolCall Parsed)> SelectBatchedReads(IReadOnlyList<OpenRouterToolCall>? toolCalls)
        {
            var batch = new List<(OpenRouterToolCall, AgentToolCall)>();
            if (toolCalls == null || toolCalls.Count < 2 || !toolCalls.All(c => AgentToolNames.IsBatchable(c?.Name)))
                return batch;

            foreach (OpenRouterToolCall extra in toolCalls.Skip(1).Take(AgentToolNames.MaxBatchedCalls))
            {
                if (!TryReadArguments(extra.ArgumentsJson, out Dictionary<string, string> extraArguments, out _))
                    break;
                batch.Add((extra, new AgentToolCall(extra.Name.ToLowerInvariant(), extraArguments)));
            }
            return batch;
        }

        /// <summary>Brings the conversation sent to the provider up to date with the session's history.</summary>
        private void SyncMessages(string goal, IReadOnlyList<AgentExchange> history)
        {
            if (_rebuildPending)
            {
                Rebuild(goal, history);
                return;
            }

            bool hasCurrentGoalMessage = _messages.Any(m => m.Role == "user" && string.Equals(m.Text, goal, StringComparison.Ordinal));
            if (!hasCurrentGoalMessage)
            {
                // Append any pre-existing seed exchanges before the current user request so the
                // model sees the user's latest prompt last and never mistakes older completed steps
                // for work already finished on the current request.
                if (_renderedExchanges == 0 && history.Count > 0)
                {
                    for (int i = 0; i < history.Count; i++)
                        AppendExchange(history[i], i);
                    _renderedExchanges = history.Count;
                }

                _messages.Add(new OpenRouterMessage("user", goal, PreserveFullText: true, ImageDataUrls: _imageDataUrls));
            }
            else
            {
                // Append only what is new from the active run, keeping assistant/tool pairing intact.
                for (int i = _renderedExchanges; i < history.Count; i++)
                    AppendExchange(history[i], i);
                _renderedExchanges = history.Count;
            }
        }

        /// <summary>
        /// Re-renders the conversation after the session compacted its history: the seeded chat,
        /// the goal, then each exchange. A call already sent natively is sent again with its
        /// original id and reasoning; a compacted one becomes a short "[Axiom]" note, which keeps
        /// tool-call pairing valid for every provider.
        /// </summary>
        private void Rebuild(string goal, IReadOnlyList<AgentExchange> history)
        {
            _rebuildPending = false;
            _messages.RemoveRange(_seedMessageCount, _messages.Count - _seedMessageCount);
            _messages.Add(new OpenRouterMessage("user", goal, PreserveFullText: true, ImageDataUrls: _imageDataUrls));

            int lastToolExchange = -1;
            for (int i = history.Count - 1; i >= 0; i--)
            {
                if (!history[i].Call.Tool.StartsWith('('))
                {
                    lastToolExchange = i;
                    break;
                }
            }

            for (int i = 0; i < history.Count; i++)
            {
                AgentExchange exchange = history[i];
                if (exchange.Call.Tool.StartsWith('(')
                    || _nativeCalls.ContainsKey(exchange.Call)
                    || (i == lastToolExchange && _pendingToolCall != null))
                {
                    AppendExchange(exchange, i);
                    continue;
                }

                _messages.Add(new OpenRouterMessage("user",
                    "[Axiom] Earlier step (compacted): you ran " + exchange.Call.DescribeForModel(200) + "\nResult: " + exchange.Observation,
                    PreserveFullText: true));
            }

            _pendingToolCall = null;
            _pendingReasoning = null;
            _renderedExchanges = history.Count;
        }

        /// <summary>
        /// Asks for a compaction checkpoint: the conversation as already sent (so the provider's
        /// prompt cache applies), plus the instruction as a final user message. The tools stay
        /// attached because some providers reject tool messages without them; a tool call in
        /// reply counts as a failure. The one Workplace model, no fallback.
        /// </summary>
        public async Task<string?> SummarizeAsync(string goal, IReadOnlyList<AgentExchange> history, string instruction, CancellationToken token)
        {
            SyncMessages(goal, history);
            var request = new List<OpenRouterMessage>(_messages)
            {
                new("user", instruction, PreserveFullText: true)
            };

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(Limits.Total);
            try
            {
                OpenRouterChatResponse response = await _service.SendConversationStreamAsync(
                    request,
                    _systemPrompt,
                    thinkingEnabled: _thinkingEnabled,
                    modelId: _modelId,
                    tools: AgentToolSchemas.All(),
                    cancellationToken: limit.Token,
                    maxTokensOverride: CheckpointMaxTokens,
                    allowModelFallback: false).ConfigureAwait(false);
                if (response.Usage != null)
                    OnTokenUsageRecorded?.Invoke(response.Usage.PromptTokens, response.Usage.CompletionTokens);
                if (response.ToolCalls?.Count > 0 || string.IsNullOrWhiteSpace(response.Text))
                    return null;
                return response.Text;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return null;
            }
        }

        internal const int CheckpointMaxTokens = 4096;

        private async Task<AgentModelReply> NextAfterSyncAsync(CancellationToken token)
        {
            OpenRouterChatResponse? response = null;
            // A turn is stopped only when the model goes quiet for Limits.Idle, or runs past
            // Limits.Total. A fixed 3-minute deadline killed healthy turns: at Ultra a Hybrid
            // Local model thinks for minutes and writes whole files at ~30 tok/s.
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                long lastActivityMs = 0;
                long firstOutputMs = -1;
                string? stopReason = null;
                using IDisposable activity = StreamActivity.Use(() =>
                {
                    Interlocked.Exchange(ref lastActivityMs, timer.ElapsedMilliseconds);
                    Interlocked.CompareExchange(ref firstOutputMs, timer.ElapsedMilliseconds, -1);
                    Interlocked.CompareExchange(ref _turnFirstOutputTicks, DateTime.UtcNow.Ticks, 0);
                });
                long reasoningChars = 0;
                bool overthought = false;
                var plan = new System.Text.StringBuilder();
                // A self-hosted server keeps generating after Axiom hangs up (see HybridLocalTurnMaxTokens),
                // so stopping a turn there leaves the GPU busy with the abandoned request and the next
                // one queues behind it. Cutting off planning that way made every later step slower,
                // until the model could not finish anything (owner run, 2026-12-17, 4:43 PM). There the
                // server's own output limit ends a long think instead; only cloud turns are cut short.
                bool mayCutShort = !_service.IsCustomEndpointModel(_modelId);
                using IDisposable reasoningFeed = ReasoningStream.Use(delta =>
                {
                    OnReasoning?.Invoke(delta);
                    lock (plan)
                    {
                        if (plan.Length < MaxPlanKeptChars)
                            plan.Append(delta);
                    }
                    long total = Interlocked.Add(ref reasoningChars, delta.Length);
                    int charBudget = ThinkingBudgetChars();
                    if (mayCutShort && charBudget > 0 && total > charBudget && !_composingToolCall && !overthought)
                    {
                        overthought = true;
                        stopReason = $"thought for {total:N0} characters without acting";
                        try { deadline.Cancel(); } catch (ObjectDisposedException) { }
                    }
                });
                using var watchdog = new Timer(_ =>
                {
                    long now = timer.ElapsedMilliseconds;
                    if (now >= Limits.Total.TotalMilliseconds)
                        stopReason = $"ran for {AgentTurnLimits.Describe(Limits.Total)} without finishing";
                    else if (now - Interlocked.Read(ref lastActivityMs) >= Limits.Idle.TotalMilliseconds)
                        stopReason = $"produced no output for {AgentTurnLimits.Describe(Limits.Idle)}";
                    else
                        return;
                    try { deadline.Cancel(); } catch (ObjectDisposedException) { }
                }, null, WatchdogInterval, WatchdogInterval);
                try
                {
                    response = await SendWithRetryAsync(deadline.Token).ConfigureAwait(false);
                    _consecutiveTimeouts = 0;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && overthought)
                {
                    // Not a slow server: the model planned and never acted. Its plan so far is handed
                    // back so the next turn starts from it instead of thinking it all through again.
                    _actWithoutThinking = true;
                    if (++_consecutiveOverthinks >= MaxConsecutiveOverthinks)
                    {
                        _consecutiveOverthinks = 0;
                        throw new AgentStalledException(
                            "The model kept planning without taking a step, so this run paused. "
                            + "Send \"continue\" to try again, or ask for a smaller first step.");
                    }
                    OnWaiting?.Invoke("Planning ran long - asking the model to start");
                    string thought;
                    lock (plan)
                        thought = plan.ToString();
                    _requireToolNextTurn = true;
                    return AgentModelReply.Malformed(OverthinkGuidance(thought));
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    _consecutiveTimeouts++;
                    string reason = stopReason ?? "did not finish in time";
                    // One slow step is not a failed run: the completed steps stand and the model
                    // is asked to continue in smaller steps. Two in a row means the server is
                    // stuck or overloaded, so stop and say so.
                    if (_consecutiveTimeouts >= MaxConsecutiveTimeouts)
                    {
                        _consecutiveTimeouts = 0;
                        throw new AgentStalledException(
                            $"The model's last two steps each {reason}, so this run paused. "
                            + "Completed steps are kept and nothing half-written was saved. Send \"continue\" to pick up from here, "
                            + "or lower the effort level if your model or server is slow.");
                    }
                    OnWaiting?.Invoke("That step took too long - asking for a smaller step");
                    return AgentModelReply.Malformed(SlowTurnGuidance(reason));
                }
                finally
                {
                    await BackendLogService.LogEventAsync("ComputerAgent.ModelTurn",
                        $"model:{_modelId} elapsedMs:{timer.ElapsedMilliseconds} firstOutputMs:{Interlocked.Read(ref firstOutputMs)}"
                        + $" deadlineExpired:{deadline.IsCancellationRequested && !token.IsCancellationRequested}"
                        + (response?.Usage is { } turnUsage ? $" promptTokens:{turnUsage.PromptTokens}{(turnUsage.IsEstimated ? "~" : string.Empty)}" : string.Empty)
                        + (response?.Usage?.Timings is { } serverTimings ? $" server:[{serverTimings}]" : string.Empty)
                        + (_lastAddedImage ? " afterImage" : string.Empty)
                        + $" thinking:{(ThinkingForNextTurnLogged ? "on" : "off")} reasoningChars:{Interlocked.Read(ref reasoningChars)}"
                        + (_overthoughtThisRun ? " budget:tight" : string.Empty)
                        + (response?.ToolCalls is { Count: > 0 } calls ? $" toolArgChars:{calls[0].Name}:{calls[0].ArgumentsJson?.Length ?? 0}" : string.Empty)
                        + (response?.CutOffByLimit == true ? " cut:limit" : string.Empty)
                        + (stopReason != null ? $" reason:{stopReason}" : string.Empty))
                        .ConfigureAwait(false);
                }
            }
            if (response == null)
            {
                // Only reasoning came back (the output limit ran out mid-thought). Retrying the same
                // request repeats the whole think; hand the plan back and ask for the first step.
                if (_lastTurnReasoningOnly is { Length: > 0 } reasoningOnly)
                {
                    _lastTurnReasoningOnly = null;
                    _actWithoutThinking = true;
                    if (++_consecutiveOverthinks >= MaxConsecutiveOverthinks)
                    {
                        _consecutiveOverthinks = 0;
                        throw new AgentStalledException(
                            "The model kept planning without taking a step, so this run paused. "
                            + "Send \"continue\" to try again, or ask for a smaller first step.");
                    }
                    _requireToolNextTurn = true;
                    return AgentModelReply.Malformed(OverthinkGuidance(reasoningOnly));
                }

                if (_lastTurnWasTruncatedToolCall)
                    return AgentModelReply.Malformed(TruncatedToolCallGuidance(null));

                // Every attempt this turn was throttled. Stop with the real reason rather than
                // spending more of the key's daily free requests on a model that is busy.
                if (_lastTurnWasRateLimited)
                {
                    throw new AgentStalledException(
                        "The Workplace model is busy on OpenRouter's free tier right now (rate-limited). "
                        + "Anything already done is listed above - try again in a minute or two.");
                }

                return AgentModelReply.Malformed(
                    "The model returned nothing usable after several attempts. Try the request again.");
            }

            _consecutiveOverthinks = 0;
            OpenRouterToolCall? toolCall = response.ToolCalls?.FirstOrDefault();
            if (toolCall == null)
            {
                string text = (response.Text ?? string.Empty).Trim();

                // A turn with neither a tool call nor any text is a dropped turn, not an answer.
                // Treating it as one ended runs instantly with a cheerful "Done." having done
                // nothing at all, which is indistinguishable from the agent refusing to work.
                if (text.Length == 0)
                    return AgentModelReply.Malformed("That reply was empty. Call a tool, or answer the question in words.");

                return AgentModelReply.Answer(text) with { Reasoning = response.Reasoning };
            }

            if (!AgentToolNames.IsKnown(toolCall.Name))
            {
                CloudToolReliability.Record(_modelId, toolCall.Name, CloudToolOutcome.UnknownTool);
                return AgentModelReply.Malformed(
                    $"'{toolCall.Name}' is not an available tool. Use one of: {string.Join(", ", AgentToolNames.All)}.");
            }

            if (!TryReadArguments(toolCall.ArgumentsJson, out Dictionary<string, string> arguments, out string? error))
            {
                CloudToolReliability.Record(_modelId, toolCall.Name, CloudToolOutcome.InvalidArguments);
                if (LooksTruncated(toolCall.ArgumentsJson) && TrySalvageCutOffWrite(toolCall, response.Reasoning) is { } salvaged)
                    return salvaged;
                // Almost always a call cut off at the output limit mid-way through a file's
                // content. Resending the same request reproduces it, so ask for smaller parts.
                return AgentModelReply.Malformed(LooksTruncated(toolCall.ArgumentsJson)
                    ? TruncatedToolCallGuidance(toolCall.Name)
                    : $"The arguments for {toolCall.Name} were not valid JSON: {error}");
            }

            CloudToolReliability.Record(_modelId, toolCall.Name, CloudToolOutcome.Ok);
            _pendingToolCall = toolCall;
            _pendingReasoning = ShouldReturnReasoning(_modelId, _thinkingEnabled) ? ClipReasoning(response.Reasoning) : null;
            QueueBatchedReads(response.ToolCalls);
            return AgentModelReply.Tool(new AgentToolCall(toolCall.Name.ToLowerInvariant(), arguments)) with
            {
                Narration = AgentNarration.FromModelText(response.Text) ?? AgentNarration.FromReasoning(response.Reasoning),
                Said = AgentNarration.ForUser(response.Text),
                Reasoning = response.Reasoning
            };
        }

        /// <summary>Attempts per turn before the turn is reported as failed.</summary>
        private const int MaxAttempts = 3;

        /// <summary>How long one turn may stay silent, and run in total. Set from the effort level.</summary>
        internal AgentTurnLimits Limits { get; init; } = AgentTurnLimits.For(EffortLevel.Medium, selfHosted: false);

        /// <summary>How often the silence and total limits are checked. Overridable for tests.</summary>
        internal TimeSpan WatchdogInterval { get; init; } = TimeSpan.FromSeconds(5);

        private const int MaxConsecutiveTimeouts = 2;
        private int _consecutiveTimeouts;

        /// <summary>What the model is told after a step was stopped for taking too long.</summary>
        private const int MaxConsecutiveOverthinks = 3;
        private int _consecutiveOverthinks;
        private string? _lastTurnReasoningOnly;

        /// <summary>
        /// Set once a step planned without acting, and kept for the rest of the run. Telling the model
        /// "stop planning" is not enough: with thinking still on it planned the same app again from
        /// scratch, three times in a row; switched back on after one action, it went straight back to
        /// re-planning the whole design (owner runs, 2026-12-17). A model that overthinks this task
        /// therefore works the rest of it with thinking off, which leaves it nothing to do but answer
        /// or call a tool. Models whose thinking cannot be switched off still meet the thinking budget.
        /// </summary>
        private bool _actWithoutThinking;

        /// <summary>Whether this request asks the model to think first.</summary>
        internal bool ThinkingForNextTurn => _thinkingEnabled && !_actWithoutThinking;

        private bool ThinkingForNextTurnLogged => ThinkingForNextTurn;

        /// <summary>
        /// Set with <see cref="_actWithoutThinking"/>. Switching thinking off is not enough on its
        /// own: at Light and Medium it was already off on every request, and the owner's model
        /// reasoned at length anyway. So once a model has overthought this task, the rest of the
        /// run also gets a much tighter thinking budget, whatever the server does with the switch.
        /// </summary>
        private bool _overthoughtThisRun => _actWithoutThinking;

        /// <summary>
        /// Thinking budget (characters) for this cloud turn: the effort's, or a tighter one after an
        /// overthink. Measured in characters, not seconds: on a busy server most of a turn's time is
        /// spent waiting, and a 25-second limit stopped turns that had thought for 300 characters.
        /// </summary>
        internal int ThinkingBudgetChars()
        {
            if (!_overthoughtThisRun)
                return Limits.ThinkingChars;
            int chars = Limits.ThinkingChars > 0 ? Math.Min(Limits.ThinkingChars, TightThinkingChars) : TightThinkingChars;
            return chars;
        }

        internal const int TightThinkingChars = 4_000;

        /// <summary>Decides whether a write target already exists. Relative paths are resolved by the host.</summary>
        public Func<string, bool>? TargetExists { get; init; }

        /// <summary>
        /// Keeps the complete lines of a write_file/append_file call that was cut off, instead of
        /// discarding them. Never for edit_file, never over an existing file with write_file (that
        /// would replace it with a fragment), and only with at least
        /// <see cref="PartialFileWrite.MinimumLines"/> whole lines. The model is told plainly that the
        /// file is incomplete and where to continue.
        /// </summary>
        private AgentModelReply? TrySalvageCutOffWrite(OpenRouterToolCall toolCall, string? reasoning)
        {
            string tool = toolCall.Name.ToLowerInvariant();
            if (tool is not (AgentToolNames.WriteFile or AgentToolNames.AppendFile))
                return null;
            if (!PartialFileWrite.TryExtract(toolCall.ArgumentsJson, out string path, out string content, out int lines, out string lastLine))
                return null;
            if (tool == AgentToolNames.WriteFile)
            {
                bool exists = TargetExists != null
                    ? TargetExists(path)
                    : !System.IO.Path.IsPathRooted(path) || System.IO.File.Exists(path);
                if (exists)
                    return null;
            }

            var arguments = new Dictionary<string, string> { ["path"] = path, ["content"] = content };
            var call = new OpenRouterToolCall(toolCall.Id, tool, JsonSerializer.Serialize(arguments));
            _pendingToolCall = call;
            _pendingReasoning = ShouldReturnReasoning(_modelId, _thinkingEnabled) ? ClipReasoning(reasoning) : null;
            return AgentModelReply.Tool(new AgentToolCall(tool, arguments)) with
            {
                Narration = $"Saving the first {lines} lines of {System.IO.Path.GetFileName(path)}",
                Reasoning = reasoning,
                ObservationNote = PartialWriteNote(tool, path, lines, lastLine)
            };
        }

        internal static string PartialWriteNote(string tool, string path, int lines, string lastLine)
            => $"Partial: your {tool} call for {path} was too long for one call, so only its first {lines} complete lines were saved. "
               + "The file is INCOMPLETE. Continue it with append_file (about 150 lines per call), starting with the line that comes right after this one:\n"
               + (lastLine.Length > 200 ? lastLine[..200] : lastLine);

        /// <summary>How much of a stopped turn's plan is handed back to the model.</summary>
        internal const int OverthinkPlanChars = 2_500;

        /// <summary>What the model is told after it planned at length without calling a tool.</summary>
        /// <summary>
        /// What the model is told after a step that only planned. It gets back where its thinking
        /// ENDED, not where it began: the beginning is the open question ("which approach?"), so
        /// handing that back made it weigh the same options again on every step, while the end
        /// holds what it had settled on.
        /// </summary>
        /// <summary>The last step only planned: the next request asks for a tool call.</summary>
        private bool _requireToolNextTurn;

        internal static string OverthinkGuidance(string thought)
        {
            string text = (thought ?? string.Empty).Trim();
            string ending = text.Length > OverthinkPlanChars
                ? "… " + text[^OverthinkPlanChars..].TrimStart()
                : text;
            return "You spent this step thinking and did not call a tool, so nothing happened yet. "
                + "Your thinking so far is below; treat what it settled on as decided and do not reconsider it. "
                + "Take the first concrete step now with a tool call (for a new app: create the folder and write "
                + "the first file; a large file goes in parts, write_file for the first ~150 lines, then "
                + "append_file). A simple version that works comes first; improve it in later steps."
                + (ending.Length > 0 ? "\n\nWhere your thinking ended:\n" + ending : string.Empty);
        }

        /// <summary>How much of a long think is kept to hand back (its ending is what is sent).</summary>
        private const int MaxPlanKeptChars = 200_000;

        internal static string SlowTurnGuidance(string reason)
            => $"Your last step {reason} and was stopped before it finished, so that tool call did not run. "
                + "Continue the task with a smaller step: write a large file in parts (write_file for the first "
                + "~150 lines, then append_file for the rest), make one change per edit_file, and keep your "
                + "thinking short. Do not repeat the steps that already succeeded.";

        /// <summary>Overridable so tests do not actually wait.</summary>
        internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

        /// <summary>
        /// Sends one turn, retrying transport failures and empty responses.
        /// </summary>
        /// <remarks>
        /// Free-tier endpoints drop response bodies and return empty completions often enough that
        /// an agent which gives up on the first one is only "sometimes working". Retrying here
        /// rather than in the session keeps the conversation intact, and the backoff matters: an
        /// immediate retry against a provider that just failed usually fails again.
        /// </remarks>
        private async Task<OpenRouterChatResponse?> SendWithRetryAsync(CancellationToken token)
        {
            Exception? lastFailure = null;
            _lastTurnWasTruncatedToolCall = false;
            _lastTurnReasoningOnly = null;
            _lastTurnWasRateLimited = false;

            for (int attempt = 0; attempt < MaxAttempts; attempt++)
            {
                if (attempt > 0 && !_lastTurnWasRateLimited)
                {
                    // Exponential backoff with jitter (2 s, 4 s, ...), so a provider that just
                    // failed is not hit again at the same instant by every retry.
                    await Delay(BackoffDelay(attempt), token).ConfigureAwait(false);
                    await BackendLogService.LogEventAsync(
                        "ComputerAgent",
                        $"retrying turn (attempt {attempt + 1}/{MaxAttempts}): {lastFailure?.Message ?? "empty response"}")
                        .ConfigureAwait(false);
                }

                try
                {
                    // Streamed, not a single blocking request: a turn that writes a whole file can
                    // take minutes, and a blocking call showed nothing but "Thinking" for all of it
                    // (then hit the body-read timeout). Streaming keeps the connection observably
                    // alive and lets the UI show the tool call as it forms. The Workplace runs on
                    // exactly one model, so there is no cross-model fallback here.
                    // After a step that only planned, the next request must be a tool call
                    // (tool_choice "required"): a nudge alone let small models plan again; 16 of 17
                    // such nudges in the owner's log went to one small Hybrid model in a row.
                    using IDisposable? toolRequired = _requireToolNextTurn ? OpenRouterChatService.RequireToolCall() : null;
                    _requireToolNextTurn = false;
                    OpenRouterChatResponse response = await _service.SendConversationStreamAsync(
                        _messages,
                        _systemPrompt,
                        thinkingEnabled: ThinkingForNextTurn,
                        modelId: _modelId,
                        tools: AgentToolSchemas.All(),
                        onToken: OnText == null ? null : chunk => OnText(chunk),
                        cancellationToken: token,
                        maxTokensOverride: _service.IsCustomEndpointModel(_modelId) ? HybridLocalTurnMaxTokens : AgentTurnMaxTokens,
                        allowModelFallback: false,
                        onToolCallProgress: (name, chars) =>
                        {
                            _composingToolCall = true;
                            OnToolCallProgress?.Invoke(name, chars);
                        }).ConfigureAwait(false);

                    _lastTurnWasRateLimited = false;
                    bool hasToolCall = response.ToolCalls?.Count > 0;
                    bool hasText = !string.IsNullOrWhiteSpace(response.Text);
                    if (!hasToolCall && !hasText && response.Reasoning is { Length: > 2_000 } longThought)
                    {
                        _lastTurnReasoningOnly = longThought;
                        return null;
                    }
                    if (hasToolCall || hasText)
                    {
                        if (response.Usage != null)
                        {
                            OnTokenUsageRecorded?.Invoke(response.Usage.PromptTokens, response.Usage.CompletionTokens);
                        }
                        return response;
                    }

                    lastFailure = null;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (OpenRouterKeyExhaustedException exhausted)
                {
                    throw new AgentFatalException(exhausted.Message, exhausted);
                }
                catch (OpenRouterCustomEndpointFatalException fatal)
                {
                    if (AgentContextOverflowException.Matches(fatal.Message))
                        throw new AgentContextOverflowException(fatal.Message, fatal);
                    throw new AgentFatalException(fatal.Message, fatal);
                }
                catch (OpenRouterRateLimitedException rateLimited)
                {
                    // Free models share an upstream pool that throttles in bursts. Wait what the
                    // provider suggests (bounded) rather than burning the retries in two seconds.
                    lastFailure = rateLimited;
                    _lastTurnWasRateLimited = true;
                    if (attempt < MaxAttempts - 1)
                    {
                        // Honour the provider's retry-after; without one, back off exponentially.
                        int waitSeconds = Math.Clamp(rateLimited.RetryAfterSeconds > 0 ? rateLimited.RetryAfterSeconds : (int)Math.Ceiling(BackoffDelay(attempt + 2).TotalSeconds), 4, 30);
                        OnWaiting?.Invoke($"Model is rate-limited, retrying in {waitSeconds}s");
                        await Delay(TimeSpan.FromSeconds(waitSeconds), token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    lastFailure = ex;

                    // The same over-long request fails the same way every time: hand it back to
                    // the session, which compacts and asks again, instead of retrying it here.
                    if (AgentContextOverflowException.Matches(ex.Message))
                        throw new AgentContextOverflowException(ex.Message, ex);

                    // A model the provider has withdrawn fails the same way every time. Say so
                    // plainly instead of retrying and calling it a transient problem (Dots3-Note
                    // Preview free left OpenRouter in November 2026 and every run reported that).
                    if (IsModelWithdrawnFailure(ex.Message))
                        throw new AgentFatalException(
                            "The cloud model for this Workplace is no longer offered by the provider, so the agent could not start. "
                            + "Update Axiom, or switch Workplace to a local model, Hybrid Local or Axiom Cloud.", ex);

                    // Self-hosted servers (llama-server behind Ollama) reject a tool call that was
                    // cut off at the output limit with a 500 "invalid tool call arguments ...
                    // unexpected end of JSON input". The same request fails the same way every
                    // time, so stop retrying and have the model write in smaller parts instead.
                    if (IsTruncatedToolCallFailure(ex.Message))
                    {
                        _lastTurnWasTruncatedToolCall = true;
                        return null;
                    }
                }
            }

            return null;
        }

        /// <summary>Exponential backoff (2^attempt seconds, capped at 30) with +/-25% jitter.</summary>
        internal static TimeSpan BackoffDelay(int attempt)
        {
            double seconds = Math.Min(30, Math.Pow(2, Math.Max(1, attempt)));
            return TimeSpan.FromSeconds(seconds * (0.75 + Random.Shared.NextDouble() * 0.5));
        }

        /// <summary>True for a 404 that means the model itself is gone, not a passing outage.</summary>
        internal static bool IsModelWithdrawnFailure(string? message)
            => !string.IsNullOrEmpty(message)
                && message.Contains("404", StringComparison.Ordinal)
                && (message.Contains("no longer available", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("No endpoints found", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("not a valid model", StringComparison.OrdinalIgnoreCase));

        /// <summary>Output budget for one agent turn: enough for a sizeable file in one call.</summary>
        internal const int AgentTurnMaxTokens = 16384;

        /// <summary>
        /// Output budget for one turn on a Hybrid Local server. Self-hosted servers behind a
        /// gateway keep generating after the client disconnects, so a stopped turn occupies the
        /// GPU until it reaches this cap and the next request waits behind it. Writes are asked
        /// to stay under ~150 lines per call, so 8K tokens is ample and halves that wait.
        /// </summary>
        internal const int HybridLocalTurnMaxTokens = 8192;

        /// <summary>Streamed reply text, for a live view of the agent's final answer.</summary>
        public Action<string>? OnText { get; set; }

        /// <summary>(tool name, argument characters so far) while a tool call streams in.</summary>
        public Action<string, int>? OnToolCallProgress { get; set; }

        /// <summary>A short status while the turn is waiting (e.g. on a rate limit).</summary>
        public Action<string>? OnWaiting { get; set; }

        private bool _lastTurnWasTruncatedToolCall;

        // Whether the newest step added a picture (logged: the next turn reads it).
        private bool _lastAddedImage;

        /// <summary>
        /// Most pictures kept in the conversation at once. Past it, all but the newest earlier one
        /// are dropped together, so the conversation's earlier part changes once every few
        /// pictures instead of at every one.
        /// </summary>
        /// <remarks>
        /// Dropping an earlier picture rewrites the conversation where it was, and a server that
        /// reuses what it already read (llama.cpp's prompt cache, providers' prompt caching) must
        /// read everything after that point again. Owner run, 2026-12-20: dropping the oldest
        /// picture at every new screenshot made those steps on a self-hosted 30B model take about
        /// 7.5 minutes. Agent runs take at most 4 screenshots, so they now never rewrite.
        /// </remarks>
        internal const int MaxKeptImages = 4;
        private bool _lastTurnWasRateLimited;

        internal static bool IsTruncatedToolCallFailure(string? message)
        {
            string text = message ?? string.Empty;
            return text.Contains("invalid tool call arguments", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unexpected end of JSON", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>True when tool-call JSON stops part-way, i.e. it hit the output limit.</summary>
        internal static bool LooksTruncated(string? json)
        {
            string trimmed = (json ?? string.Empty).TrimEnd();
            if (trimmed.Length == 0)
                return false;

            int depth = 0;
            bool inString = false;
            bool escaped = false;
            foreach (char c in trimmed)
            {
                if (escaped) { escaped = false; continue; }
                if (inString)
                {
                    if (c == '\\') escaped = true;
                    else if (c == '"') inString = false;
                    continue;
                }

                if (c == '"') inString = true;
                else if (c is '{' or '[') depth++;
                else if (c is '}' or ']') depth--;
            }

            return inString || depth > 0;
        }

        internal static string TruncatedToolCallGuidance(string? toolName) =>
            $"Your {(string.IsNullOrWhiteSpace(toolName) ? "last tool call" : toolName + " call")} was cut off because it was too long for one reply, so nothing was written. "
            + "Write long files in parts: call write_file with the first part (about 150 lines at most), "
            + "then call append_file with each following part until the file is complete.";

        private OpenRouterToolCall? _pendingToolCall;
        private string? _pendingReasoning;

        /// <summary>
        /// DeepSeek thinking mode (DeepSeek 4.1F-1017, through Axiom Cloud or the user's own key) expects the
        /// assistant's reasoning_content back on the following requests of the same tool loop.
        /// Other families either ignore it or use signed formats Axiom does not carry, so the
        /// field is only sent where it is documented to matter.
        /// </summary>
        internal static bool ShouldReturnReasoning(string? modelId, bool thinkingEnabled) =>
            thinkingEnabled
            && !string.IsNullOrWhiteSpace(modelId)
            && (modelId.Contains("deepseek", StringComparison.OrdinalIgnoreCase)
                || string.Equals(modelId, OpenRouterChatService.AxiomManagedModelId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(modelId, OpenRouterChatService.DeepSeekV4F1017ModelId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(modelId, OpenRouterChatService.LegacyThrenody10ModelId, StringComparison.OrdinalIgnoreCase));

        /// <summary>Very long reasoning is cut from the front: the conclusion that led to the call is at the end.</summary>
        internal static string? ClipReasoning(string? reasoning)
        {
            if (string.IsNullOrWhiteSpace(reasoning))
                return null;
            const int max = 12000;
            return reasoning.Length <= max ? reasoning : reasoning[^max..];
        }

        private void AppendExchange(AgentExchange exchange, int index)
        {
            // Session notes ("(invalid)", "(transport)", "(verification)") are not real tool calls.
            // Sending them as function calls named "(verification)" is rejected by providers that
            // validate function names, so they go to the model as a plain message instead.
            if (exchange.Call.Tool.StartsWith('('))
            {
                _pendingToolCall = null;
                _pendingReasoning = null;
                // A message the user typed mid-run is theirs, not Axiom's: no "[Axiom]" prefix.
                string text = string.Equals(exchange.Call.Tool, AgentSession.UserMessageTool, StringComparison.Ordinal)
                    ? exchange.Observation
                    : "[Axiom] " + exchange.Observation;
                _messages.Add(new OpenRouterMessage("user", text, PreserveFullText: true));
                return;
            }

            // Pair the assistant's tool call with its result. When the call came from the provider
            // its real id is reused; a locally synthesised id keeps the shape valid otherwise.
            string argsJson = exchange.Call.Arguments.Count > 0
                ? JsonSerializer.Serialize(exchange.Call.Arguments)
                : "{}";
            OpenRouterToolCall call = _pendingToolCall
                ?? new OpenRouterToolCall($"call_{index}", exchange.Call.Tool, argsJson);
            _pendingToolCall = null;
            string? reasoning = _pendingReasoning;
            _pendingReasoning = null;
            if (_nativeCalls.TryGetValue(exchange.Call, out var sent))
            {
                call = sent.Call;
                reasoning = sent.Reasoning;
            }
            else
            {
                _nativeCalls[exchange.Call] = (call, reasoning);
            }

            bool preserveToolText = string.Equals(exchange.Call.Tool, AgentToolNames.ReadFile, StringComparison.OrdinalIgnoreCase);
            _messages.Add(new OpenRouterMessage("assistant", string.Empty, ToolCalls: [call], ReasoningContent: reasoning, AgentStep: true));
            _messages.Add(new OpenRouterMessage("tool", exchange.Observation, ToolCallId: call.Id, PreserveFullText: preserveToolText, AgentStep: true));

            _lastAddedImage = false;
            if (!string.IsNullOrWhiteSpace(exchange.ImageDataUrl) && _service.SupportsImageInput(_modelId))
            {
                _lastAddedImage = true;
                var visualIndices = new List<int>();
                for (int m = 0; m < _messages.Count; m++)
                {
                    if (_messages[m].ImageDataUrls is { Count: > 0 }
                        && _messages[m].Role == "user"
                        && _messages[m].Text.StartsWith("[Visual observation attached", StringComparison.Ordinal))
                    {
                        visualIndices.Add(m);
                    }
                }
                // Room for this one: keep them all. Otherwise keep only the newest earlier picture.
                if (visualIndices.Count < MaxKeptImages)
                    visualIndices.Clear();
                while (visualIndices.Count > 1)
                {
                    int oldestIdx = visualIndices[0];
                    visualIndices.RemoveAt(0);
                    // The note stays (kept in full): dropped later by the history trimmer, it would
                    // change the conversation again at its old place.
                    _messages[oldestIdx] = _messages[oldestIdx] with { ImageDataUrls = null };
                }

                _messages.Add(new OpenRouterMessage(
                    "user",
                    "[Visual observation attached from tool output above — inspect this image carefully to verify visual output, rendering, and UI layout.]",
                    PreserveFullText: true,
                    ImageDataUrls: [exchange.ImageDataUrl]));
            }
        }

        private static bool TryReadArguments(string json, out Dictionary<string, string> arguments, out string? error)
        {
            arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            error = null;
            if (string.IsNullOrWhiteSpace(json))
                return true;

            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return true;

                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    arguments[property.Name] = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                        _ => property.Value.ToString()
                    };
                }

                return true;
            }
            catch (JsonException ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}
