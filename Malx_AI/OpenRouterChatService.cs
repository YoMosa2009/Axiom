using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Malx_AI
{
    public sealed record OpenRouterToolDefinition(string Name, string Description, JsonObject ParametersSchema);

    public sealed record OpenRouterToolCall(string Id, string Name, string ArgumentsJson);

    public sealed record OpenRouterMessage(
        string Role,
        string Text,
        string? ToolCallId = null,
        IReadOnlyList<OpenRouterToolCall>? ToolCalls = null,
        // Marks the active task payload inside agentic tool loops. Once a tool-call turn is
        // appended, the payload message is no longer the *final* message, and history trimming
        // previously capped it at the per-message limit — silently severing artifact iteration,
        // document grounding, and council role context from iteration 2 onward.
        bool PreserveFullText = false,
        // data: URLs for attached images; emitted as multipart image_url content parts so
        // vision-capable cloud models can actually see image attachments.
        IReadOnlyList<string>? ImageDataUrls = null,
        // The model's own reasoning for an assistant tool-call turn, sent back on the next
        // request. DeepSeek's thinking mode expects reasoning_content to round-trip within one
        // tool loop; dropping it degrades the next step or is rejected outright.
        string? ReasoningContent = null,
        // A step of a running agent: not cut per message and not dropped for the message count.
        // The agent compacts its own history by size; the size budgets here still apply.
        bool AgentStep = false);

    public sealed record OpenRouterChatResponse(
        string Text,
        string Reasoning,
        IReadOnlyList<OpenRouterToolCall> ToolCalls,
        OpenRouterTokenUsage? Usage = null,
        // The reply stopped because it reached the output limit.
        bool CutOffByLimit = false);

    /// <param name="IsEstimated">True when the server reported no usage and Axiom estimated it
    /// from the prompt estimate and the streamed characters (about 4 per token).</param>
    public sealed record OpenRouterTokenUsage(
        int PromptTokens,
        int CompletionTokens,
        int TotalTokens,
        bool IsEstimated = false,
        // Input tokens the provider served from its prompt cache (OpenAI-style
        // prompt_tokens_details.cached_tokens, or DeepSeek's prompt_cache_hit_tokens).
        int CachedPromptTokens = 0,
        // How a llama.cpp server spent the request (its "timings"), when it reports them.
        ServerTimings? Timings = null);

    /// <summary>
    /// A llama.cpp server's own account of one request: prompt tokens it had to process, how
    /// long that took, tokens reused from its cache, and generation. The only direct evidence of
    /// where a slow self-hosted step went (owner run, 2026-12-20: steps after a screenshot took
    /// 3.5 to 7.5 minutes while others took seconds).
    /// </summary>
    public sealed record ServerTimings(int PromptTokens, double PromptMs, int CachedTokens, int GeneratedTokens, double GeneratedMs)
    {
        public override string ToString()
            => $"prompt:{PromptTokens}tok/{PromptMs / 1000:0.0}s cached:{CachedTokens} gen:{GeneratedTokens}tok/{GeneratedMs / 1000:0.0}s";
    }

    public sealed record AxiomSubscriptionBalance(long AllowanceMicros, long SpentMicros, long ReservedMicros, long AvailableMicros);

    public sealed record AxiomSubscriptionUsageWindow(long UsedMicros, long LimitMicros, double UsedPercent, bool Active, DateTimeOffset? ResetsAt, int? WindowHours = null);

    public sealed record AxiomSubscriptionUsage(AxiomSubscriptionUsageWindow Session, AxiomSubscriptionUsageWindow Week);

    public sealed record AxiomSubscriptionStatus(string Service, bool Sandbox, decimal MonthlyUsd,
        AxiomSubscriptionBalance Balance, DateTimeOffset? RenewsAt,
        AxiomSubscriptionUsage? Usage = null, string? ModelLabel = null, string? BillingStatus = null,
        AxiomSubscriptionTrial? Trial = null);

    /// <summary>The gateway's one-time free credit for a verified account (off unless the gateway offers it).</summary>
    public sealed record AxiomSubscriptionTrial(bool Offered, bool Eligible, bool Claimed, bool Active,
        long AllowanceMicros, DateTimeOffset? EndsAt);

    public sealed record AxiomTrialStartResult(bool Granted, HttpStatusCode? StatusCode, string? ErrorCode, string? ErrorMessage);

    public sealed record AxiomSubscriptionReadResult(AxiomSubscriptionStatus? Status, bool Unauthorized);

    public sealed record AxiomSubscriptionLinkResult(Uri? Url, HttpStatusCode? StatusCode, string? ErrorCode, string? ErrorMessage);

    public sealed class OpenRouterCustomEndpointFatalException : InvalidOperationException
    {
        public OpenRouterCustomEndpointFatalException(string message) : base(message) { }
    }

    // Thrown when every model in the fallback chain is rate-limited (429) and there is nowhere
    // left to fall back to. Carries the provider-suggested retry delay so callers can wait briefly
    // and retry instead of treating a transient free-tier throttle as a hard failure.
    public sealed class OpenRouterRateLimitedException : Exception
    {
        public int RetryAfterSeconds { get; }

        public OpenRouterRateLimitedException(string modelLabel, int retryAfterSeconds)
            : base($"OpenRouter rate-limited {modelLabel} (429). Check your OpenRouter usage/credits or try again shortly.")
        {
            RetryAfterSeconds = Math.Max(0, retryAfterSeconds);
        }
    }

    // Thrown when the API key itself has no usage left — out of credits (402) or past the
    // free-tier daily request cap. Distinct from a transient 429 throttle: every free model
    // shares the same key quota, so retrying or switching models cannot help until the quota
    // resets or the user adds credits. Callers surface this as a user-facing notification.
    public sealed class OpenRouterKeyExhaustedException : Exception
    {
        public bool IsDailyLimit { get; }
        public bool IsCustomEndpoint { get; }

        public OpenRouterKeyExhaustedException(bool isDailyLimit, bool isCustomEndpoint = false)
            : base(isCustomEndpoint
                ? "Axiom's subscription or custom endpoint usage allowance is too low to continue. Check your balance or Usage tab in Settings, or switch to a local model."
                : isDailyLimit
                ? "Your OpenRouter API key has used up its free daily request quota. Cloud responses will resume when the quota resets (midnight UTC), or add credits at openrouter.ai to raise the limit."
                : "Your OpenRouter API key is out of credits. Add credits at openrouter.ai or switch to a local model to continue.")
        {
            IsDailyLimit = isDailyLimit;
            IsCustomEndpoint = isCustomEndpoint;
        }
    }

    public sealed record OpenRouterInferenceSettingsSnapshot(
        double Temperature,
        double TopP,
        int ContextWindowTokens,
        string ModelLabel);

    public sealed record OpenRouterModelProfile(
        string AliasId,
        string AliasLabel,
        string PrimaryApiModelId,
        string[] AlternativeApiModelIds,
            bool IsCodeSpecialized,
            int ApproximateContextWindowTokens,
            int DefaultMaxCompletionTokens = 8192,
            bool IsCustomEndpoint = false,
            bool KnownImageInput = false,
            bool IsManagedEndpoint = false)
    {
        public IEnumerable<string> AllApiModelIds
        {
            get
            {
                yield return PrimaryApiModelId;
                foreach (string modelId in AlternativeApiModelIds ?? [])
                    yield return modelId;
            }
        }
    }

    public enum OpenRouterConnectionTestFailureReason
    {
        None,
        InvalidKey,
        RequestFormatError,
        RateLimited,
        ProviderUnavailable,
        NetworkError,
        Failed
    }

    public sealed class OpenRouterChatService
    {
        internal const string AxiomSubscriptionModel = "deepseek/deepseek-v4.1-flash-1017";
        public event Action<OpenRouterTokenUsage>? TokenUsageRecorded;

        private static readonly HttpClient Http = new();
        private static readonly HttpClient CustomEndpointHttp = new()
        {
            Timeout = TimeSpan.FromMinutes(8)
        };
        private static readonly string[] CodingRequestSignals =
        [
            "write", "code", "script", "function", "program", "generate", "build", "create", "implement",
            "python", "javascript", "c#", "java", "html", "css", "sql", "debug", "fix this", "error", "bug"
        ];
        private static readonly string[] PythonRequestSignals =
        [
            "python", "python 3", "main.py", "online python compiler", "python compiler", "python interpreter"
        ];
        // The two selectable aliases intentionally map to exactly one requested OpenRouter model.
        // Cross-profile fallback is handled only after a real request failure, so selecting Edios
        // or Hepha never silently resolves to a different model during catalog discovery.
        private static readonly OpenRouterModelProfile[] SupportedModelProfiles =
        [
            new(
                AliasId: Edios15ModelId,
                AliasLabel: Edios15ModelLabel,
                // 2026-12-20: Gemma 4 31B (free) kept returning 429 "rate-limited upstream".
                // Gemma 4 26B A4B has its own limits, 100% uptime over the last day, and images.
                PrimaryApiModelId: "google/gemma-4-26b-a4b-it:free",
                AlternativeApiModelIds: [],
                IsCodeSpecialized: false,
                ApproximateContextWindowTokens: 262144,
                DefaultMaxCompletionTokens: 8192,
                KnownImageInput: true),
            new(
                AliasId: Hepha25CoderModelId,
                AliasLabel: Hepha25CoderModelLabel,
                // 2026-12-20: Nemotron 3 Ultra (free) had 0% uptime on OpenRouter over the last day
                // and took no images. Nemotron 3.5 Super VL codes, takes images, ~95% uptime.
                PrimaryApiModelId: "nvidia/nemotron-3.5-super-vl:free",
                AlternativeApiModelIds: [],
                IsCodeSpecialized: true,
                ApproximateContextWindowTokens: 1000000,
                DefaultMaxCompletionTokens: 16384,
                KnownImageInput: true),
            new(
                AliasId: DeepSeekV4F1017ModelId,
                AliasLabel: DeepSeekV4F1017ModelLabel,
                PrimaryApiModelId: DeepSeekV4F1017ApiModelId,
                AlternativeApiModelIds: [LegacyThrenody10ApiModelId],
                IsCodeSpecialized: true,
                ApproximateContextWindowTokens: 1048576,
                DefaultMaxCompletionTokens: 16384,
                KnownImageInput: true)
        ];
        private static readonly OpenRouterModelProfile[] WorkplaceOnlyModelProfiles =
        [
            new(
                AliasId: WorkplaceCouncilDefaultModelId,
                AliasLabel: WorkplaceCouncilDefaultModelLabel,
                // Exactly one model for Council / Single Model / Agent Access / Computer Use: a
                // mid-task swap breaks role continuity, and every Workplace feature (Computer Use
                // screenshots, image attachments) needs image input, so there are no alternates.
                PrimaryApiModelId: "nvidia/nemotron-3.5-super-vl:free",
                AlternativeApiModelIds: [],
                IsCodeSpecialized: true,
                ApproximateContextWindowTokens: 1_000_000,
                DefaultMaxCompletionTokens: 16384,
                // Known to take images, so Computer Use is not blocked before the model catalog
                // has been fetched (the name alone gives no hint that it can see).
                KnownImageInput: true)
        ];
        private const string AuthKeyUrl = "https://openrouter.ai/api/v1/auth/key";
        private const string KeyInfoUrl = "https://openrouter.ai/api/v1/key";
        private const string ModelsUrl = "https://openrouter.ai/api/v1/models";
        private const string ChatCompletionsUrl = "https://openrouter.ai/api/v1/chat/completions";
        private string CustomEndpointChatCompletionsUrl => _customEndpointBaseUrl.TrimEnd('/') + "/chat/completions";
        private string ManagedEndpointChatCompletionsUrl => _managedEndpointBaseUrl.TrimEnd('/') + "/chat/completions";
        private static readonly Regex TokenWordRegex = new(@"[A-Za-z0-9_]+|[^\sA-Za-z0-9_]", RegexOptions.Compiled);
        private static readonly Regex RetryAfterSecondsRegex = new("\"retry_after_seconds\"\\s*:\\s*(?<value>\\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // Two short same-model retries for 502/503/504 (jittered, capped at a few seconds).
        private const int TransientOpenRouterRetryLimit = 2;
        // Some routed free-tier providers — notably Gemma-family fallbacks, whose tokenizer pad token
        // is the literal "<pad>" — can degenerate into emitting an endless run of padding/sentinel
        // tokens instead of real content. That is the "<pad><pad><pad>…" council Builder failure: the
        // model produces no answer, just sentinels. These tokens never carry meaning, so they are
        // stripped from every text surface, and a sustained run mid-stream is treated as a provider
        // degeneration that trips the model-fallback chain.
        private static readonly Regex PadSentinelTokenRegex = new(
            @"<\s*\|?\s*/?\s*pad\s*/?\s*\|?\s*>|\[\s*PAD\s*\]|<\|endofpad\|>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // Degenerate free-tier providers can emit NUL and other C0 control characters as trailing
        // garbage. They render as empty boxes in every text surface and end up inside written files,
        // so they are stripped everywhere alongside the pad sentinels. Tab/CR/LF are kept.
        private static readonly Regex ControlCharacterRegex = new(
            @"[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F\uFFFE\uFFFF]",
            RegexOptions.Compiled);
        // This many consecutive content deltas that are PURE padding sentinels (nothing left after
        // stripping) while no real answer has accumulated marks the provider as degenerate.
        private const int PadDegenerationConsecutiveDeltaLimit = 24;
        // Context budgets. All routed models expose ~131k-token windows, so these caps exist only to
        // stop runaway growth — not to shave intentional pipeline content. The old caps (3,200-char
        // system prompt / 2,400 chars per message / 14,000 chars total) silently severed council role
        // boosts, document context, and artifact-iteration payloads that the app deliberately built.
        // The system prompt cap must comfortably exceed the normal-chat cloud document budget
        // (document context is appended at the *end* of the system prompt — a tail-truncating
        // cap below that budget silently severs attached documents from the model).
        private const int SystemPromptCharacterLimit = 80000;
        // The user's own endpoint is served by a small, self-hosted context window. Its Council payload is the
        // working state for the current task, so allowing broad cloud-role instructions to consume
        // most of the request leaves the model unable to attend to the code and requirements.
        private const double CustomEndpointSystemPromptShare = 0.30d;
        private const int CustomEndpointMinimumSystemPromptTokens = 768;
        private const int PerHistoryMessageCharacterLimit = 8000;
        private const int ConversationHistoryCharacterBudget = 48000;
        private const int ConversationHistoryMessageLimit = 24;
        private string _apiKey = string.Empty;
        private string _customEndpointBaseUrl = string.Empty;
        private string _customEndpointApiKey = string.Empty;
        private string _customEndpointModelId = string.Empty;
        private int _customEndpointContextWindowTokens = CustomEndpointContextWindowTokens;
        private bool _customEndpointSupportsImageInput;
        private bool _customEndpointMetadataLoaded;
        private bool _customEndpointMetadataProbed;
        private bool _customEndpointContextWindowAdvertised;
        // Set only when the server's model list names reasoning_effort in supported_parameters.
        private bool _customEndpointSupportsReasoningEffort;

        // Set when the server's loaded chat template has an enable_thinking switch (llama.cpp /props).
        private bool _customEndpointThinkingSwitchable;
        private string _managedEndpointBaseUrl = string.Empty;
        private string _managedEndpointToken = string.Empty;
        private List<(string Id, string Label, bool IsFree)> _availableModels = new();
        private readonly Dictionary<string, HashSet<string>> _modelSupportedParameters = new(StringComparer.OrdinalIgnoreCase);

        // Per-model native thinking from the model list's "reasoning" object (NativeReasoning).
        private readonly Dictionary<string, NativeReasoningInfo> _modelReasoning = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _loggedReasoningDecisions = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>What the model list says about a model's own thinking, when it says anything.</summary>
        public NativeReasoningInfo? GetNativeReasoning(string modelId)
        {
            string resolved = ResolveApiModelIdForReasoning(modelId);
            return _modelReasoning.TryGetValue(resolved, out NativeReasoningInfo? info) ? info : null;
        }

        private string ResolveApiModelIdForReasoning(string modelId)
        {
            if (_modelReasoning.ContainsKey(modelId ?? string.Empty))
                return modelId!;
            OpenRouterModelProfile? profile = FindModelProfile(modelId ?? string.Empty);
            return profile?.AllApiModelIds.FirstOrDefault(_modelReasoning.ContainsKey) ?? modelId ?? string.Empty;
        }

        /// <summary>Logs each model's thinking decision once per change, so a run's log shows it.</summary>
        private void NoteReasoningDecision(string modelId, NativeReasoningInfo info, NativeReasoningDecision decision)
        {
            string text = info.Describe() + " -> " + decision.Describe() + " at " + EffortPolicy.DisplayName(EffortPolicy.Current);
            lock (_loggedReasoningDecisions)
            {
                if (_loggedReasoningDecisions.TryGetValue(modelId, out string? last) && last == text)
                    return;
                _loggedReasoningDecisions[modelId] = text;
            }
            _ = BackendLogService.LogEventAsync("NativeReasoning", $"model:{modelId} {text}");
        }
        private readonly HashSet<string> _imageInputModelIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _tokenUsageGate = new();
        private OpenRouterTokenUsage? _lastTokenUsage;
        private double _promptTokenEstimateCorrectionFactor = 1d;

        static OpenRouterChatService()
        {
            // Covers slow connection establishment. Once response headers arrive, the stricter
            // streaming deadlines below take over so a provider cannot leave the UI waiting.
            Http.Timeout = TimeSpan.FromSeconds(90);
        }

        // HttpClient.Timeout stops covering the connection the moment SendAsync returns with
        // ResponseHeadersRead — reading the body afterwards has NO deadline. A free-tier provider
        // that accepts the request (200 + SSE headers) and then stalls used to hold the read loop
        // — and the whole chat turn — open forever: the "endless loading" hang. These deadlines
        // cover the body phase so a stall becomes a model-fallback instead of a frozen turn.
        //
        // Line-level idle: OpenRouter emits keep-alive comment lines every few seconds while a
        // provider queues, so a healthy stream is never silent for long — a long line gap means
        // the connection is dead.
        private static readonly TimeSpan StreamFirstLineIdleTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan CustomEndpointStreamFirstLineIdleTimeout = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan StreamLineIdleTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan CustomEndpointStreamLineIdleTimeout = TimeSpan.FromSeconds(90);
        // Wall-clock deadline for the first meaningful delta (content/reasoning/tool call).
        // Keep-alive comments reset the line-idle timer, so a zombie provider queue that never
        // starts generating needs its own bound.
        private static readonly TimeSpan StreamFirstContentTimeout = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan CustomEndpointStreamFirstContentTimeout = TimeSpan.FromSeconds(180);
        private static readonly TimeSpan CustomEndpointToolCallFirstContentTimeout = TimeSpan.FromMinutes(8);
        // Absolute ceiling for one streamed response. Generous: a slow free-tier provider
        // streaming a long deliverable stays well under this; only a runaway/zombie stream hits it.
        // Agent turns that write a whole file in one tool call run long on free tiers.
        private static readonly TimeSpan StreamTotalDurationLimit = TimeSpan.FromMinutes(10);

        /// <summary>
        /// How long a stream may carry only keep-alives before it counts as stalled. With tools
        /// attached the first real delta can take minutes on any provider: some return a tool call
        /// whole rather than streaming its arguments, and free tiers queue. OpenRouter used to get
        /// 45 seconds here even with tools, so an agent step writing a file was cut off, resent and
        /// queued again, six times in a row, and the step never finished (owner run, 2026-12-17).
        /// The agent's own turn watchdog still bounds how long a step may stay silent.
        /// </summary>
        internal static TimeSpan FirstContentTimeout(bool customTransport, bool hasTools)
            => hasTools
                ? CustomEndpointToolCallFirstContentTimeout
                : customTransport ? CustomEndpointStreamFirstContentTimeout : StreamFirstContentTimeout;
        // Non-streamed body reads after ResponseHeadersRead have the same unbounded-read exposure.
        private static readonly TimeSpan NonStreamBodyReadTimeout = TimeSpan.FromSeconds(100);

        private static async Task<string> ReadBodyWithTimeoutAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bodyCts.CancelAfter(NonStreamBodyReadTimeout);
            try
            {
                return await response.Content.ReadAsStringAsync(bodyCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException("OpenRouter stopped sending the response body. Try again shortly or switch models.");
            }
        }

        private const string LegacyEidos1ModelId = "eidos-1";
        private const string LegacyEidos1ApiModelId = "google/gemma-4-26b-a4b-it:free";
        private const string LegacyHepha1ModelId = "hepha-1";
        private const string LegacyHepha1ApiModelId = "nvidia/nemotron-3-super-120b-a12b:free";
        public const string Edios15ModelId = "edios-1.5";
        public const string Edios15ModelLabel = "Edios 1.5";
        public const string Hepha25CoderModelId = "hepha-2.5-coder";
        public const string Hepha25CoderModelLabel = "Hepha 2.5 Coder";
        public const string DeepSeekV4F1017ModelId = "deepseek-v4f-1017";
        // The same model as AxiomManagedModelLabel, paid with the user's own OpenRouter key. The
        // suffix keeps the two apart, because FindModelProfile also accepts a label.
        public const string DeepSeekV4F1017ModelLabel = "DeepSeek 4.1F-1017 (your key)";
        private const string LegacyDeepSeekV4F1017ModelLabel = "DeepSeek V4F 1017";
        public const string DeepSeekV4F1017ApiModelId = "deepseek/deepseek-v4.1-flash-1017";
        public const string DeepSeekV4F1017OpenRouterDisplayName = "DeepSeek: DeepSeek V4.1 Flash 1017";
        // Retired names of this profile ("Threnody 1.0" ran on plain DeepSeek V4.1 Flash). Used ONLY to migrate
        // saved selections, sessions and card labels to the current profile.
        public const string LegacyThrenody10ModelId = "threnody-1.0";
        private const string LegacyThrenody10ModelLabel = "Threnody 1.0";
        private const string LegacyThrenody10ApiModelId = "deepseek/deepseek-v4.1-flash";
        private const string LegacyThrenody10OpenRouterDisplayName = "DeepSeek: DeepSeek V4.1 Flash";

        /// <summary>Maps a retired model name saved with an old message to its current name; other labels pass through.</summary>
        public static string MigrateLegacyModelLabel(string? label)
        {
            if (string.Equals(label?.Trim(), LegacyThrenody10ModelLabel, StringComparison.OrdinalIgnoreCase)
                || string.Equals(label?.Trim(), LegacyThrenody10OpenRouterDisplayName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(label?.Trim(), LegacyDeepSeekV4F1017ModelLabel, StringComparison.OrdinalIgnoreCase))
                return DeepSeekV4F1017ModelLabel;
            if (string.Equals(label?.Trim(), LegacyCustomEndpointModelLabel, StringComparison.OrdinalIgnoreCase))
                return CustomEndpointModelLabel;
            return label ?? string.Empty;
        }
        public const string WorkplaceCouncilDefaultModelId = "workplace-gpt-oss-20b";
        public const string WorkplaceCouncilDefaultModelLabel = "NVIDIA: Nemotron 3.5 Super VL (free)";
        public const string CustomEndpointModelId = "custom-endpoint";
        public const string CustomEndpointModelLabel = "Your Endpoint";
        private const string LegacyCustomEndpointModelLabel = "Kestral 1";
        public const string AxiomManagedModelId = "axiom-deepseek-4.1f-1017";
        public const string AxiomManagedModelLabel = "DeepSeek 4.1F-1017";
        // Used only when the server does not advertise a window of its own. It must stay
        // conservative: an OpenAI-compatible local server (Ollama is the common one) exposes no
        // serving-time window at all, and its real one is a few thousand tokens regardless of what
        // the model was trained for. Over-declaring does not fail cleanly — it produces context
        // thrashing, multi-minute stalls, or a runner that dies mid-stream ("model runner has
        // unexpectedly stopped"). Under-declaring only costs some conversation history, so an
        // unverified endpoint gets this figure and is upgraded the moment the server reports one.
        public const int CustomEndpointContextWindowTokens = 8192;
        public const int CustomEndpointDefaultMaxCompletionTokens = 4096;
        public const string DefaultModelId = Edios15ModelId;
        public const string DefaultModelLabel = Edios15ModelLabel;
        public static string WorkplaceCouncilDisplayLabel => SupportedModelProfiles
            .Concat(WorkplaceOnlyModelProfiles)
            .FirstOrDefault(profile => string.Equals(profile.AliasId, WorkplaceCouncilDefaultModelId, StringComparison.OrdinalIgnoreCase))?.AliasLabel
            ?? WorkplaceCouncilDefaultModelLabel;

        public OpenRouterConnectionTestFailureReason LastTestFailureReason { get; private set; }
        public string DetectedModelId { get; private set; } = DefaultModelId;
        public string DetectedModelLabel { get; private set; } = DefaultModelLabel;
        public IReadOnlyList<(string Id, string Label)> SelectableModels => SupportedModelProfiles.Select(profile => (profile.AliasId, profile.AliasLabel)).ToArray();

        public string ResolveModelLabel(string modelId)
        {
            OpenRouterModelProfile profile = FindModelProfile(modelId);
            return profile?.AliasLabel ?? DefaultModelLabel;
        }

        public string NormalizeSelectableModelId(string modelId)
        {
            return NormalizeModelId(modelId);
        }

        public bool IsSelectableModelAvailable(string modelId)
        {
            OpenRouterModelProfile profile = FindModelProfile(modelId);
            if (profile?.IsManagedEndpoint == true)
                return HasValidManagedEndpoint;
            if (profile?.IsCustomEndpoint == true)
                return true;

            if (_availableModels.Count == 0)
                return true;

            return profile != null && ResolveAvailableApiModelId(profile) != null;
        }

        public string DescribeModelSelection(string modelId)
        {
            OpenRouterModelProfile profile = FindModelProfile(modelId) ?? SupportedModelProfiles[0];
            if (profile.IsManagedEndpoint)
                return "Axiom subscription cloud model (DeepSeek V4.1 Flash 1017 via DigitalOcean) with 1M context, vision, and tool calling.";
            return profile.IsCodeSpecialized
                ? "Code-specialized cloud profile tuned for coding, agentic tool use, debugging, and built-in reasoning-aware execution."
                : "General reasoning cloud profile tuned for tool outputs, structured context blocks, and direct execution-focused answers.";
        }

        /// <summary>The user's model_settings.json (set by the app at start-up; null in tests).</summary>
        public static string? ModelSettingsUserFilePath { get; set; }

        public int GetApproximateContextWindowTokens(string modelId)
        {
            OpenRouterModelProfile profile = FindModelProfile(modelId) ?? SupportedModelProfiles[0];
            // The 32768 floor is a no-op for every real OpenRouter profile (all >=131072) but would
            // be a 4x overestimate for a custom endpoint's real, often much smaller, declared window.
            return profile.IsCustomEndpoint
                ? profile.ApproximateContextWindowTokens
                : Math.Max(32768, profile.ApproximateContextWindowTokens);
        }

        /// <summary>
        /// How many history messages a request to this model keeps before the oldest are dropped.
        /// The agent compacts its own history below this, so the request trimmer never silently
        /// drops the start of a run (which also changed the cached prefix on every turn).
        /// </summary>
        public int GetConversationHistoryMessageLimit(string modelId) =>
            GetConversationHistoryMessageLimit(FindModelProfile(modelId) ?? SupportedModelProfiles[0]);

        public OpenRouterInferenceSettingsSnapshot GetInferenceSettingsSnapshot(string modelId, bool isCodingRequest = false, bool isPythonRequest = false)
        {
            OpenRouterModelProfile profile = FindModelProfile(modelId) ?? SupportedModelProfiles[0];
            return new OpenRouterInferenceSettingsSnapshot(
                ResolveTemperature(profile, isCodingRequest, isPythonRequest),
                ResolveTopP(profile, isCodingRequest),
                profile.IsCustomEndpoint
                    ? profile.ApproximateContextWindowTokens
                    : Math.Max(32768, profile.ApproximateContextWindowTokens),
                profile.AliasLabel);
        }

        public int EstimateTokenCount(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return 0;

            int matches = TokenWordRegex.Matches(text).Count;
            int newlineOverhead = text.Count(c => c == '\n');
            int codeWeight = text.Count(c => c is '{' or '}' or '(' or ')' or '[' or ']' or ';' or '<' or '>' or '=' or '_' or '/' or '\\');
            return Math.Max(1, matches + newlineOverhead + (codeWeight / 6));
        }

        public int EstimateConversationTokens(IEnumerable<OpenRouterMessage>? messages, string? systemPrompt = null)
        {
            int total = EstimateTokenCount(systemPrompt);

            foreach (OpenRouterMessage message in messages ?? [])
            {
                if (message == null)
                    continue;

                total += 4;
                total += EstimateTokenCount(message.Role);
                total += EstimateTokenCount(message.Text);
                total += EstimateTokenCount(message.ToolCallId);
                total += (message.ImageDataUrls?.Count ?? 0) * 1024;

                if (message.ToolCalls?.Count > 0)
                {
                    foreach (OpenRouterToolCall toolCall in message.ToolCalls)
                    {
                        total += 8;
                        total += EstimateTokenCount(toolCall?.Name);
                        total += EstimateTokenCount(toolCall?.ArgumentsJson);
                    }
                }
            }

            return Math.Max(0, total);
        }

        public int EstimateTokenCountForBudget(string? text)
        {
            return ApplyPromptTokenCorrection(EstimateTokenCount(text));
        }

        public int EstimateConversationTokensForBudget(IEnumerable<OpenRouterMessage>? messages, string? systemPrompt = null)
        {
            return ApplyPromptTokenCorrection(EstimateConversationTokens(messages, systemPrompt));
        }

        public OpenRouterTokenUsage? LastTokenUsage
        {
            get
            {
                lock (_tokenUsageGate)
                    return _lastTokenUsage;
            }
        }

        public double PromptTokenEstimateCorrectionFactor
        {
            get
            {
                lock (_tokenUsageGate)
                    return _promptTokenEstimateCorrectionFactor;
            }
        }

        public string BuildSystemPromptForModel(string selectedModelId, string baseSystemPrompt)
        {
            OpenRouterModelProfile profile = FindModelProfile(selectedModelId);
            if (profile == null)
                return baseSystemPrompt ?? string.Empty;

            const string gptOssLatexInstruction = "When expressing mathematical formulas, equations, or expressions, use LaTeX syntax with dollar sign delimiters for inline math and double dollar sign delimiters for block equations.";
            const string qwenLatexInstruction = "When writing mathematical expressions, use LaTeX notation. Use single dollar signs for inline math and double dollar signs for standalone equations on their own line.";

            string prompt = (baseSystemPrompt ?? string.Empty).TrimEnd();

            // Qwen3 models use /no_think to disable extended chain-of-thought, keeping
            // council pipeline outputs clean and direct without thinking-token overhead.
            bool isQwen3CloudModel = profile.AllApiModelIds.Any(id =>
                id.Contains("qwen3", StringComparison.OrdinalIgnoreCase));

            if (isQwen3CloudModel && !prompt.Contains("/no_think", StringComparison.Ordinal))
                prompt = prompt + "\n/no_think";

            string instruction = string.Equals(profile.AliasId, Edios15ModelId, StringComparison.OrdinalIgnoreCase)
                ? gptOssLatexInstruction
                : string.Equals(profile.AliasId, WorkplaceCouncilDefaultModelId, StringComparison.OrdinalIgnoreCase)
                    ? qwenLatexInstruction
                    : string.Equals(profile.AliasId, Hepha25CoderModelId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(profile.AliasId, DeepSeekV4F1017ModelId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(profile.AliasId, AxiomManagedModelId, StringComparison.OrdinalIgnoreCase)
                        ? qwenLatexInstruction
                        : string.Empty;

            if (string.IsNullOrWhiteSpace(instruction))
                return prompt;

            if (prompt.Contains(instruction, StringComparison.Ordinal))
                return prompt;

            return string.IsNullOrWhiteSpace(prompt)
                ? instruction
                : prompt + "\n\n" + instruction;
        }

        public void SetApiKey(string apiKey)
        {
            _apiKey = (apiKey ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(_apiKey))
                ResetDetectedModel();
        }

        public bool HasValidKey => !string.IsNullOrWhiteSpace(_apiKey) && _apiKey.Length > 10;

        public void SetCustomEndpoint(string baseUrl, string apiKey, string modelId, int? contextWindowTokens = null, bool? supportsImageInput = null)
        {
            string nextBaseUrl = (baseUrl ?? string.Empty).Trim();
            string nextApiKey = (apiKey ?? string.Empty).Trim();
            string nextModelId = (modelId ?? string.Empty).Trim();
            bool identityChanged = !string.Equals(_customEndpointBaseUrl, nextBaseUrl, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_customEndpointApiKey, nextApiKey, StringComparison.Ordinal)
                || !string.Equals(_customEndpointModelId, nextModelId, StringComparison.OrdinalIgnoreCase);

            _customEndpointBaseUrl = nextBaseUrl;
            _customEndpointApiKey = nextApiKey;
            _customEndpointModelId = nextModelId;

            if (identityChanged)
            {
                _customEndpointMetadataLoaded = false;
                _customEndpointMetadataProbed = false;
                _customEndpointContextWindowAdvertised = false;
                _customEndpointSupportsReasoningEffort = false;
                _customEndpointThinkingSwitchable = false;
                _customEndpointContextWindowTokens = CustomEndpointContextWindowTokens;
                _customEndpointSupportsImageInput = CustomEndpointMetadataParser.LooksLikeVisionModel(nextModelId);
            }

            // Only a window the server actually reported is ever persisted, so anything restored
            // here is advertised evidence rather than a previous session's guess.
            if (contextWindowTokens is int persistedWindow && persistedWindow >= 2048)
            {
                _customEndpointContextWindowTokens = CustomEndpointMetadataParser.ClampContextWindow(persistedWindow);
                _customEndpointContextWindowAdvertised = true;
                _customEndpointMetadataLoaded = true;
            }

            if (supportsImageInput.HasValue)
            {
                _customEndpointSupportsImageInput = supportsImageInput.Value
                    || CustomEndpointMetadataParser.LooksLikeVisionModel(nextModelId);
                _customEndpointMetadataLoaded = true;
            }
            else if (!_customEndpointMetadataLoaded)
            {
                _customEndpointSupportsImageInput = CustomEndpointMetadataParser.LooksLikeVisionModel(nextModelId);
            }
        }

        public string CustomEndpointConfiguredModelId => _customEndpointModelId;

        /// <summary>True when <paramref name="modelId"/> is served by the Hybrid Local endpoint.</summary>
        public bool IsCustomEndpointModel(string modelId) => FindModelProfile(modelId)?.IsCustomEndpoint == true;

        /// <summary>True when <paramref name="modelId"/> is served by the Axiom managed subscription gateway.</summary>
        public bool IsManagedEndpointModel(string modelId) => FindModelProfile(modelId)?.IsManagedEndpoint == true;

        public void SetManagedEndpoint(string baseUrl, string bearerToken)
        {
            _managedEndpointBaseUrl = (baseUrl ?? string.Empty).Trim();
            _managedEndpointToken = (bearerToken ?? string.Empty).Trim();
        }

        public bool HasValidManagedEndpoint =>
            !string.IsNullOrWhiteSpace(_managedEndpointBaseUrl)
            && Uri.TryCreate(_managedEndpointBaseUrl, UriKind.Absolute, out Uri? parsedUrl)
            && (parsedUrl.Scheme == Uri.UriSchemeHttps || parsedUrl.Scheme == Uri.UriSchemeHttp)
            && !string.IsNullOrWhiteSpace(_managedEndpointToken);

        public bool HasValidCloudCredential => HasValidKey || HasValidManagedEndpoint;

        public bool HasCredentialForModel(string modelId)
        {
            OpenRouterModelProfile profile = FindModelProfile(modelId);
            if (profile?.IsManagedEndpoint == true)
                return HasValidManagedEndpoint;
            if (profile?.IsCustomEndpoint == true)
                return HasValidCustomEndpoint;
            return HasValidKey;
        }

        public int CustomEndpointResolvedContextWindowTokens =>
            Math.Max(2048, _customEndpointContextWindowTokens);

        /// <summary>
        /// True when <see cref="CustomEndpointResolvedContextWindowTokens"/> came from the server
        /// itself rather than from the conservative fallback. Callers that cache the window across
        /// sessions must persist it only when this is true, or an unverified guess hardens into
        /// stored truth and the endpoint is never re-probed.
        /// </summary>
        public bool CustomEndpointContextWindowIsAdvertised => _customEndpointContextWindowAdvertised;
        public bool CustomEndpointResolvedSupportsImageInput =>
            _customEndpointSupportsImageInput || CustomEndpointMetadataParser.LooksLikeVisionModel(_customEndpointModelId);

        public bool HasValidCustomEndpoint =>
            !string.IsNullOrWhiteSpace(_customEndpointBaseUrl)
            && Uri.TryCreate(_customEndpointBaseUrl, UriKind.Absolute, out Uri? parsedUrl)
            && (parsedUrl.Scheme == Uri.UriSchemeHttps || parsedUrl.Scheme == Uri.UriSchemeHttp)
            && !string.IsNullOrWhiteSpace(_customEndpointApiKey)
            && !string.IsNullOrWhiteSpace(_customEndpointModelId);

        public bool HasAnyValidCloudCredential => HasValidKey || HasValidCustomEndpoint || HasValidManagedEndpoint;

        public async Task<AxiomSubscriptionStatus?> ReadAxiomSubscriptionAsync()
            => (await ReadAxiomSubscriptionDetailedAsync()).Status;

        public async Task<AxiomSubscriptionReadResult> ReadAxiomSubscriptionDetailedAsync()
        {
            if (!HasValidManagedEndpoint
                && (!HasValidCustomEndpoint || !string.Equals(_customEndpointModelId, AxiomSubscriptionModel, StringComparison.OrdinalIgnoreCase)))
            {
                return new AxiomSubscriptionReadResult(null, false);
            }

            var (statusCode, isSuccess, body) = await SendSubscriptionRequestAsync(HttpMethod.Get, "/subscription");
            if (statusCode == HttpStatusCode.Unauthorized)
                return new AxiomSubscriptionReadResult(null, true);
            if (!isSuccess || body is null)
                return new AxiomSubscriptionReadResult(null, false);

            try
            {
                var status = JsonSerializer.Deserialize<AxiomSubscriptionStatus>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                return status is { Service: "axiom-managed-inference", MonthlyUsd: 9, Balance: not null }
                    ? new AxiomSubscriptionReadResult(status, false)
                    : new AxiomSubscriptionReadResult(null, false);
            }
            catch (JsonException)
            {
                return new AxiomSubscriptionReadResult(null, false);
            }
        }

        public async Task<bool> SynchronizeAxiomSubscriptionAsync()
            => await RequestSubscriptionAsync(HttpMethod.Post, "/subscription/sync") is not null;

        public async Task<Uri?> CreateAxiomSubscriptionLinkAsync(bool portal)
            => (await CreateAxiomSubscriptionLinkDetailedAsync(portal)).Url;

        public async Task<AxiomSubscriptionLinkResult> CreateAxiomSubscriptionLinkDetailedAsync(bool portal)
        {
            string operation = portal ? "/subscription/portal" : "/subscription/checkout";
            var (statusCode, isSuccess, body) = await SendSubscriptionRequestAsync(HttpMethod.Post, operation);
            if (!isSuccess || body is null)
            {
                var (errorCode, errorMessage) = TryParseGatewayError(body);
                return new AxiomSubscriptionLinkResult(null, statusCode, errorCode, errorMessage);
            }

            try
            {
                using var result = JsonDocument.Parse(body);
                if (result.RootElement.ValueKind == JsonValueKind.Object
                    && result.RootElement.TryGetProperty("url", out var url)
                    && url.ValueKind == JsonValueKind.String
                    && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var target)
                    && target.Scheme == Uri.UriSchemeHttps
                    && target.IsDefaultPort
                    && string.IsNullOrEmpty(target.UserInfo)
                    && target.Host == (portal ? "billing.stripe.com" : "checkout.stripe.com"))
                {
                    return new AxiomSubscriptionLinkResult(target, statusCode, null, null);
                }
            }
            catch (JsonException)
            {
                // Only open a verified Stripe destination.
            }
            return new AxiomSubscriptionLinkResult(null, statusCode, null, null);
        }

        /// <summary>
        /// Claims the account's one-time free trial. The device key is a one-way hash (see
        /// <see cref="AxiomTrialDevice"/>); the upstream inference key never leaves the gateway.
        /// </summary>
        public async Task<AxiomTrialStartResult> StartAxiomTrialAsync(string deviceKey)
        {
            var (statusCode, isSuccess, body) = await SendSubscriptionRequestAsync(
                HttpMethod.Post, "/subscription/trial", JsonSerializer.Serialize(new { deviceKey }));
            if (isSuccess)
                return new AxiomTrialStartResult(true, statusCode, null, null);
            var (errorCode, errorMessage) = TryParseGatewayError(body);
            return new AxiomTrialStartResult(false, statusCode, errorCode, errorMessage);
        }

        private async Task<string?> RequestSubscriptionAsync(HttpMethod method, string operation)
        {
            var (_, isSuccess, body) = await SendSubscriptionRequestAsync(method, operation);
            return isSuccess ? body : null;
        }

        private async Task<(HttpStatusCode? StatusCode, bool IsSuccess, string? Body)> SendSubscriptionRequestAsync(
            HttpMethod method, string operation, string? jsonBody = null)
        {
            string baseUrl;
            string bearerToken;
            if (HasValidManagedEndpoint)
            {
                baseUrl = _managedEndpointBaseUrl;
                bearerToken = _managedEndpointToken;
            }
            else if (HasValidCustomEndpoint && string.Equals(_customEndpointModelId, AxiomSubscriptionModel, StringComparison.OrdinalIgnoreCase))
            {
                baseUrl = _customEndpointBaseUrl;
                bearerToken = _customEndpointApiKey;
            }
            else
            {
                return (null, false, null);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var request = new HttpRequestMessage(method, baseUrl.TrimEnd('/') + operation);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            if (jsonBody is not null)
                request.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");
            try
            {
                using var response = await CustomEndpointHttp.SendAsync(request, timeout.Token);
                string? body = response.Content is null
                    ? null
                    : await response.Content.ReadAsStringAsync(timeout.Token);
                return (response.StatusCode, response.IsSuccessStatusCode, body);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                return (null, false, null);
            }
        }

        private static (string? Code, string? Message) TryParseGatewayError(string? body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return (null, null);
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return (null, null);
                if (doc.RootElement.TryGetProperty("error", out var error))
                {
                    if (error.ValueKind == JsonValueKind.String)
                        return (null, Truncate(error.GetString() ?? string.Empty, 200));
                    if (error.ValueKind == JsonValueKind.Object)
                    {
                        string? code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String
                            ? c.GetString() : null;
                        string? message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                            ? Truncate(m.GetString() ?? string.Empty, 200) : null;
                        return (code, message);
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed error payloads.
            }
            return (null, null);
        }

        public async Task<bool> TestCustomEndpointConnectionAsync(CancellationToken cancellationToken = default)
        {
            if (!HasValidCustomEndpoint)
                return false;

            try
            {
                // An explicit test asks the server everything again.
                _customEndpointLastProbedUtc = DateTime.MinValue;
                CustomEndpointMissingProbeUrls.Clear();
                await RefreshCustomEndpointMetadataAsync(cancellationToken, force: true);
                using var request = new HttpRequestMessage(HttpMethod.Post, CustomEndpointChatCompletionsUrl)
                {
                    Content = new StringContent(
                        new JsonObject
                        {
                            ["model"] = _customEndpointModelId,
                            ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "Reply with OK." } },
                            ["max_tokens"] = 8,
                            ["stream"] = false
                        }.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                        Encoding.UTF8,
                        "application/json")
                };
                ApplyCustomEndpointHeaders(request);

                using var response = await CustomEndpointHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                return response.StatusCode == HttpStatusCode.OK;
            }
            catch (HttpRequestException ex)
            {
                await BackendLogService.LogErrorAsync("CustomEndpointTestFailed", ex);
                return false;
            }
            catch (TaskCanceledException ex)
            {
                await BackendLogService.LogErrorAsync("CustomEndpointTestFailed", ex);
                return false;
            }
        }

        // A local inference server almost never states its serving-time context window on the
        // OpenAI-compatible surface -- that surface has no field for it. The real figure lives on
        // the server own API, one level above /v1. These are probed in descending order of how
        // well each answer predicts what the server will actually accept, and the first endpoint
        // that yields a window wins: a running-model report beats a configured ceiling, which
        // beats a catalog entry, which beats the architecture trained capacity.
        private sealed record CustomEndpointProbe(
            HttpMethod Method,
            string Url,
            string Server,
            bool SendModelBody = false,
            bool ScalarContextResponse = false);

        // Any single probe must be cheap to lose. The shared client timeout is sized for
        // generation, so an endpoint that accepts the connection and then never answers would
        // otherwise stall startup for minutes.
        private static readonly TimeSpan CustomEndpointProbeTimeout = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan CustomEndpointMetadataFreshFor = TimeSpan.FromMinutes(10);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> CustomEndpointMissingProbeUrls =
            new(StringComparer.OrdinalIgnoreCase);
        private string _customEndpointLastProbedIdentity = string.Empty;
        private DateTime _customEndpointLastProbedUtc = DateTime.MinValue;

        private IReadOnlyList<CustomEndpointProbe> BuildCustomEndpointProbes()
        {
            string baseRoot = _customEndpointBaseUrl.TrimEnd('/');
            string serverRoot = baseRoot;
            foreach (string suffix in new[] { "/v1", "/api/v0", "/openai/v1", "/openai" })
            {
                if (serverRoot.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    serverRoot = serverRoot[..^suffix.Length].TrimEnd('/');
                    break;
                }
            }

            var probes = new List<CustomEndpointProbe>
            {
                // Ollama: the only endpoint that reports the window a model is loaded with.
                new(HttpMethod.Get, serverRoot + "/api/ps", "Ollama running models"),
                // LM Studio: reports loaded_context_length alongside the model ceiling.
                new(HttpMethod.Get, serverRoot + "/api/v0/models", "LM Studio catalog"),
                // llama.cpp / KoboldCpp: default_generation_settings.n_ctx is the served window.
                new(HttpMethod.Get, serverRoot + "/props", "llama.cpp props"),
                new(HttpMethod.Get, baseRoot + "/props", "llama.cpp props"),
                new(HttpMethod.Get, serverRoot + "/api/v1/config/max_context_length", "KoboldCpp config", ScalarContextResponse: true),
                // TabbyAPI / ExLlama: the loaded model max_seq_len.
                new(HttpMethod.Get, baseRoot + "/model", "TabbyAPI model"),
                new(HttpMethod.Get, serverRoot + "/v1/internal/model/info", "text-generation-webui"),
                // OpenAI-compatible catalogs. vLLM and friends put max_model_len here.
                new(HttpMethod.Get, baseRoot + "/models", "OpenAI-compatible catalog"),
                new(HttpMethod.Get, serverRoot + "/v1/models", "OpenAI-compatible catalog"),
                // Ollama model card. Its context_length is the TRAINED capacity, so this is last
                // -- it is a real answer only when nothing above reported anything.
                new(HttpMethod.Post, serverRoot + "/api/show", "Ollama model card", SendModelBody: true)
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return probes.Where(probe => seen.Add(probe.Method + " " + probe.Url)).ToList();
        }

        public async Task RefreshCustomEndpointMetadataAsync(CancellationToken cancellationToken = default, bool force = false)
        {
            if (!HasValidCustomEndpoint)
                return;
            // Gate on having ASKED, not on having succeeded. A server that reports nothing usable
            // would otherwise be re-probed across every endpoint on every single request.
            if (_customEndpointMetadataProbed && !force)
                return;
            // A forced refresh (each Computer Use or Hybrid switch) re-reads a server only after a
            // few minutes: the owner's log had the same probes run 72 times in four days.
            string identity = _customEndpointBaseUrl.TrimEnd('/') + "|" + _customEndpointModelId;
            if (force && _customEndpointMetadataProbed
                && string.Equals(_customEndpointLastProbedIdentity, identity, StringComparison.OrdinalIgnoreCase)
                && DateTime.UtcNow - _customEndpointLastProbedUtc < CustomEndpointMetadataFreshFor)
                return;

            _customEndpointMetadataProbed = true;
            _customEndpointLastProbedIdentity = identity;
            _customEndpointLastProbedUtc = DateTime.UtcNow;
            var attempts = new List<string>();
            int consecutiveTransportFailures = 0;
            bool catalogRead = false;
            try
            {
                foreach (CustomEndpointProbe probe in BuildCustomEndpointProbes())
                {
                    // A path this server answered 404 or 405 belongs to another kind of server;
                    // asking again later in the session cannot change that.
                    if (CustomEndpointMissingProbeUrls.ContainsKey(probe.Method + " " + probe.Url))
                        continue;
                    CustomEndpointMetadata metadata;
                    try
                    {
                        using var probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        probeCancellation.CancelAfter(CustomEndpointProbeTimeout);
                        using var request = new HttpRequestMessage(probe.Method, probe.Url);
                        ApplyCustomEndpointHeaders(request);
                        if (probe.SendModelBody)
                        {
                            request.Content = new StringContent(
                                new JsonObject { ["model"] = _customEndpointModelId, ["name"] = _customEndpointModelId }
                                    .ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                                Encoding.UTF8,
                                "application/json");
                        }

                        using var response = await CustomEndpointHttp.SendAsync(
                            request, HttpCompletionOption.ResponseHeadersRead, probeCancellation.Token);
                        consecutiveTransportFailures = 0;
                        if (response.StatusCode != HttpStatusCode.OK)
                        {
                            attempts.Add($"{probe.Url} -> {(int)response.StatusCode}");
                            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                                CustomEndpointMissingProbeUrls[probe.Method + " " + probe.Url] = 0;
                            continue;
                        }

                        string body = await ReadBodyWithTimeoutAsync(response, probeCancellation.Token);
                        metadata = CustomEndpointMetadataParser.Parse(body, _customEndpointModelId);
                        catalogRead |= probe.Server == "OpenAI-compatible catalog";
                        if (metadata.SupportsReasoningEffort)
                            _customEndpointSupportsReasoningEffort = true;
                        if (metadata.ThinkingSwitchable)
                            _customEndpointThinkingSwitchable = true;
                        if (metadata.ContextWindowTokens == null
                            && probe.ScalarContextResponse
                            && CustomEndpointMetadataParser.TryParseScalarContextWindow(body, out int scalarWindow))
                        {
                            metadata = metadata with { ContextWindowTokens = scalarWindow };
                        }
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        // One unreachable path says nothing about the next; every server in the
                        // list answers 404 or refuses on paths belonging to a different server.
                        attempts.Add($"{probe.Url} -> {ex.GetType().Name}");
                        // An HTTP status — even 404 — proves the host is answering, and the next
                        // probe will be just as quick. Repeated transport-level failures mean it is
                        // not, and walking the rest of the list would cost one timeout per entry.
                        if (++consecutiveTransportFailures >= 3)
                        {
                            attempts.Add("Stopped probing: the endpoint host is not responding.");
                            break;
                        }

                        continue;
                    }

                    if (metadata.ContextWindowTokens == null && metadata.SupportsImageInput == null)
                    {
                        attempts.Add($"{probe.Url} -> no metadata");
                        continue;
                    }

                    ApplyCustomEndpointMetadata(metadata);
                    attempts.Add($"{probe.Url} -> context:{metadata.ContextWindowTokens?.ToString() ?? "none"};"
                        + $" vision:{metadata.SupportsImageInput?.ToString() ?? "unknown"} [{probe.Server}]");
                    if (metadata.ContextWindowTokens != null)
                        break;
                }
            }
            catch (Exception ex)
            {
                await BackendLogService.LogErrorAsync("CustomEndpointMetadataRefreshFailed", ex);
            }

            // An earlier probe may have answered the context window first; the model list is the
            // only place a server says which optional parameters it accepts, so read it once.
            if (!catalogRead && !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    using var catalogCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    catalogCancellation.CancelAfter(CustomEndpointProbeTimeout);
                    using var request = new HttpRequestMessage(HttpMethod.Get, _customEndpointBaseUrl.TrimEnd('/') + "/models");
                    ApplyCustomEndpointHeaders(request);
                    using var response = await CustomEndpointHttp.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, catalogCancellation.Token);
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        string body = await ReadBodyWithTimeoutAsync(response, catalogCancellation.Token);
                        if (CustomEndpointMetadataParser.Parse(body, _customEndpointModelId).SupportsReasoningEffort)
                            _customEndpointSupportsReasoningEffort = true;
                    }
                    attempts.Add($"models list -> {(int)response.StatusCode}");
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    attempts.Add($"models list -> {ex.GetType().Name}");
                }
            }

            // Always leave a record of what was asked and what came back. When a server is not
            // covered by the probe list, this log is the whole diagnosis and needs no access to
            // the server itself.
            await BackendLogService.LogEventAsync("CustomEndpointMetadata",
                $"Model:{_customEndpointModelId}; resolved window:{CustomEndpointResolvedContextWindowTokens}"
                + $" ({(CustomEndpointContextWindowIsAdvertised ? "advertised by server" : "NOT advertised - conservative fallback in use")});"
                + $" vision:{CustomEndpointResolvedSupportsImageInput};"
                + $" reasoning_effort:{(_customEndpointSupportsReasoningEffort ? "listed" : "not listed")};"
                + $" thinking switch:{(_customEndpointThinkingSwitchable ? "in chat template" : "not found")}"
                + Environment.NewLine
                + string.Join(Environment.NewLine, attempts)).ConfigureAwait(false);
        }

        private void ApplyCustomEndpointMetadata(CustomEndpointMetadata metadata)
        {
            if (metadata.ContextWindowTokens is int window && window >= 2048)
            {
                _customEndpointContextWindowTokens = CustomEndpointMetadataParser.ClampContextWindow(window);
                _customEndpointContextWindowAdvertised = true;
            }

            bool visionFromName = CustomEndpointMetadataParser.LooksLikeVisionModel(_customEndpointModelId)
                || CustomEndpointMetadataParser.LooksLikeVisionModel(metadata.MatchedModelId);
            _customEndpointSupportsImageInput = metadata.SupportsImageInput == true || visionFromName;
            _customEndpointMetadataLoaded = true;

            if (!string.IsNullOrWhiteSpace(metadata.MatchedModelId)
                && CustomEndpointMetadataParser.LooksLikeVisionModel(metadata.MatchedModelId)
                && _imageInputModelIds.Add(CustomEndpointModelId))
            {
                _imageInputModelIds.Add(metadata.MatchedModelId);
            }

            if (_customEndpointSupportsImageInput)
            {
                _imageInputModelIds.Add(CustomEndpointModelId);
                if (!string.IsNullOrWhiteSpace(_customEndpointModelId))
                    _imageInputModelIds.Add(_customEndpointModelId);
            }
        }

        public async Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default)
        {
            if (!HasValidKey)
            {
                LastTestFailureReason = OpenRouterConnectionTestFailureReason.InvalidKey;
                ResetDetectedModel();
                return false;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, AuthKeyUrl);
                ApplyHeaders(request);

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                string responseBody = await ReadBodyWithTimeoutAsync(response, cancellationToken);

                switch (response.StatusCode)
                {
                    case HttpStatusCode.OK:
                        LastTestFailureReason = OpenRouterConnectionTestFailureReason.None;
                        await TryDetectPreferredModelAsync(cancellationToken);
                        return true;
                    case HttpStatusCode.BadRequest:
                        LastTestFailureReason = OpenRouterConnectionTestFailureReason.RequestFormatError;
                        await BackendLogService.LogEventAsync("OpenRouterTest400", responseBody);
                        return false;
                    case HttpStatusCode.TooManyRequests:
                        LastTestFailureReason = OpenRouterConnectionTestFailureReason.RateLimited;
                        await BackendLogService.LogEventAsync("OpenRouterTest429", responseBody);
                        return false;
                    case HttpStatusCode.Unauthorized:
                    case HttpStatusCode.Forbidden:
                        LastTestFailureReason = OpenRouterConnectionTestFailureReason.InvalidKey;
                        await BackendLogService.LogEventAsync("OpenRouterTestAuthFail", responseBody);
                        return false;
                    default:
                        LastTestFailureReason = OpenRouterConnectionTestFailureReason.Failed;
                        await BackendLogService.LogEventAsync("OpenRouterTestFailed", $"Status: {(int)response.StatusCode} ({response.StatusCode})\n{responseBody}");
                        return false;
                }
            }
            catch (HttpRequestException ex)
            {
                LastTestFailureReason = OpenRouterConnectionTestFailureReason.NetworkError;
                await BackendLogService.LogErrorAsync("OpenRouterTestFailed", ex);
                return false;
            }
            catch (TaskCanceledException ex)
            {
                LastTestFailureReason = OpenRouterConnectionTestFailureReason.NetworkError;
                await BackendLogService.LogErrorAsync("OpenRouterTestFailed", ex);
                return false;
            }
            catch (Exception ex)
            {
                LastTestFailureReason = OpenRouterConnectionTestFailureReason.Failed;
                await BackendLogService.LogErrorAsync("OpenRouterTestFailed", ex);
                return false;
            }
        }

        public async Task<OpenRouterKeyInfo> FetchKeyInfoAsync(CancellationToken cancellationToken = default)
        {
            if (!HasValidKey)
                return new OpenRouterKeyInfo(0, 0, false);

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, KeyInfoUrl);
                ApplyHeaders(request);

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                string responseBody = await ReadBodyWithTimeoutAsync(response, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    await BackendLogService.LogEventAsync("OpenRouterKeyInfoFailed", $"Status: {(int)response.StatusCode} ({response.StatusCode})\n{Truncate(responseBody, 800)}");
                    return new OpenRouterKeyInfo(0, 0, false);
                }

                if (string.IsNullOrWhiteSpace(responseBody))
                    return new OpenRouterKeyInfo(0, 0, false);

                return OpenRouterKeyUsage.Parse(responseBody);
            }
            catch
            {
                return new OpenRouterKeyInfo(0, 0, false);
            }
        }

        public async Task<string> SendMessageAsync(
            string userMessage,
            List<OpenRouterMessage> conversationHistory,
            string systemPrompt = null,
            bool thinkingEnabled = false,
            string modelId = DefaultModelId,
            CancellationToken cancellationToken = default)
        {
            OpenRouterChatResponse response = await SendConversationAsync(
                BuildConversation(conversationHistory, userMessage),
                systemPrompt,
                thinkingEnabled,
                modelId,
                null,
                cancellationToken);

            return response.Text;
        }

        public async Task SendMessageStreamAsync(
            string userMessage,
            List<OpenRouterMessage> conversationHistory,
            string systemPrompt = null,
            bool thinkingEnabled = false,
            string modelId = DefaultModelId,
            Action<string>? onToken = null,
            CancellationToken cancellationToken = default)
        {
            await SendConversationStreamAsync(
                BuildConversation(conversationHistory, userMessage),
                systemPrompt,
                thinkingEnabled,
                modelId,
                null,
                onToken,
                cancellationToken);
        }

        public async Task<OpenRouterChatResponse> SendConversationAsync(
            List<OpenRouterMessage> messages,
            string systemPrompt = null,
            bool thinkingEnabled = false,
            string modelId = DefaultModelId,
            IReadOnlyList<OpenRouterToolDefinition>? tools = null,
            CancellationToken cancellationToken = default,
            bool allowModelFallback = true)
        {
            GenerationTelemetry.BeginReply(GenerationModeLabelFor(modelId));
            OpenRouterChatResponse? response = null;
            try
            {
                response = await SendMessageInternalAsync(
                    messages,
                    systemPrompt,
                    thinkingEnabled,
                    modelId,
                    tools,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    cancellationToken,
                    allowModelFallback: allowModelFallback);
                GenerationTelemetry.ReportCharacters((response.Text?.Length ?? 0) + (response.Reasoning?.Length ?? 0));
                return response;
            }
            finally
            {
                GenerationTelemetry.EndReply(response?.Usage is { IsEstimated: false } reported ? reported.CompletionTokens : 0,
                    response?.Usage is { IsEstimated: false } usage ? usage.PromptTokens : 0,
                    response?.Usage?.CachedPromptTokens ?? 0);
            }
        }

        /// <summary>How the speed readout names a request: a custom endpoint is Hybrid Local.</summary>
        private string GenerationModeLabelFor(string modelId)
            => IsCustomEndpointModel(modelId) ? "Hybrid Local" : "Cloud";

        public async Task<OpenRouterChatResponse> SendConversationStreamAsync(
            List<OpenRouterMessage> messages,
            string systemPrompt = null,
            bool thinkingEnabled = false,
            string modelId = DefaultModelId,
            IReadOnlyList<OpenRouterToolDefinition>? tools = null,
            Action<string>? onToken = null,
            CancellationToken cancellationToken = default,
            int? maxTokensOverride = null,
            IReadOnlyList<string>? stopSequences = null,
            bool allowModelFallback = true,
            bool requireCompleteResponse = false,
            Action<string, int>? onToolCallProgress = null,
            bool disableToolCalls = false)
        {
            if (ConversationEvidence.Current != null)
            {
                foreach (var message in messages)
                    if (message.Role == "tool") ConversationEvidence.Current.RecordTransportToolResult(message);
                if (tools?.Any(t => t.Name == "recall_context") == true)
                    systemPrompt = (systemPrompt ?? "") + "\n" + ConversationEvidence.Instructions;
            }
            GenerationTelemetry.BeginReply(GenerationModeLabelFor(modelId));
            OpenRouterChatResponse? response = null;
            try
            {
                response = await SendMessageStreamInternalAsync(
                    messages,
                    systemPrompt,
                    thinkingEnabled,
                    modelId,
                    tools,
                    onToken,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    cancellationToken,
                    null,
                    maxTokensOverride,
                    stopSequences,
                    allowModelFallback: allowModelFallback,
                    requireCompleteResponse: requireCompleteResponse,
                    onToolCallProgress: onToolCallProgress,
                    disableToolCalls: disableToolCalls);
                return response;
            }
            finally
            {
                GenerationTelemetry.EndReply(response?.Usage is { IsEstimated: false } reported ? reported.CompletionTokens : 0,
                    response?.Usage is { IsEstimated: false } usage ? usage.PromptTokens : 0,
                    response?.Usage?.CachedPromptTokens ?? 0);
            }
        }

        /// <summary>Loads the OpenRouter model catalog (capabilities, image support) if it is not loaded yet.</summary>
        public async Task EnsureModelCatalogAsync(CancellationToken cancellationToken = default)
        {
            if (_availableModels.Count == 0 && HasValidKey)
                await TryDetectPreferredModelAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> ValidateModelAvailabilityAsync(string modelId, CancellationToken cancellationToken = default)
        {
            if (!HasValidKey)
            {
                LastTestFailureReason = OpenRouterConnectionTestFailureReason.InvalidKey;
                return false;
            }

            try
            {
                if (_availableModels.Count == 0)
                    await TryDetectPreferredModelAsync(cancellationToken);

                OpenRouterModelProfile requestedModelProfile = ResolveRequestedModelProfile(modelId);
                foreach (OpenRouterModelProfile candidateProfile in GetValidationProfiles(requestedModelProfile))
                {
                    string effectiveModelId = ResolveRequestedModelId(candidateProfile);
                    (HttpStatusCode statusCode, string responseBody) = await ProbeModelAvailabilityAsync(effectiveModelId, cancellationToken);

                    if (statusCode == HttpStatusCode.OK)
                    {
                        LastTestFailureReason = OpenRouterConnectionTestFailureReason.None;
                        SetDetectedModel(candidateProfile.AliasId, candidateProfile.AliasLabel);
                        return true;
                    }

                    if (ContainsIgnoredProvidersMessage(responseBody) || IsTransientProviderFailure(statusCode, responseBody))
                    {
                        LastTestFailureReason = OpenRouterConnectionTestFailureReason.ProviderUnavailable;
                        await BackendLogService.LogEventAsync("OpenRouterModelValidationFailed", $"Model:{candidateProfile.AliasLabel}\nStatus:{(int)statusCode} ({statusCode})\nBody:{Truncate(responseBody, 500)}");
                        continue;
                    }

                    LastTestFailureReason = statusCode switch
                    {
                        HttpStatusCode.BadRequest => OpenRouterConnectionTestFailureReason.RequestFormatError,
                        HttpStatusCode.TooManyRequests => OpenRouterConnectionTestFailureReason.RateLimited,
                        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => OpenRouterConnectionTestFailureReason.InvalidKey,
                        HttpStatusCode.NotFound => OpenRouterConnectionTestFailureReason.ProviderUnavailable,
                        _ => OpenRouterConnectionTestFailureReason.Failed
                    };

                    await BackendLogService.LogEventAsync("OpenRouterModelValidationFailed", $"Model:{candidateProfile.AliasLabel}\nStatus:{(int)statusCode} ({statusCode})\nBody:{Truncate(responseBody, 500)}");
                    return false;
                }

                LastTestFailureReason = OpenRouterConnectionTestFailureReason.ProviderUnavailable;
                return false;
            }
            catch (HttpRequestException ex)
            {
                LastTestFailureReason = OpenRouterConnectionTestFailureReason.NetworkError;
                await BackendLogService.LogErrorAsync("OpenRouterModelValidationFailed", ex);
                return false;
            }
            catch (TaskCanceledException ex)
            {
                LastTestFailureReason = OpenRouterConnectionTestFailureReason.NetworkError;
                await BackendLogService.LogErrorAsync("OpenRouterModelValidationFailed", ex);
                return false;
            }
            catch (Exception ex)
            {
                LastTestFailureReason = OpenRouterConnectionTestFailureReason.Failed;
                await BackendLogService.LogErrorAsync("OpenRouterModelValidationFailed", ex);
                return false;
            }
        }

        private async Task<OpenRouterChatResponse> SendMessageInternalAsync(
            List<OpenRouterMessage> messages,
            string systemPrompt,
            bool thinkingEnabled,
            string modelId,
            IReadOnlyList<OpenRouterToolDefinition>? tools,
            HashSet<string> attemptedModelIds,
            CancellationToken cancellationToken,
            string? originalModelLabel = null,
            bool allowModelFallback = true)
        {
            OpenRouterModelProfile requestedModelProfile = ResolveRequestedModelProfile(modelId);
            if (!HasCredentialForModel(requestedModelProfile.AliasId))
            {
                throw new InvalidOperationException(requestedModelProfile.IsManagedEndpoint
                    ? "Sign in to your Axiom account and enable your subscription in Settings > Cloud AI."
                    : requestedModelProfile.IsCustomEndpoint
                        ? "Configure a valid Custom Endpoint in Settings > Cloud AI."
                        : "A valid OpenRouter API key is required for this cloud model.");
            }

            if (requestedModelProfile.IsCustomEndpoint)
                await RefreshCustomEndpointMetadataAsync(cancellationToken);
            else if (!requestedModelProfile.IsManagedEndpoint && _availableModels.Count == 0)
                await TryDetectPreferredModelAsync(cancellationToken);

            // Non-negotiable behavioral foundation for every cloud model, applied at the request
            // choke point so no caller-supplied prompt can omit it.
            systemPrompt = FoundationSystemPrompt.Apply(systemPrompt);
            int maxCompletionTokens = EffortPolicy.ScaleCompletionTokens(
                requestedModelProfile.DefaultMaxCompletionTokens,
                thinkingEnabled,
                requestedModelProfile.ApproximateContextWindowTokens,
                EffortPolicy.Current);
            systemPrompt = Truncate(systemPrompt, SystemPromptCharacterLimit);
            int promptTokenBudget = GetPromptTokenBudget(requestedModelProfile, maxCompletionTokens, tools);
            systemPrompt = FitSystemPromptToContextBudget(requestedModelProfile, systemPrompt, promptTokenBudget);
            messages = TrimConversationHistory(
                messages,
                GetConversationHistoryMessageLimit(requestedModelProfile),
                GetConversationHistoryCharacterBudget(requestedModelProfile),
                promptTokenBudget,
                systemPrompt);
            int estimatedPromptTokens = EstimateRequestPromptTokens(messages, systemPrompt, tools);
            string requestSignalText = string.Join("\n", messages.Select(m => m?.Text).Where(t => !string.IsNullOrWhiteSpace(t)));

            string displayModelLabel = originalModelLabel ?? requestedModelProfile.AliasLabel;
            attemptedModelIds.Add(requestedModelProfile.AliasId);
            string effectiveModelId = ResolveRequestedModelId(requestedModelProfile);
            bool isCodingRequest = DetectCodingRequest(requestSignalText) || DetectCodingRequest(systemPrompt);
            bool isPythonRequest = DetectPythonRequest(requestSignalText) || DetectPythonRequest(systemPrompt);
            double temperature = ResolveTemperature(requestedModelProfile, isCodingRequest, isPythonRequest);
            double topP = ResolveTopP(requestedModelProfile, isCodingRequest);

            bool usesCustomTransport = requestedModelProfile.IsCustomEndpoint || requestedModelProfile.IsManagedEndpoint;
            HttpStatusCode finalStatusCode = HttpStatusCode.OK;
            string responseBody = string.Empty;
            HttpClient httpClient = usesCustomTransport ? CustomEndpointHttp : Http;
            for (int retryAttempt = 0; ; retryAttempt++)
            {
                using var request = BuildChatRequest(
                    messages,
                    systemPrompt,
                    effectiveModelId,
                    thinkingEnabled,
                    temperature,
                    topP,
                    maxCompletionTokens,
                    tools,
                    isCustomEndpoint: requestedModelProfile.IsCustomEndpoint,
                    isManagedEndpoint: requestedModelProfile.IsManagedEndpoint,
                    isCodingRequest: isCodingRequest);

                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                finalStatusCode = response.StatusCode;
                responseBody = await ReadBodyWithTimeoutAsync(response, cancellationToken);

                if (finalStatusCode == HttpStatusCode.OK)
                    break;

                if (IsServerTransientStatus(finalStatusCode) && retryAttempt < TransientOpenRouterRetryLimit)
                {
                    TimeSpan retryDelay = GetRetryDelay(response, responseBody, retryAttempt);
                    await BackendLogService.LogEventAsync("OpenRouterTransientRetry", $"Model:{requestedModelProfile.AliasLabel}\nStatus:{(int)finalStatusCode} ({finalStatusCode})\nRetryInSeconds:{retryDelay.TotalSeconds:F1}\nAttempt:{retryAttempt + 1}");
                    await Task.Delay(retryDelay, cancellationToken);
                    continue;
                }

                break;
            }

            if (finalStatusCode != HttpStatusCode.OK)
            {
                if (finalStatusCode == HttpStatusCode.TooManyRequests)
                    LastTestFailureReason = OpenRouterConnectionTestFailureReason.RateLimited;

                if (usesCustomTransport
                    && TryGetCustomEndpointDirectFailure(finalStatusCode, responseBody, requestedModelProfile.IsManagedEndpoint, out string gatewayFailureMessage))
                {
                    throw new OpenRouterCustomEndpointFatalException(gatewayFailureMessage);
                }

                // Key-quota exhaustion (out of credits / past the daily free cap) affects every
                // model on this key, so model fallback cannot help — surface it immediately as a
                // typed, user-facing condition.
                if (IsKeyUsageExhausted(finalStatusCode, responseBody))
                    throw new OpenRouterKeyExhaustedException(
                        finalStatusCode == HttpStatusCode.TooManyRequests, usesCustomTransport);

                if (ContainsIgnoredProvidersMessage(responseBody) || IsTransientProviderFailure(finalStatusCode, responseBody))
                {
                    LastTestFailureReason = OpenRouterConnectionTestFailureReason.ProviderUnavailable;
                    if (allowModelFallback && ShouldRetryWithFallback(finalStatusCode, effectiveModelId))
                    {
                        string fallbackModelId = GetFallbackModelId(requestedModelProfile.AliasId, attemptedModelIds);
                        if (!string.IsNullOrWhiteSpace(fallbackModelId))
                        {
                            await BackendLogService.LogEventAsync("OpenRouterFallback", $"Primary:{requestedModelProfile.AliasLabel}\nFallback:{ResolveModelLabel(fallbackModelId)}\nStatus:{(int)finalStatusCode} ({finalStatusCode})\nBody:{Truncate(responseBody, 400)}");
                            return await SendMessageInternalAsync(messages, systemPrompt, thinkingEnabled, fallbackModelId, tools, attemptedModelIds, cancellationToken, displayModelLabel);
                        }
                    }

                    // Fallback chain exhausted (or disabled). Treat a 429 as a typed, retryable throttle.
                    if (finalStatusCode == HttpStatusCode.TooManyRequests)
                        throw new OpenRouterRateLimitedException(displayModelLabel, ParseRetryAfterSeconds(null, responseBody));

                    NoteImageRequestFailed(requestedModelProfile, messages, responseBody);
                    throw new InvalidOperationException(ContainsIgnoredProvidersMessage(responseBody)
                        ? $"OpenRouter cannot route {displayModelLabel} because your account is ignoring all available providers for this model. Open OpenRouter Settings > Privacy and remove provider ignores for this model, then try again."
                        : ProviderUnavailableMessage(displayModelLabel, responseBody, messages.Any(m => m.ImageDataUrls?.Count > 0)));
                }

                if (allowModelFallback && ShouldRetryWithFallback(finalStatusCode, effectiveModelId))
                {
                    string fallbackModelId = GetFallbackModelId(requestedModelProfile.AliasId, attemptedModelIds);
                    if (!string.IsNullOrWhiteSpace(fallbackModelId))
                    {
                        await BackendLogService.LogEventAsync("OpenRouterFallback", $"Primary:{requestedModelProfile.AliasLabel}\nFallback:{ResolveModelLabel(fallbackModelId)}\nStatus:{(int)finalStatusCode} ({finalStatusCode})\nBody:{Truncate(responseBody, 400)}");
                        return await SendMessageInternalAsync(messages, systemPrompt, thinkingEnabled, fallbackModelId, tools, attemptedModelIds, cancellationToken, displayModelLabel);
                    }
                }

                string truncatedBody = Truncate(responseBody, 280);
                if (finalStatusCode == HttpStatusCode.TooManyRequests)
                    throw new OpenRouterRateLimitedException(displayModelLabel, ParseRetryAfterSeconds(null, responseBody));

                throw new InvalidOperationException($"OpenRouter request for {displayModelLabel} failed with status {(int)finalStatusCode} ({finalStatusCode}): {truncatedBody}");
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(responseBody);
                JsonElement root = document.RootElement;
                OpenRouterTokenUsage? usage = OpenRouterTokenUsageParser.TryParse(root);
                RecordTokenUsage(usage, estimatedPromptTokens);
                if (root.TryGetProperty("choices", out JsonElement choices)
                    && choices.ValueKind == JsonValueKind.Array
                    && choices.GetArrayLength() > 0)
                {
                    JsonElement firstChoice = choices[0];
                    if (firstChoice.TryGetProperty("message", out JsonElement message))
                    {
                        SetDetectedModel(requestedModelProfile.AliasId, requestedModelProfile.AliasLabel);
                        NoteImageRequestWorked(requestedModelProfile, messages);
                        return new OpenRouterChatResponse(
                            ExtractMessageContent(message),
                            ExtractReasoningContent(firstChoice, message),
                            ExtractToolCalls(message),
                            usage);
                    }
                }

                await BackendLogService.LogEventAsync("OpenRouterEmptyResponse", responseBody.Length <= 500 ? responseBody : responseBody[..500]);
                return new OpenRouterChatResponse(string.Empty, string.Empty, Array.Empty<OpenRouterToolCall>(), usage);
            }
            catch (Exception ex)
            {
                await BackendLogService.LogErrorAsync("OpenRouterEmptyResponse", ex);
                return new OpenRouterChatResponse(string.Empty, string.Empty, Array.Empty<OpenRouterToolCall>());
            }
        }

        private bool TryParseNonStreamedChatResponse(
            string responseBody,
            int estimatedPromptTokens,
            OpenRouterModelProfile requestedModelProfile,
            out OpenRouterChatResponse parsed)
        {
            parsed = new OpenRouterChatResponse(string.Empty, string.Empty, Array.Empty<OpenRouterToolCall>());
            if (string.IsNullOrWhiteSpace(responseBody))
                return false;

            try
            {
                using JsonDocument document = JsonDocument.Parse(responseBody);
                JsonElement root = document.RootElement;
                OpenRouterTokenUsage? usage = OpenRouterTokenUsageParser.TryParse(root);
                RecordTokenUsage(usage, estimatedPromptTokens);
                if (root.TryGetProperty("choices", out JsonElement choices)
                    && choices.ValueKind == JsonValueKind.Array
                    && choices.GetArrayLength() > 0)
                {
                    JsonElement firstChoice = choices[0];
                    if (firstChoice.TryGetProperty("message", out JsonElement message))
                    {
                        SetDetectedModel(requestedModelProfile.AliasId, requestedModelProfile.AliasLabel);
                        parsed = new OpenRouterChatResponse(
                            ExtractMessageContent(message),
                            ExtractReasoningContent(firstChoice, message),
                            ExtractToolCalls(message),
                            usage);
                        return !string.IsNullOrWhiteSpace(parsed.Text)
                            || parsed.ToolCalls.Count > 0
                            || !string.IsNullOrWhiteSpace(parsed.Reasoning);
                    }
                }
            }
            catch (JsonException)
            {
                return false;
            }

            return false;
        }

        private async Task<OpenRouterChatResponse> SendMessageStreamInternalAsync(
            List<OpenRouterMessage> messages,
            string systemPrompt,
            bool thinkingEnabled,
            string modelId,
            IReadOnlyList<OpenRouterToolDefinition>? tools,
            Action<string>? onToken,
            HashSet<string> attemptedModelIds,
            CancellationToken cancellationToken,
            string? originalModelLabel = null,
            int? maxTokensOverride = null,
            IReadOnlyList<string>? stopSequences = null,
            bool allowModelFallback = true,
            int sameModelStreamRetries = 0,
            bool requireCompleteResponse = false,
            Action<string, int>? onToolCallProgress = null,
            bool disableToolCalls = false)
        {
            OpenRouterModelProfile requestedModelProfile = ResolveRequestedModelProfile(modelId);
            if (!HasCredentialForModel(requestedModelProfile.AliasId))
            {
                throw new InvalidOperationException(requestedModelProfile.IsManagedEndpoint
                    ? "Sign in to your Axiom account and enable your subscription in Settings > Cloud AI."
                    : requestedModelProfile.IsCustomEndpoint
                        ? "Configure a valid Custom Endpoint in Settings > Cloud AI."
                        : "A valid OpenRouter API key is required for this cloud model.");
            }

            if (requestedModelProfile.IsCustomEndpoint)
                await RefreshCustomEndpointMetadataAsync(cancellationToken);
            else if (!requestedModelProfile.IsManagedEndpoint && _availableModels.Count == 0)
                await TryDetectPreferredModelAsync(cancellationToken);

            // Non-negotiable behavioral foundation for every cloud model, applied at the request
            // choke point so no caller-supplied prompt can omit it.
            systemPrompt = FoundationSystemPrompt.Apply(systemPrompt);
            int maxCompletionTokens = EffortPolicy.ScaleCompletionTokens(
                maxTokensOverride is int tokenLimit && tokenLimit > 0
                    ? tokenLimit
                    : requestedModelProfile.DefaultMaxCompletionTokens,
                thinkingEnabled,
                requestedModelProfile.ApproximateContextWindowTokens,
                EffortPolicy.Current);
            systemPrompt = Truncate(systemPrompt, SystemPromptCharacterLimit);
            int promptTokenBudget = GetPromptTokenBudget(requestedModelProfile, maxCompletionTokens, tools);
            systemPrompt = FitSystemPromptToContextBudget(requestedModelProfile, systemPrompt, promptTokenBudget);
            messages = TrimConversationHistory(
                messages,
                GetConversationHistoryMessageLimit(requestedModelProfile),
                GetConversationHistoryCharacterBudget(requestedModelProfile),
                promptTokenBudget,
                systemPrompt);
            int estimatedPromptTokens = EstimateRequestPromptTokens(messages, systemPrompt, tools);
            string requestSignalText = string.Join("\n", messages.Select(m => m?.Text).Where(t => !string.IsNullOrWhiteSpace(t)));

            string displayModelLabel = originalModelLabel ?? requestedModelProfile.AliasLabel;
            attemptedModelIds.Add(requestedModelProfile.AliasId);
            string effectiveModelId = ResolveRequestedModelId(requestedModelProfile);
            bool isCodingRequest = DetectCodingRequest(requestSignalText) || DetectCodingRequest(systemPrompt);
            bool isPythonRequest = DetectPythonRequest(requestSignalText) || DetectPythonRequest(systemPrompt);
            double temperature = ResolveTemperature(requestedModelProfile, isCodingRequest, isPythonRequest);
            double topP = ResolveTopP(requestedModelProfile, isCodingRequest);

            bool usesCustomTransport = requestedModelProfile.IsCustomEndpoint || requestedModelProfile.IsManagedEndpoint;
            HttpClient httpClient = usesCustomTransport ? CustomEndpointHttp : Http;
            HttpResponseMessage? response = null;
            for (int retryAttempt = 0; ; retryAttempt++)
            {
                response?.Dispose();
                using var request = BuildChatRequest(
                    messages,
                    systemPrompt,
                    effectiveModelId,
                    thinkingEnabled,
                    temperature,
                    topP,
                    maxCompletionTokens,
                    tools,
                    stream: true,
                    stopSequences,
                    isCustomEndpoint: requestedModelProfile.IsCustomEndpoint,
                    isManagedEndpoint: requestedModelProfile.IsManagedEndpoint,
                    disableToolCalls: disableToolCalls,
                    isCodingRequest: isCodingRequest);

                response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (response.StatusCode == HttpStatusCode.OK)
                    break;

                string retryBody = await ReadBodyWithTimeoutAsync(response, cancellationToken);

                // A server that does not accept tool_choice "required" gets the same request with "auto".
                if (ToolCallRequired.Value && response.StatusCode == HttpStatusCode.BadRequest
                    && retryBody.Contains("tool_choice", StringComparison.OrdinalIgnoreCase))
                {
                    ToolCallRequired.Value = false;
                    await BackendLogService.LogEventAsync("ToolChoiceRequiredRejected", $"Model:{requestedModelProfile.AliasLabel}; retrying with auto");
                    continue;
                }

                // Only do a short in-place retry for genuine server transients (502/503/504).
                // 429 rate-limits are NOT retried in place — we fall straight through to fallback,
                // which switches to a different working model instead of blocking on a throttled one.
                if (IsServerTransientStatus(response.StatusCode) && retryAttempt < TransientOpenRouterRetryLimit)
                {
                    TimeSpan retryDelay = GetRetryDelay(response, retryBody, retryAttempt);
                    await BackendLogService.LogEventAsync("OpenRouterTransientRetry", $"Model:{requestedModelProfile.AliasLabel}\nStatus:{(int)response.StatusCode} ({response.StatusCode})\nRetryInSeconds:{retryDelay.TotalSeconds:F1}\nAttempt:{retryAttempt + 1}");
                    await Task.Delay(retryDelay, cancellationToken);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    LastTestFailureReason = OpenRouterConnectionTestFailureReason.RateLimited;

                if (usesCustomTransport
                    && TryGetCustomEndpointDirectFailure(response.StatusCode, retryBody, requestedModelProfile.IsManagedEndpoint, out string gatewayFailureMessage))
                {
                    throw new OpenRouterCustomEndpointFatalException(gatewayFailureMessage);
                }

                // Key-quota exhaustion (out of credits / past the daily free cap) affects every
                // model on this key, so model fallback cannot help — surface it immediately as a
                // typed, user-facing condition.
                if (IsKeyUsageExhausted(response.StatusCode, retryBody))
                    throw new OpenRouterKeyExhaustedException(
                        response.StatusCode == HttpStatusCode.TooManyRequests, usesCustomTransport);

                if (ContainsIgnoredProvidersMessage(retryBody) || IsTransientProviderFailure(response.StatusCode, retryBody))
                {
                    LastTestFailureReason = OpenRouterConnectionTestFailureReason.ProviderUnavailable;
                    if (allowModelFallback && ShouldRetryWithFallback(response.StatusCode, effectiveModelId))
                    {
                        string fallbackModelId = GetFallbackModelId(requestedModelProfile.AliasId, attemptedModelIds);
                        if (!string.IsNullOrWhiteSpace(fallbackModelId))
                        {
                            await BackendLogService.LogEventAsync("OpenRouterFallback", $"Primary:{requestedModelProfile.AliasLabel}\nFallback:{ResolveModelLabel(fallbackModelId)}\nStatus:{(int)response.StatusCode} ({response.StatusCode})\nBody:{Truncate(retryBody, 400)}");
                            return await SendMessageStreamInternalAsync(messages, systemPrompt, thinkingEnabled, fallbackModelId, tools, onToken, attemptedModelIds, cancellationToken, displayModelLabel, maxTokensOverride, stopSequences, onToolCallProgress: onToolCallProgress, disableToolCalls: disableToolCalls);
                        }
                    }

                    if (allowModelFallback
                        && !ContainsIgnoredProvidersMessage(retryBody)
                        && await TryBeginFallbackChainRestartAsync(requestedModelProfile, attemptedModelIds, $"Status:{(int)response.StatusCode}", cancellationToken))
                    {
                        return await SendMessageStreamInternalAsync(messages, systemPrompt, thinkingEnabled, requestedModelProfile.AliasId, tools, onToken, attemptedModelIds, cancellationToken, displayModelLabel, maxTokensOverride, stopSequences, onToolCallProgress: onToolCallProgress, disableToolCalls: disableToolCalls);
                    }

                    // Fallback chain exhausted (or disabled). A 429 here is a transient throttle (free-tier
                    // models all share the limit window), so surface it as a typed, retryable exception.
                    if (response.StatusCode == HttpStatusCode.TooManyRequests)
                        throw new OpenRouterRateLimitedException(displayModelLabel, ParseRetryAfterSeconds(response, retryBody));

                    NoteImageRequestFailed(requestedModelProfile, messages, retryBody);
                    throw new InvalidOperationException(ContainsIgnoredProvidersMessage(retryBody)
                        ? $"OpenRouter cannot route {displayModelLabel} because your account is ignoring all available providers for this model. Open OpenRouter Settings > Privacy and remove provider ignores for this model, then try again."
                        : ProviderUnavailableMessage(displayModelLabel, retryBody, messages.Any(m => m.ImageDataUrls?.Count > 0)));
                }

                string truncatedBody = Truncate(retryBody, 280);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new OpenRouterRateLimitedException(displayModelLabel, ParseRetryAfterSeconds(response, retryBody));

                throw new InvalidOperationException($"OpenRouter request for {displayModelLabel} failed with status {(int)response.StatusCode} ({response.StatusCode}): {truncatedBody}");
            }

            var textBuilder = new StringBuilder();
            var reasoningBuilder = new StringBuilder();
            var reasoningSources = new StreamReasoningAccumulator();
            var toolCallAccumulators = new Dictionary<int, StreamingToolCallAccumulator>();
            int consecutivePadDeltas = 0;
            bool padDegenerationDetected = false;
            bool streamStalled = false;
            string providerStreamError = string.Empty;
            bool nonRetryableCustomStreamError = false;
            string firstStreamLineSample = string.Empty;
            OpenRouterTokenUsage? usage = null;
            ServerTimings? serverTimings = null;
            bool cutOffByLimit = false;

            try
            {
                using (response)
                {
                await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var reader = new StreamReader(responseStream);
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                DateTime streamStartUtc = DateTime.UtcNow;
                bool firstLineReceived = false;
                bool anyDeltaReceived = false;
                TimeSpan firstLineIdle = usesCustomTransport
                    ? CustomEndpointStreamFirstLineIdleTimeout
                    : StreamFirstLineIdleTimeout;
                TimeSpan lineIdle = usesCustomTransport
                    ? CustomEndpointStreamLineIdleTimeout
                    : StreamLineIdleTimeout;
                // A self-hosted server composing a long tool call (a whole file) sends only
                // keep-alives until the call is complete, so with tools attached the first real
                // delta can legitimately take minutes.
                TimeSpan firstContentTimeout = FirstContentTimeout(usesCustomTransport, tools != null && tools.Count > 0);

                while (true)
                {
                    TimeSpan streamElapsed = DateTime.UtcNow - streamStartUtc;
                    if (streamElapsed > StreamTotalDurationLimit
                        || (!anyDeltaReceived && streamElapsed > firstContentTimeout))
                    {
                        streamStalled = true;
                        break;
                    }

                    string? line;
                    try
                    {
                        idleCts.CancelAfter(firstLineReceived ? lineIdle : firstLineIdle);
                        line = await reader.ReadLineAsync(idleCts.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // Idle deadline fired, not the caller's token — the provider stalled.
                        streamStalled = true;
                        break;
                    }

                    if (line == null)
                        break;

                    firstLineReceived = true;
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    // Kept for diagnostics: if the stream ends with nothing usable, the log needs to
                    // show the shape the server sent rather than just "empty".
                    if (firstStreamLineSample.Length == 0)
                        firstStreamLineSample = Truncate(line, 220);

                    // SSE comments (": keep-alive", ": OPENROUTER PROCESSING") and the non-data SSE
                    // fields carry no chunk. Gateways in front of Ollama emit keep-alives while the
                    // model is composing a tool call; the custom-endpoint branch below used to
                    // mistake one for a non-streamed JSON body and ReadToEnd() the rest of the
                    // stream away — dropping the tool call and every later token, so the turn
                    // ended on the model's "I'll build this..." preamble.
                    if (OllamaStreamChunkConverter.IsSseNonDataLine(line))
                        continue;

                    string payload;
                    if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        payload = line[5..].Trim();
                    }
                    else if (requestedModelProfile.IsCustomEndpoint
                        && OllamaStreamChunkConverter.TryConvertLine(line, out string nativeChunk))
                    {
                        // Not every OpenAI-compatible server streams Server-Sent Events. Ollama and
                        // the gateways in front of it answer with newline-delimited JSON in their
                        // own field names; normalising the line here keeps one parsing path below.
                        // Without this the loop skipped every line, waited out the whole response
                        // and ended the turn with an empty message.
                        payload = nativeChunk;
                    }
                    else if (requestedModelProfile.IsCustomEndpoint && line.TrimStart().StartsWith('{'))
                    {
                        // Not a chunk at all: some servers ignore stream:true and answer with a
                        // single JSON body, which may be pretty-printed across several lines.
                        // Only a line that opens a JSON object can start such a body.
                        string remainder = await reader.ReadToEndAsync(cancellationToken);
                        string jsonBody = string.IsNullOrWhiteSpace(remainder)
                            ? line
                            : line + Environment.NewLine + remainder;
                        if (TryParseNonStreamedChatResponse(jsonBody, estimatedPromptTokens, requestedModelProfile, out OpenRouterChatResponse parsedJsonResponse))
                        {
                            if (!string.IsNullOrEmpty(parsedJsonResponse.Text))
                                onToken?.Invoke(parsedJsonResponse.Text);
                            GenerationTelemetry.ReportCharacters((parsedJsonResponse.Text?.Length ?? 0) + (parsedJsonResponse.Reasoning?.Length ?? 0));
                            return parsedJsonResponse;
                        }

                        continue;
                    }
                    else
                    {
                        continue;
                    }

                    if (string.Equals(payload, "[DONE]", StringComparison.Ordinal))
                        break;

                    if (string.IsNullOrWhiteSpace(payload))
                        continue;

                    using JsonDocument chunkDocument = JsonDocument.Parse(payload);
                    JsonElement root = chunkDocument.RootElement;
                    usage = OpenRouterTokenUsageParser.TryParse(root) ?? usage;
                    serverTimings = OpenRouterTokenUsageParser.TryParseTimings(root) ?? serverTimings;

                    // Provider failures that happen AFTER the 200/OK headers arrive as an SSE error
                    // payload with no "choices". Skipping it silently ended the turn with an empty
                    // message; capture it so the fallback chain can react.
                    if (root.TryGetProperty("error", out JsonElement streamErrorElement))
                    {
                        providerStreamError = ExtractStreamErrorMessage(streamErrorElement);
                        if (usesCustomTransport
                            && TryGetStreamErrorCode(streamErrorElement) is string streamErrorCode
                            && (string.Equals(streamErrorCode, "usage_pending", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(streamErrorCode, "unsupported_capability", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(streamErrorCode, "sign_in_required", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(streamErrorCode, "axiom_session_limit_reached", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(streamErrorCode, "axiom_weekly_limit_reached", StringComparison.OrdinalIgnoreCase)))
                        {
                            nonRetryableCustomStreamError = true;
                        }
                        break;
                    }

                    if (!root.TryGetProperty("choices", out JsonElement choices)
                        || choices.ValueKind != JsonValueKind.Array
                        || choices.GetArrayLength() == 0)
                    {
                        continue;
                    }

                    JsonElement firstChoice = choices[0];
                    cutOffByLimit |= firstChoice.TryGetProperty("finish_reason", out JsonElement stopElement)
                        && stopElement.ValueKind == JsonValueKind.String
                        && string.Equals(stopElement.GetString(), "length", StringComparison.OrdinalIgnoreCase);
                    if (firstChoice.TryGetProperty("finish_reason", out JsonElement finishReasonElement)
                        && finishReasonElement.ValueKind == JsonValueKind.String
                        && string.Equals(finishReasonElement.GetString(), "error", StringComparison.OrdinalIgnoreCase))
                    {
                        providerStreamError = "Provider reported a mid-stream generation error.";
                        break;
                    }

                    if (!firstChoice.TryGetProperty("delta", out JsonElement delta)
                        || delta.ValueKind != JsonValueKind.Object)
                    {
                        // Some self-hosted servers stream the whole message object per chunk rather
                        // than an incremental delta. The field layout is the same either way.
                        if (!firstChoice.TryGetProperty("message", out delta)
                            || delta.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }
                    }

                    string reasoningFromContent = string.Empty;
                    if (delta.TryGetProperty("content", out JsonElement contentElement))
                    {
                        string contentDelta = OpenRouterContentParts.ExtractText(contentElement, includeReasoningParts: false);
                        if (!string.IsNullOrEmpty(contentDelta))
                        {
                            // Suppress padding sentinels so "<pad>" spam never reaches the UI or the
                            // accumulated answer. A delta that is pure padding leaves an empty string.
                            string sanitizedDelta = StripPadSentinelTokens(contentDelta);
                            if (sanitizedDelta.Length > 0)
                            {
                                textBuilder.Append(sanitizedDelta);
                                onToken?.Invoke(sanitizedDelta);
                                consecutivePadDeltas = 0;
                            }
                            else
                            {
                                // Entire delta was padding. If a provider streams nothing but pad
                                // tokens while no real answer has formed, abandon it mid-stream so the
                                // model-fallback chain can try a different model instead of returning
                                // the empty "<pad>…" degeneration.
                                if (++consecutivePadDeltas >= PadDegenerationConsecutiveDeltaLimit
                                    && textBuilder.Length < 40
                                    && toolCallAccumulators.Count == 0)
                                {
                                    padDegenerationDetected = true;
                                    break;
                                }
                            }
                        }

                        reasoningFromContent = OpenRouterContentParts.ExtractReasoningFromContent(contentElement);
                    }

                    // OpenRouter delivers the same chain-of-thought in both "reasoning" (plain string)
                    // and "reasoning_details" (structured array) on each chunk. Appending both
                    // double-counts every token and produces interleaved garbage ("WeWe need toneed to").
                    // The non-streaming path dedupes whole strings via .Distinct(); replicate that here at
                    // the per-chunk level by preferring one source and only taking the other when it differs.
                    // "reasoning" is OpenRouter's name for it. Self-hosted stacks use
                    // "reasoning_content" (vLLM, DeepSeek-style) or "thinking" (Ollama); a model
                    // that spends its whole budget thinking otherwise looks like an empty answer.
                    string reasoningDelta = delta.TryGetProperty("reasoning", out JsonElement reasoningElement)
                        ? OpenRouterContentParts.ExtractText(reasoningElement, includeReasoningParts: true)
                        : delta.TryGetProperty("reasoning_content", out JsonElement reasoningContentElement)
                            ? OpenRouterContentParts.ExtractText(reasoningContentElement, includeReasoningParts: true)
                            : delta.TryGetProperty("thinking", out JsonElement thinkingElement)
                                ? OpenRouterContentParts.ExtractText(thinkingElement, includeReasoningParts: true)
                                : string.Empty;
                    string reasoningDetailsDelta = delta.TryGetProperty("reasoning_details", out JsonElement reasoningDetailsElement)
                        ? OpenRouterContentParts.ExtractText(reasoningDetailsElement, includeReasoningParts: true)
                        : string.Empty;

                    // One source per stream (StreamReasoningAccumulator): providers that send
                    // "reasoning" and "reasoning_details" in alternating chunks doubled every word.
                    string newReasoning = reasoningSources.Add(reasoningDelta, reasoningDetailsDelta, reasoningFromContent);
                    reasoningBuilder.Append(newReasoning);
                    ReasoningStream.Report(newReasoning);

                    AppendStreamingToolCalls(delta, toolCallAccumulators);
                    if (onToolCallProgress != null && toolCallAccumulators.Count > 0)
                    {
                        // Lets an agent show "Writing index.html - 3.2 KB" while a long tool call
                        // (a whole file) streams, instead of an unexplained "Thinking".
                        StreamingToolCallAccumulator current = toolCallAccumulators[toolCallAccumulators.Keys.Max()];
                        onToolCallProgress(current.Name.ToString(), current.Arguments.Length);
                    }


                    if (!anyDeltaReceived
                        && (textBuilder.Length > 0 || reasoningBuilder.Length > 0 || toolCallAccumulators.Count > 0))
                    {
                        anyDeltaReceived = true;
                    }

                    // Everything the model generates counts toward speed: the answer, its
                    // reasoning, and tool-call arguments (a whole file, for an agent's write).
                    int toolArgumentChars = 0;
                    foreach (StreamingToolCallAccumulator accumulator in toolCallAccumulators.Values)
                        toolArgumentChars += accumulator.Arguments.Length;
                    GenerationTelemetry.ReportCharacters(textBuilder.Length + reasoningBuilder.Length + toolArgumentChars);
                    StreamActivity.Ping();
                }
                }

                // Recoverable stream degenerations: pure padding, a stalled/timed-out stream, a
                // mid-stream provider error, or a stream that completed with nothing at all. While
                // no usable answer has been shown to the user, switch to the next model in the
                // fallback chain instead of surfacing an empty message or a frozen turn.
                // Action/verification callers cannot use partial JSON or silently retry with a
                // stale screenshot. Surface interruptions before the generic chat recovery path.
                if (requireCompleteResponse && (streamStalled || providerStreamError.Length > 0 || padDegenerationDetected))
                    throw new HttpRequestException(providerStreamError.Length > 0
                        ? $"Model provider interrupted the response: {Truncate(providerStreamError, 300)}"
                        : "Model provider returned a stalled or invalid stream.");
                bool noUsableContent = textBuilder.Length < 40 && toolCallAccumulators.Count == 0;
                bool emptyCompletion = textBuilder.Length == 0
                    && toolCallAccumulators.Count == 0
                    && reasoningBuilder.Length == 0
                    && (stopSequences == null || stopSequences.Count == 0);
                if (requireCompleteResponse && emptyCompletion)
                    throw new HttpRequestException("Model provider returned an empty response.");
                if (noUsableContent && (padDegenerationDetected || streamStalled || providerStreamError.Length > 0 || emptyCompletion))
                {
                    if (nonRetryableCustomStreamError)
                        throw new OpenRouterCustomEndpointFatalException(providerStreamError);

                    string failureKind = padDegenerationDetected ? "PadDegeneration"
                        : streamStalled ? "StreamStalled"
                        : providerStreamError.Length > 0 ? "MidStreamError"
                        : "EmptyCompletion";

                    if (!allowModelFallback)
                    {
                        // Fallback disabled (council pipeline): a mid-task model swap breaks role
                        // continuity, so recover on the SAME model — one in-place retry — and
                        // otherwise fail loudly for the caller's own retry logic.
                        await BackendLogService.LogEventAsync(
                            "OpenRouterStreamDegeneration",
                            $"Model:{requestedModelProfile.AliasLabel}\nKind:{failureKind}\nError:{Truncate(providerStreamError, 300)}\nFallback:disabled\nSameModelRetry:{sameModelStreamRetries}\nFirstLine:{firstStreamLineSample}");
                        // Not for a self-hosted server: a stall there usually means the request is queued
                        // behind other work, and a second copy only lengthens that queue (the first
                        // keeps running after Axiom hangs up). The agent's own retry waits first.
                        if (sameModelStreamRetries < 1 && !requestedModelProfile.IsCustomEndpoint)
                        {
                            return await SendMessageStreamInternalAsync(messages, systemPrompt, thinkingEnabled, requestedModelProfile.AliasId, tools, onToken, attemptedModelIds, cancellationToken, displayModelLabel, maxTokensOverride, stopSequences, allowModelFallback: false, sameModelStreamRetries: sameModelStreamRetries + 1, onToolCallProgress: onToolCallProgress, disableToolCalls: disableToolCalls);
                        }

                        if (streamStalled)
                            throw new InvalidOperationException($"{displayModelLabel} stopped responding mid-stream. Try again shortly.");
                        if (providerStreamError.Length > 0)
                            throw new InvalidOperationException($"OpenRouter provider for {displayModelLabel} failed mid-stream: {Truncate(providerStreamError, 200)}");
                        // Pad/empty completions return what accumulated rather than failing the turn.
                    }
                    else
                    {
                        string fallbackModelId = GetFallbackModelId(requestedModelProfile.AliasId, attemptedModelIds);
                        await BackendLogService.LogEventAsync(
                            "OpenRouterStreamDegeneration",
                            $"Model:{requestedModelProfile.AliasLabel}\nKind:{failureKind}\nError:{Truncate(providerStreamError, 300)}\nFallback:{(string.IsNullOrWhiteSpace(fallbackModelId) ? "none" : ResolveModelLabel(fallbackModelId))}\nFirstLine:{firstStreamLineSample}");
                        if (!string.IsNullOrWhiteSpace(fallbackModelId))
                            return await SendMessageStreamInternalAsync(messages, systemPrompt, thinkingEnabled, fallbackModelId, tools, onToken, attemptedModelIds, cancellationToken, displayModelLabel, maxTokensOverride, stopSequences, onToolCallProgress: onToolCallProgress, disableToolCalls: disableToolCalls);

                        if ((streamStalled || providerStreamError.Length > 0)
                            && await TryBeginFallbackChainRestartAsync(requestedModelProfile, attemptedModelIds, failureKind, cancellationToken))
                        {
                            return await SendMessageStreamInternalAsync(messages, systemPrompt, thinkingEnabled, requestedModelProfile.AliasId, tools, onToken, attemptedModelIds, cancellationToken, displayModelLabel, maxTokensOverride, stopSequences, onToolCallProgress: onToolCallProgress, disableToolCalls: disableToolCalls);
                        }

                        if (streamStalled)
                            throw new InvalidOperationException($"{displayModelLabel} stopped responding mid-stream and no fallback model is available. Try again shortly or switch models.");
                        if (providerStreamError.Length > 0)
                            throw new InvalidOperationException($"OpenRouter provider for {displayModelLabel} failed mid-stream: {Truncate(providerStreamError, 200)}");
                        // Pad/empty completions keep the previous behavior of returning what
                        // accumulated rather than failing the whole turn.
                    }
                }
                else if ((streamStalled || providerStreamError.Length > 0) && !noUsableContent)
                {
                    // A partial answer survived the stall/error — deliver it instead of
                    // discarding the turn.
                    await BackendLogService.LogEventAsync(
                        "OpenRouterStreamPartial",
                        $"Model:{requestedModelProfile.AliasLabel}\nStalled:{streamStalled}\nError:{Truncate(providerStreamError, 300)}\nChars:{textBuilder.Length}");
                }

                // Self-hosted servers (Ollama profiles, older llama.cpp builds, proxies that drop
                // the final chunk) often stream no usage at all, which left the token meter frozen
                // on Hybrid Local. Fall back to an estimate, marked as one.
                usage ??= OpenRouterTokenUsageParser.Estimate(
                    ApplyPromptTokenCorrection(estimatedPromptTokens),
                    textBuilder.Length + reasoningBuilder.Length
                        + toolCallAccumulators.Values.Sum(call => call.Name.Length + call.Arguments.Length));
                if (usage != null && serverTimings != null)
                    usage = usage with { Timings = serverTimings };
                RecordTokenUsage(usage, estimatedPromptTokens);
                SetDetectedModel(requestedModelProfile.AliasId, requestedModelProfile.AliasLabel);
                NoteImageRequestWorked(requestedModelProfile, messages);
                return new OpenRouterChatResponse(
                    textBuilder.ToString(),
                    reasoningBuilder.ToString(),
                    BuildStreamingToolCalls(toolCallAccumulators),
                    usage,
                    cutOffByLimit);
            }
            // A Stop press is not a failure: 9 of 10 "OpenRouterStreamFailed" errors in the owner's
            // log were the user cancelling, which buried the one real network fault.
            // A resend runs inside this same try, so one failure passed through it twice and was
            // logged twice (every OpenRouterStreamFailed in the owner's log came in pairs).
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (!ex.Data.Contains(StreamFailureLoggedKey))
                {
                    ex.Data[StreamFailureLoggedKey] = true;
                    await BackendLogService.LogErrorAsync("OpenRouterStreamFailed", ex);
                }
                throw;
            }
        }

        private const string StreamFailureLoggedKey = "axiom.stream-failure-logged";

        private static readonly AsyncLocal<bool> ToolCallRequired = new();

        /// <summary>
        /// Requests sent inside the returned scope (on this async flow) ask for a tool call
        /// ("tool_choice": "required"), so a model that only planned must act next.
        /// </summary>
        internal static IDisposable RequireToolCall()
        {
            ToolCallRequired.Value = true;
            return new ToolCallRequiredScope();
        }

        private sealed class ToolCallRequiredScope : IDisposable
        {
            public void Dispose() => ToolCallRequired.Value = false;
        }

        private async Task TryDetectPreferredModelAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, ModelsUrl);
                ApplyHeaders(request);

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                string responseBody = await ReadBodyWithTimeoutAsync(response, cancellationToken);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    await BackendLogService.LogEventAsync("OpenRouterModelsFailed", $"Status: {(int)response.StatusCode} ({response.StatusCode})\n{responseBody}");
                    ResetDetectedModel();
                    return;
                }

                using JsonDocument document = JsonDocument.Parse(responseBody);
                JsonElement root = document.RootElement;
                if (!root.TryGetProperty("data", out JsonElement data)
                    || data.ValueKind != JsonValueKind.Array)
                {
                    ResetDetectedModel();
                    return;
                }

                var models = new List<(string Id, string Label, bool IsFree)>();
                _modelSupportedParameters.Clear();
                _imageInputModelIds.Clear();
                foreach (JsonElement item in data.EnumerateArray())
                {
                    if (!item.TryGetProperty("id", out JsonElement idElement))
                        continue;

                    string id = idElement.GetString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(id))
                        continue;

                    string label = item.TryGetProperty("name", out JsonElement nameElement)
                        ? nameElement.GetString() ?? id
                        : id;
                    bool isFree = id.Contains(":free", StringComparison.OrdinalIgnoreCase);
                    models.Add((id, label, isFree));

                    if (item.TryGetProperty("supported_parameters", out JsonElement supportedParametersElement)
                        && supportedParametersElement.ValueKind == JsonValueKind.Array)
                    {
                        var supportedParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (JsonElement parameterElement in supportedParametersElement.EnumerateArray())
                        {
                            string parameter = parameterElement.GetString() ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(parameter))
                                supportedParameters.Add(parameter.Trim());
                        }

                        _modelSupportedParameters[id] = supportedParameters;
                    }

                    NativeReasoningInfo reasoningInfo = NativeReasoning.FromOpenRouterModel(item);
                    if (reasoningInfo.Supported)
                        _modelReasoning[id] = reasoningInfo;
                    else
                        _modelReasoning.Remove(id);

                    if (item.TryGetProperty("architecture", out JsonElement architectureElement)
                        && architectureElement.ValueKind == JsonValueKind.Object
                        && architectureElement.TryGetProperty("input_modalities", out JsonElement inputModalitiesElement)
                        && inputModalitiesElement.ValueKind == JsonValueKind.Array
                        && inputModalitiesElement.EnumerateArray().Any(m => string.Equals(m.GetString(), "image", StringComparison.OrdinalIgnoreCase)))
                    {
                        _imageInputModelIds.Add(id);
                    }
                }

                _availableModels = models;

                if (models.Count == 0)
                {
                    ResetDetectedModel();
                    return;
                }

                OpenRouterModelProfile preferredProfile = SupportedModelProfiles.FirstOrDefault(IsProfileAvailable);
                if (preferredProfile != null)
                {
                    SetDetectedModel(preferredProfile.AliasId, preferredProfile.AliasLabel);
                    return;
                }

                ResetDetectedModel();
            }
            catch (Exception ex)
            {
                await BackendLogService.LogErrorAsync("OpenRouterModelsFailed", ex);
                ResetDetectedModel();
            }
        }

        private HttpRequestMessage BuildChatRequest(
            List<OpenRouterMessage> messages,
            string systemPrompt,
            string modelId,
            bool thinkingEnabled,
            double temperature,
            double topP,
            int maxTokens,
            IReadOnlyList<OpenRouterToolDefinition>? tools,
            bool stream = false,
            IReadOnlyList<string>? stopSequences = null,
            bool isCustomEndpoint = false,
            bool isManagedEndpoint = false,
            bool disableToolCalls = false,
            bool isCodingRequest = false)
        {
            JsonArray messagePayload = BuildMessages(messages, systemPrompt);
            JsonObject payload = new()
            {
                ["model"] = modelId,
                ["messages"] = messagePayload,
                ["max_tokens"] = maxTokens,
                ["stream"] = stream
            };

            // OpenAI-compatible servers (llama.cpp, Ollama, vLLM) only put token usage on a
            // streamed reply when asked. OpenRouter and the managed gateway already include it.
            if (stream && isCustomEndpoint)
                payload["stream_options"] = new JsonObject { ["include_usage"] = true };

            if (SupportsParameter(modelId, "temperature"))
                payload["temperature"] = temperature;

            if (SupportsParameter(modelId, "top_p"))
                payload["top_p"] = topP;

            // Reviewed per-model settings (ModelSettingsRegistry): a Hybrid Local server gets its
            // model family's recommended sampling; DeepSeek thinking turns drop sampling the API
            // ignores. Unknown models are left exactly as above.
            ModelSettingsRegistry.ApplyToRequest(payload, modelId, thinkingEnabled, isCodingRequest, isCustomEndpoint,
                ModelSettingsRegistry.UserEntries(ModelSettingsUserFilePath));

            JsonArray stopPayload = BuildStopPayload(stopSequences);
            if (stopPayload.Count > 0)
                payload["stop"] = stopPayload;

            // Only send the reasoning parameter when the user actually enables thinking mode.
            // Sending reasoning:{effort:"low"} on every request causes providers that don't
            // support the field to reject the request with an immediate "Provider returned error".
            NativeReasoningInfo? nativeReasoning = null;
            if (!isCustomEndpoint && !isManagedEndpoint)
                _modelReasoning.TryGetValue(modelId ?? string.Empty, out nativeReasoning);
            else if (isManagedEndpoint && (IsManagedEndpointModel(modelId ?? string.Empty)
                || string.Equals(modelId, AxiomSubscriptionModel, StringComparison.OrdinalIgnoreCase)))
                nativeReasoning = _modelReasoning.TryGetValue(AxiomSubscriptionModel, out NativeReasoningInfo? listed)
                    ? listed
                    : NativeReasoning.SubscriptionModel;
            if (nativeReasoning != null)
            {
                // The model list says how this model thinks: never tell an always-thinking model
                // to stop, and fit the effort to the levels it accepts (NativeReasoning).
                NativeReasoningDecision decision = NativeReasoning.Decide(nativeReasoning, thinkingEnabled, EffortPolicy.Current);
                if (decision.Mode == NativeReasoningMode.Enable)
                {
                    payload["reasoning"] = decision.Effort != null
                        ? new JsonObject { ["effort"] = decision.Effort }
                        : new JsonObject { ["enabled"] = true };
                }
                else if (decision.Mode == NativeReasoningMode.Disable)
                {
                    payload["reasoning"] = new JsonObject { ["enabled"] = false, ["exclude"] = true };
                }
                NoteReasoningDecision(modelId!, nativeReasoning, decision);
            }
            else if (thinkingEnabled && SupportsParameter(modelId, "reasoning"))
            {
                // Provider effort is a hint, not a universal capability. Only attach it after
                // capability metadata confirms the reasoning parameter is accepted.
                string effort = EffortPolicy.CloudReasoningEffort(EffortPolicy.Current);
                payload["reasoning"] = new JsonObject { ["effort"] = effort };
            }
            else if (!thinkingEnabled && SupportsParameter(modelId, "reasoning"))
            {
                // Reasoning-by-default hybrids (Nemotron and friends) sit in the fallback chain.
                // Without an explicit opt-out they burn thousands of tokens on chain-of-thought —
                // minutes of extra latency — and some providers stream that deliberation inline in
                // the content channel, where the council pipeline can mistake it for a deliverable.
                // enabled:false turns reasoning off where the provider supports it; exclude:true
                // keeps any reasoning a provider still produces out of the response.
                payload["reasoning"] = new JsonObject { ["enabled"] = false, ["exclude"] = true };
            }
            else if (thinkingEnabled && isCustomEndpoint)
            {
                // Self-hosted servers don't take OpenRouter's reasoning object, so the effort
                // level used to change nothing on Hybrid Local. llama.cpp and vLLM read
                // chat_template_kwargs (the Qwen3-style thinking switch); templates without the
                // switch and servers without the field ignore it. reasoning_effort is NOT sent:
                // Ollama rejects it outright for models that cannot think. Only sent when
                // thinking is requested, so turns without thinking behave exactly as before.
                payload["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = true };
                // A server that lists reasoning_effort in its model list gets the effort level
                // too, so High, Extra High and Ultra ask for different thinking budgets.
                if (_customEndpointSupportsReasoningEffort)
                    payload["reasoning_effort"] = EffortPolicy.CustomEndpointReasoningEffort(EffortPolicy.Current);
            }
            else if (!thinkingEnabled && isCustomEndpoint && (_customEndpointSupportsReasoningEffort || _customEndpointThinkingSwitchable))
            {
                // A server that lists reasoning_effort controls thinking, so say "off" plainly
                // instead of leaving it to the server's own default for the loaded model.
                // Templates differ in which switch they read: Qwen-style ones read enable_thinking,
                // gpt-oss-style ones read reasoning_effort (and cannot turn thinking off, only down).
                // A model kept thinking at length with only the first sent (owner runs, 2026-12-17),
                // so both go; a template ignores a variable it does not use.
                payload["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false, ["reasoning_effort"] = "low" };
                if (_customEndpointSupportsReasoningEffort)
                    payload["reasoning_effort"] = "low";
            }

            if (tools != null && tools.Count > 0 && SupportsParameter(modelId, "tools"))
            {
                payload["tools"] = BuildTools(tools);
                if (SupportsParameter(modelId, "tool_choice"))
                    payload["tool_choice"] = disableToolCalls ? "none" : ToolCallRequired.Value ? "required" : "auto";
            }

            string targetUrl = isManagedEndpoint
                ? ManagedEndpointChatCompletionsUrl
                : isCustomEndpoint
                    ? CustomEndpointChatCompletionsUrl
                    : ChatCompletionsUrl;
            var request = new HttpRequestMessage(HttpMethod.Post, targetUrl)
            {
                Content = new StringContent(payload.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json")
            };
            if (isManagedEndpoint)
                ApplyManagedEndpointHeaders(request);
            else if (isCustomEndpoint)
                ApplyCustomEndpointHeaders(request);
            else
                ApplyHeaders(request);
            return request;
        }

        private static JsonArray BuildStopPayload(IReadOnlyList<string>? stopSequences)
        {
            var payload = new JsonArray();
            if (stopSequences == null || stopSequences.Count == 0)
                return payload;

            foreach (string stop in stopSequences
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.TrimEnd('\r', '\n'))
                .Distinct(StringComparer.Ordinal)
                .Take(8))
            {
                payload.Add(stop);
            }

            return payload;
        }

        private static JsonArray BuildMessages(List<OpenRouterMessage> conversationMessages, string systemPrompt)
        {
            var messages = new JsonArray();
            if (!string.IsNullOrWhiteSpace(systemPrompt))
            {
                messages.Add(new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = systemPrompt
                });
            }

            int messageIndex = 0;
            foreach (OpenRouterMessage message in conversationMessages ?? [])
            {
                if (message == null)
                    continue;

                string normalizedRole = NormalizeRole(message.Role);
                JsonObject messageObject = new()
                {
                    ["role"] = normalizedRole
                };

                if (message.ToolCalls?.Count > 0)
                    messageObject["tool_calls"] = BuildToolCallPayload(message.ToolCalls, messageIndex);

                if (!string.IsNullOrWhiteSpace(message.ToolCallId))
                    messageObject["tool_call_id"] = message.ToolCallId;

                if (!string.IsNullOrWhiteSpace(message.ReasoningContent)
                    && string.Equals(normalizedRole, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    // "reasoning_content" is DeepSeek's (and vLLM/llama.cpp's) field; OpenRouter
                    // reads "reasoning" on assistant messages and forwards it to the provider.
                    messageObject["reasoning_content"] = message.ReasoningContent;
                    messageObject["reasoning"] = message.ReasoningContent;
                }

                if (string.Equals(normalizedRole, "assistant", StringComparison.OrdinalIgnoreCase)
                    && message.ToolCalls?.Count > 0
                    && string.IsNullOrWhiteSpace(message.Text))
                {
                    messageObject["content"] = JsonValue.Create((string?)null);
                }
                else if (string.Equals(normalizedRole, "user", StringComparison.OrdinalIgnoreCase)
                    && message.ImageDataUrls?.Count > 0)
                {
                    var contentParts = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = message.Text ?? string.Empty }
                    };
                    foreach (string imageDataUrl in message.ImageDataUrls)
                    {
                        if (string.IsNullOrWhiteSpace(imageDataUrl))
                            continue;

                        contentParts.Add(new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject { ["url"] = imageDataUrl }
                        });
                    }

                    messageObject["content"] = contentParts;
                }
                else
                {
                    messageObject["content"] = message.Text ?? string.Empty;
                }

                messages.Add(messageObject);
                messageIndex++;
            }

            return messages;
        }

        private static JsonArray BuildTools(IReadOnlyList<OpenRouterToolDefinition> tools)
        {
            var payload = new JsonArray();
            foreach (OpenRouterToolDefinition tool in tools)
            {
                if (tool == null || string.IsNullOrWhiteSpace(tool.Name))
                    continue;

                payload.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description ?? string.Empty,
                        ["parameters"] = tool.ParametersSchema?.DeepClone() ?? new JsonObject()
                    }
                });
            }

            return payload;
        }

        private static JsonArray BuildToolCallPayload(IReadOnlyList<OpenRouterToolCall> toolCalls, int messageIndex)
        {
            var payload = new JsonArray();
            int callIndex = 0;
            foreach (OpenRouterToolCall toolCall in toolCalls ?? [])
            {
                if (toolCall == null || string.IsNullOrWhiteSpace(toolCall.Name))
                    continue;

                payload.Add(new JsonObject
                {
                    ["id"] = string.IsNullOrWhiteSpace(toolCall.Id) ? $"call_{messageIndex}_{callIndex}" : toolCall.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = toolCall.Name,
                        ["arguments"] = string.IsNullOrWhiteSpace(toolCall.ArgumentsJson) ? "{}" : toolCall.ArgumentsJson
                    }
                });
                callIndex++;
            }

            return payload;
        }

        private int GetPromptTokenBudget(
            OpenRouterModelProfile modelProfile,
            int maxCompletionTokens,
            IReadOnlyList<OpenRouterToolDefinition>? tools)
        {
            int contextWindow = Math.Max(4096, modelProfile.ApproximateContextWindowTokens);
            int safetyMargin = Math.Max(1024, contextWindow / 100);
            int toolTokens = EstimateToolDefinitionTokens(tools);
            return Math.Max(2048, contextWindow - Math.Max(1, maxCompletionTokens) - safetyMargin - toolTokens);
        }

        private string FitSystemPromptToContextBudget(
            OpenRouterModelProfile modelProfile,
            string systemPrompt,
            int promptTokenBudget)
        {
            if (!modelProfile.IsCustomEndpoint || string.IsNullOrWhiteSpace(systemPrompt))
                return systemPrompt;

            int systemTokenBudget = Math.Max(
                CustomEndpointMinimumSystemPromptTokens,
                (int)(promptTokenBudget * CustomEndpointSystemPromptShare));
            if (EstimateTokenCountForBudget(systemPrompt) <= systemTokenBudget)
                return systemPrompt;

            int characterBudget = Math.Max(1600, systemTokenBudget * 3);
            string compacted = systemPrompt.Length <= characterBudget
                ? systemPrompt
                : systemPrompt[..(characterBudget / 2)].TrimEnd()
                  + "\n[...system context compacted...]\n"
                  + systemPrompt[^((characterBudget / 2) - 48)..].TrimStart();

            while (compacted.Length > 1600 && EstimateTokenCountForBudget(compacted) > systemTokenBudget)
            {
                int nextBudget = Math.Max(1600, compacted.Length - 256);
                compacted = compacted[..(nextBudget / 2)].TrimEnd()
                    + "\n[...system context compacted...]\n"
                    + compacted[^((nextBudget / 2) - 48)..].TrimStart();
            }

            return compacted;
        }

        // Public wrapper so callers outside this class (e.g. Workplace's own budget/sizing
        // functions) can reuse this exact, already-correct arithmetic instead of re-deriving their
        // own constants against a model's real context window.
        public int GetPromptTokenBudgetForModel(string modelId, int maxCompletionTokens, IReadOnlyList<OpenRouterToolDefinition>? tools = null)
        {
            OpenRouterModelProfile profile = FindModelProfile(modelId) ?? SupportedModelProfiles[0];
            return GetPromptTokenBudget(profile, maxCompletionTokens, tools);
        }

        private int EstimateRequestPromptTokens(
            IEnumerable<OpenRouterMessage> messages,
            string systemPrompt,
            IReadOnlyList<OpenRouterToolDefinition>? tools)
        {
            return EstimateConversationTokens(messages, systemPrompt) + EstimateToolDefinitionTokens(tools);
        }

        private int EstimateToolDefinitionTokens(IReadOnlyList<OpenRouterToolDefinition>? tools)
        {
            if (tools == null || tools.Count == 0)
                return 0;

            int total = 0;
            foreach (OpenRouterToolDefinition tool in tools)
            {
                total += 12;
                total += EstimateTokenCount(tool.Name);
                total += EstimateTokenCount(tool.Description);
                total += EstimateTokenCount(tool.ParametersSchema?.ToJsonString());
            }

            return total;
        }

        private int ApplyPromptTokenCorrection(int estimate)
        {
            if (estimate <= 0)
                return 0;

            lock (_tokenUsageGate)
                return Math.Max(1, (int)Math.Ceiling(estimate * _promptTokenEstimateCorrectionFactor));
        }

        private void RecordTokenUsage(OpenRouterTokenUsage? usage, int estimatedPromptTokens)
        {
            if (usage == null)
                return;

            lock (_tokenUsageGate)
            {
                _lastTokenUsage = usage;
                if (!usage.IsEstimated && usage.PromptTokens > 0 && estimatedPromptTokens > 0)
                {
                    double observedRatio = Math.Clamp(usage.PromptTokens / (double)estimatedPromptTokens, 0.5d, 3d);
                    _promptTokenEstimateCorrectionFactor = Math.Clamp(
                        (_promptTokenEstimateCorrectionFactor * 0.7d) + (observedRatio * 0.3d),
                        0.5d,
                        3d);
                }
            }

            try
            {
                TokenUsageRecorded?.Invoke(usage);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"OpenRouter usage observer error: {ex.Message}");
            }
        }

        private static int GetConversationHistoryMessageLimit(OpenRouterModelProfile profile)
        {
            int window = Math.Max(4096, profile.ApproximateContextWindowTokens);
            if (window >= 131072)
                return 120;
            if (window >= 65536)
                return 80;
            if (window >= 32768)
                return 50;
            if (window >= 16384)
                return 36;
            return ConversationHistoryMessageLimit;
        }

        private static int GetConversationHistoryCharacterBudget(OpenRouterModelProfile profile)
        {
            int window = Math.Max(4096, profile.ApproximateContextWindowTokens);
            return Math.Clamp((int)(window * 2.8), ConversationHistoryCharacterBudget, 800000);
        }

        private List<OpenRouterMessage> TrimConversationHistory(
            List<OpenRouterMessage> conversationHistory,
            int maxMessages,
            int maxChars,
            int maxPromptTokens,
            string systemPrompt)
        {
            if (conversationHistory == null || conversationHistory.Count == 0)
                return new List<OpenRouterMessage>();

            var allMessages = conversationHistory.Where(message => message != null).ToList();
            if (allMessages.Count == 0)
                return new List<OpenRouterMessage>();

            int startIndex = Math.Max(0, allMessages.Count - Math.Max(1, maxMessages));
            var candidates = allMessages
                .Where((message, index) => index >= startIndex || message.PreserveFullText || message.AgentStep)
                .ToList();

            var selectedReversed = new List<OpenRouterMessage>();
            int totalChars = 0;
            int totalTokens = EstimateTokenCountForBudget(systemPrompt);

            for (int i = candidates.Count - 1; i >= 0; i--)
            {
                OpenRouterMessage message = candidates[i];
                bool isFinalMessage = i == candidates.Count - 1;
                bool preserveWhole = isFinalMessage || message.PreserveFullText;

                string text = (message.Text ?? string.Empty).Trim();
                if (!preserveWhole && !message.AgentStep && text.Length > PerHistoryMessageCharacterLimit)
                    text = text[..PerHistoryMessageCharacterLimit];

                OpenRouterMessage normalizedMessage = message with { Text = text };
                int toolChars = message.ToolCalls?.Sum(call => (call.Name?.Length ?? 0) + (call.ArgumentsJson?.Length ?? 0)) ?? 0;
                int messageChars = text.Length + toolChars;
                int messageTokens = EstimateConversationTokensForBudget([normalizedMessage]);

                bool exceedsCharacterBudget = totalChars + messageChars > maxChars;
                bool exceedsTokenBudget = totalTokens + messageTokens > maxPromptTokens;
                if (!preserveWhole && selectedReversed.Count > 0 && (exceedsCharacterBudget || exceedsTokenBudget))
                    continue;

                selectedReversed.Add(normalizedMessage);
                totalChars += messageChars;
                totalTokens += messageTokens;
            }

            selectedReversed.Reverse();
            return RepairToolCallPairing(selectedReversed);
        }

        // Trimming can strand a tool-result message from the assistant tool_calls turn that produced
        // it (or leave an assistant tool_calls turn whose results were dropped). OpenAI-compatible
        // endpoints reject both shapes with a 400, so repair the pairing after trimming.
        private static List<OpenRouterMessage> RepairToolCallPairing(List<OpenRouterMessage> messages)
        {
            if (messages.Count == 0)
                return messages;

            var toolResultIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (OpenRouterMessage message in messages)
            {
                if (string.Equals(NormalizeRole(message.Role), "tool", StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(message.ToolCallId))
                {
                    toolResultIds.Add(message.ToolCallId);
                }
            }

            var seenToolCallIds = new HashSet<string>(StringComparer.Ordinal);
            var repaired = new List<OpenRouterMessage>(messages.Count);
            foreach (OpenRouterMessage message in messages)
            {
                if (string.Equals(NormalizeRole(message.Role), "tool", StringComparison.Ordinal))
                {
                    // Drop tool results whose originating assistant tool_calls turn is not present earlier.
                    if (string.IsNullOrWhiteSpace(message.ToolCallId) || !seenToolCallIds.Contains(message.ToolCallId))
                        continue;

                    repaired.Add(message);
                    continue;
                }

                if (message.ToolCalls?.Count > 0)
                {
                    bool allResultsPresent = message.ToolCalls.All(call =>
                        call != null && !string.IsNullOrWhiteSpace(call.Id) && toolResultIds.Contains(call.Id));

                    if (!allResultsPresent)
                    {
                        // Results were trimmed away — keep any salvageable text, drop the tool calls.
                        if (string.IsNullOrWhiteSpace(message.Text))
                            continue;

                        repaired.Add(message with { ToolCalls = null });
                        continue;
                    }

                    foreach (OpenRouterToolCall call in message.ToolCalls)
                        seenToolCallIds.Add(call.Id);
                }

                repaired.Add(message);
            }

            return repaired;
        }

        private static string? TryGetStreamErrorCode(JsonElement errorElement)
        {
            if (errorElement.ValueKind == JsonValueKind.Object
                && errorElement.TryGetProperty("code", out JsonElement codeElement)
                && codeElement.ValueKind == JsonValueKind.String)
            {
                return codeElement.GetString();
            }

            return null;
        }

        private bool TryGetCustomEndpointDirectFailure(
            HttpStatusCode statusCode,
            string responseBody,
            bool isManagedEndpoint,
            out string message)
        {
            message = string.Empty;
            bool hasGatewayError = TryExtractGatewayError(responseBody, out string? code, out string? gatewayMessage);

            if (statusCode == HttpStatusCode.Unauthorized)
            {
                if (isManagedEndpoint
                    || string.Equals(code, "sign_in_required", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_customEndpointModelId, AxiomSubscriptionModel, StringComparison.OrdinalIgnoreCase))
                {
                    message = "Your Axiom account session is no longer active. Sign in again in Settings > Cloud AI.";
                    return true;
                }

                if (hasGatewayError && !string.IsNullOrWhiteSpace(gatewayMessage))
                {
                    message = gatewayMessage;
                    return true;
                }
            }

            if (statusCode == HttpStatusCode.TooManyRequests
                && hasGatewayError
                && (string.Equals(code, "axiom_session_limit_reached", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(code, "axiom_weekly_limit_reached", StringComparison.OrdinalIgnoreCase))
                && !string.IsNullOrWhiteSpace(gatewayMessage))
            {
                message = FormatGatewayResetTimestamps(gatewayMessage);
                return true;
            }

            if (statusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity
                && hasGatewayError
                && !string.IsNullOrWhiteSpace(gatewayMessage))
            {
                message = gatewayMessage;
                return true;
            }

            return false;
        }

        private static string FormatGatewayResetTimestamps(string text)
            => Regex.Replace(
                text,
                @"\b\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})\b",
                match => DateTimeOffset.TryParse(match.Value, out DateTimeOffset dto)
                    ? dto.ToLocalTime().ToString("dddd h:mm tt")
                    : match.Value);

        private static bool TryExtractGatewayError(string? responseBody, out string? code, out string? message)
        {
            code = null;
            message = null;
            if (string.IsNullOrWhiteSpace(responseBody))
                return false;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.ValueKind != JsonValueKind.Object
                    || !doc.RootElement.TryGetProperty("error", out JsonElement errorElement)
                    || errorElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                if (errorElement.TryGetProperty("code", out JsonElement codeElement)
                    && codeElement.ValueKind == JsonValueKind.String)
                {
                    code = codeElement.GetString()?.Trim();
                }

                if (errorElement.TryGetProperty("message", out JsonElement messageElement)
                    && messageElement.ValueKind == JsonValueKind.String)
                {
                    message = messageElement.GetString()?.Trim();
                }

                return !string.IsNullOrWhiteSpace(code) || !string.IsNullOrWhiteSpace(message);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static string ExtractStreamErrorMessage(JsonElement errorElement)
        {
            if (errorElement.ValueKind == JsonValueKind.Object
                && errorElement.TryGetProperty("message", out JsonElement messageElement)
                && messageElement.ValueKind == JsonValueKind.String)
            {
                string message = messageElement.GetString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(message))
                    return message.Trim();
            }

            string raw = errorElement.ToString();
            return string.IsNullOrWhiteSpace(raw)
                ? "Provider returned an unspecified mid-stream error."
                : Truncate(raw, 300);
        }

        // Strips meaningless padding/sentinel tokens (e.g. Gemma's literal "<pad>") that a degenerate
        // provider can leak into visible content, plus NUL/control-character garbage that would
        // otherwise render as empty boxes or be persisted into written workspace files.
        internal static string StripPadSentinelTokens(string text)
            => string.IsNullOrEmpty(text)
                ? text ?? string.Empty
                : ControlCharacterRegex.Replace(PadSentinelTokenRegex.Replace(text, string.Empty), string.Empty);

        private static string ExtractMessageContent(JsonElement message)
        {
            if (!message.TryGetProperty("content", out JsonElement content))
                return string.Empty;

            return StripPadSentinelTokens(OpenRouterContentParts.ExtractText(content, includeReasoningParts: false));
        }

        private static string ExtractReasoningContent(JsonElement firstChoice, JsonElement message)
        {
            var parts = new List<string>();

            if (message.TryGetProperty("reasoning", out JsonElement reasoning))
                parts.Add(OpenRouterContentParts.ExtractText(reasoning, includeReasoningParts: true));

            // Self-hosted servers name the same field "reasoning_content" or "thinking".
            if (message.TryGetProperty("reasoning_content", out JsonElement reasoningContent))
                parts.Add(OpenRouterContentParts.ExtractText(reasoningContent, includeReasoningParts: true));

            if (message.TryGetProperty("thinking", out JsonElement thinking))
                parts.Add(OpenRouterContentParts.ExtractText(thinking, includeReasoningParts: true));

            if (message.TryGetProperty("reasoning_details", out JsonElement reasoningDetails))
                parts.Add(OpenRouterContentParts.ExtractText(reasoningDetails, includeReasoningParts: true));

            if (firstChoice.TryGetProperty("reasoning", out JsonElement choiceReasoning))
                parts.Add(OpenRouterContentParts.ExtractText(choiceReasoning, includeReasoningParts: true));

            if (firstChoice.TryGetProperty("reasoning_details", out JsonElement choiceReasoningDetails))
                parts.Add(OpenRouterContentParts.ExtractText(choiceReasoningDetails, includeReasoningParts: true));

            if (message.TryGetProperty("content", out JsonElement content))
                parts.Add(OpenRouterContentParts.ExtractReasoningFromContent(content));

            return string.Join("\n\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal));
        }

        private static IReadOnlyList<OpenRouterToolCall> ExtractToolCalls(JsonElement message)
        {
            var toolCalls = new List<OpenRouterToolCall>();
            if (!message.TryGetProperty("tool_calls", out JsonElement toolCallsElement)
                || toolCallsElement.ValueKind != JsonValueKind.Array)
            {
                return toolCalls;
            }

            foreach (JsonElement toolCallElement in toolCallsElement.EnumerateArray())
            {
                string id = toolCallElement.TryGetProperty("id", out JsonElement idElement)
                    ? idElement.GetString() ?? Guid.NewGuid().ToString("N")
                    : Guid.NewGuid().ToString("N");

                if (!toolCallElement.TryGetProperty("function", out JsonElement functionElement))
                    continue;

                string name = functionElement.TryGetProperty("name", out JsonElement nameElement)
                    ? nameElement.GetString() ?? string.Empty
                    : string.Empty;
                string argumentsJson = functionElement.TryGetProperty("arguments", out JsonElement argumentsElement)
                    ? argumentsElement.GetString() ?? "{}"
                    : "{}";

                if (string.IsNullOrWhiteSpace(name))
                    continue;

                toolCalls.Add(new OpenRouterToolCall(id, name, string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson));
            }

            return toolCalls;
        }

        private static void AppendStreamingToolCalls(JsonElement delta, IDictionary<int, StreamingToolCallAccumulator> accumulators)
        {
            if (!delta.TryGetProperty("tool_calls", out JsonElement toolCallsElement)
                || toolCallsElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            int fallbackIndex = 0;
            foreach (JsonElement toolCallElement in toolCallsElement.EnumerateArray())
            {
                int index = toolCallElement.TryGetProperty("index", out JsonElement indexElement) && indexElement.TryGetInt32(out int parsedIndex)
                    ? parsedIndex
                    : fallbackIndex;

                if (!accumulators.TryGetValue(index, out StreamingToolCallAccumulator? accumulator))
                {
                    accumulator = new StreamingToolCallAccumulator();
                    accumulators[index] = accumulator;
                }

                if (toolCallElement.TryGetProperty("id", out JsonElement idElement))
                {
                    string id = idElement.GetString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(id))
                        accumulator.Id = id;
                }

                if (toolCallElement.TryGetProperty("function", out JsonElement functionElement)
                    && functionElement.ValueKind == JsonValueKind.Object)
                {
                    if (functionElement.TryGetProperty("name", out JsonElement nameElement))
                    {
                        string namePart = nameElement.GetString() ?? string.Empty;
                        if (!string.IsNullOrEmpty(namePart))
                            accumulator.Name.Append(namePart);
                    }

                    if (functionElement.TryGetProperty("arguments", out JsonElement argumentsElement))
                    {
                        string argumentsPart = argumentsElement.GetString() ?? string.Empty;
                        if (!string.IsNullOrEmpty(argumentsPart))
                            accumulator.Arguments.Append(argumentsPart);
                    }
                }

                fallbackIndex++;
            }
        }

        private static IReadOnlyList<OpenRouterToolCall> BuildStreamingToolCalls(IDictionary<int, StreamingToolCallAccumulator> accumulators)
        {
            if (accumulators == null || accumulators.Count == 0)
                return Array.Empty<OpenRouterToolCall>();

            return accumulators
                .OrderBy(pair => pair.Key)
                .Select(pair => new OpenRouterToolCall(
                    string.IsNullOrWhiteSpace(pair.Value.Id) ? Guid.NewGuid().ToString("N") : pair.Value.Id,
                    pair.Value.Name.ToString(),
                    string.IsNullOrWhiteSpace(pair.Value.Arguments.ToString()) ? "{}" : pair.Value.Arguments.ToString()))
                .Where(call => !string.IsNullOrWhiteSpace(call.Name))
                .ToArray();
        }

        private sealed class StreamingToolCallAccumulator
        {
            public string Id { get; set; } = string.Empty;
            public StringBuilder Name { get; } = new();
            public StringBuilder Arguments { get; } = new();
        }

        private static List<OpenRouterMessage> BuildConversation(List<OpenRouterMessage> conversationHistory, string userMessage)
        {
            var messages = conversationHistory?.Where(m => m != null).ToList() ?? new List<OpenRouterMessage>();
            messages.Add(new OpenRouterMessage("user", userMessage ?? string.Empty));
            return messages;
        }

        private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                    {
                        value = property.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        private void ApplyHeaders(HttpRequestMessage request)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            request.Headers.TryAddWithoutValidation("HTTP-Referer", "https://axiom.local");
            request.Headers.TryAddWithoutValidation("X-Title", "Axiom");
        }

        private void ApplyCustomEndpointHeaders(HttpRequestMessage request)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _customEndpointApiKey);
        }

        private void ApplyManagedEndpointHeaders(HttpRequestMessage request)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _managedEndpointToken);
        }

        private void SetDetectedModel(string modelId, string modelLabel)
        {
            DetectedModelId = string.IsNullOrWhiteSpace(modelId) ? DefaultModelId : modelId.Trim();
            DetectedModelLabel = string.IsNullOrWhiteSpace(modelLabel) ? DetectedModelId : modelLabel.Trim();
        }

        private void ResetDetectedModel()
        {
            DetectedModelId = DefaultModelId;
            DetectedModelLabel = DefaultModelLabel;
            _availableModels = new List<(string Id, string Label, bool IsFree)>();
            _modelSupportedParameters.Clear();
        }

        /// <summary>
        /// True when the selected model (or any API model behind its alias profile) advertises
        /// image input modality on OpenRouter. Used to decide whether image attachments are
        /// actually transmitted — and whether the system prompt may claim they are visible.
        /// </summary>
        public bool HasImageInputCatalog =>
            _imageInputModelIds.Count > 0 || CustomEndpointResolvedSupportsImageInput || HasValidManagedEndpoint;

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, OpenRouterModelHealth Health)> ModelHealthCache =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan ModelHealthFreshFor = TimeSpan.FromMinutes(3);

        /// <summary>
        /// Whether an OpenRouter model is answering right now, from OpenRouter's public endpoint
        /// list (no key, no quota). Unknown for Hybrid Local, the subscription, and on any failure;
        /// remembered for a few minutes.
        /// </summary>
        private static readonly ImageInputFailureMemory ImageInputFailures = new();

        /// <summary>True when this model's provider refused a request with images in the last few minutes.</summary>
        public bool TryGetRecentImageFailure(string modelId, out string reason)
        {
            reason = string.Empty;
            OpenRouterModelProfile? profile = FindModelProfile((modelId ?? string.Empty).Trim());
            return profile != null && ImageInputFailures.TryGetRecentFailure(profile.AliasId, DateTime.UtcNow, out reason);
        }

        private static void NoteImageRequestFailed(OpenRouterModelProfile profile, IReadOnlyList<OpenRouterMessage> messages, string? body)
        {
            if (messages.Any(m => m.ImageDataUrls?.Count > 0))
                ImageInputFailures.RecordFailure(profile.AliasId, ProviderErrorReason(body), DateTime.UtcNow);
        }

        private static void NoteImageRequestWorked(OpenRouterModelProfile profile, IReadOnlyList<OpenRouterMessage> messages)
        {
            if (messages.Any(m => m.ImageDataUrls?.Count > 0))
                ImageInputFailures.RecordSuccess(profile.AliasId);
        }

        public async Task<OpenRouterModelHealth> GetModelHealthAsync(string modelId, CancellationToken cancellationToken = default)
        {
            OpenRouterModelProfile? profile = FindModelProfile((modelId ?? string.Empty).Trim());
            if (profile == null || profile.IsCustomEndpoint || profile.IsManagedEndpoint || string.IsNullOrWhiteSpace(profile.PrimaryApiModelId))
                return OpenRouterModelHealth.Unknown;
            string apiId = profile.PrimaryApiModelId;
            if (ModelHealthCache.TryGetValue(apiId, out var cached) && DateTime.UtcNow - cached.At < ModelHealthFreshFor)
                return cached.Health;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(TimeSpan.FromSeconds(6));
                using var request = new HttpRequestMessage(HttpMethod.Get, ModelsUrl + "/" + apiId + "/endpoints");
                using HttpResponseMessage response = await Http.SendAsync(request, limit.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                    return OpenRouterModelHealth.Unknown;
                OpenRouterModelHealth health = OpenRouterModelHealth.Parse(await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
                ModelHealthCache[apiId] = (DateTime.UtcNow, health);
                if (health.IsDown || health.IsDegraded)
                    await BackendLogService.LogEventAsync("OpenRouterModelHealth", $"Model:{profile.AliasLabel}; {(health.IsDown ? "down" : "degraded")}; {health.Describe()}").ConfigureAwait(false);
                return health;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                return OpenRouterModelHealth.Unknown;
            }
        }

        public bool SupportsImageInput(string modelId)
        {
            string normalized = (modelId ?? string.Empty).Trim();
            OpenRouterModelProfile profile = FindModelProfile(normalized);
            if (profile?.IsManagedEndpoint == true)
                return true;
            if (profile?.IsCustomEndpoint == true)
            {
                return CustomEndpointResolvedSupportsImageInput
                    || _imageInputModelIds.Contains(CustomEndpointModelId)
                    || (!string.IsNullOrWhiteSpace(_customEndpointModelId) && _imageInputModelIds.Contains(_customEndpointModelId))
                    || CustomEndpointMetadataParser.LooksLikeVisionModel(_customEndpointModelId)
                    || CustomEndpointMetadataParser.LooksLikeVisionModel(normalized);
            }

            if (_imageInputModelIds.Count == 0)
                return profile?.KnownImageInput == true;

            if (_imageInputModelIds.Contains(normalized))
                return true;

            return profile != null && profile.AllApiModelIds.Any(_imageInputModelIds.Contains);
        }

        private bool SupportsParameter(string modelId, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(parameterName))
                return true;

            if (_modelSupportedParameters.TryGetValue(modelId ?? string.Empty, out HashSet<string>? supportedParameters)
                && supportedParameters.Count > 0)
            {
                return supportedParameters.Contains(parameterName);
            }

            string normalizedModelId = (modelId ?? string.Empty).Trim();
            if (IsManagedEndpointModel(normalizedModelId)
                || string.Equals(normalizedModelId, AxiomSubscriptionModel, StringComparison.OrdinalIgnoreCase))
            {
                // DigitalOcean's 1017 OpenRouter route supports reasoning/effort and tool fields while omitting stop.
                return !string.Equals(parameterName, "stop", StringComparison.OrdinalIgnoreCase);
            }

            if (string.Equals(normalizedModelId, CustomEndpointModelId, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(_customEndpointModelId)
                    && string.Equals(normalizedModelId, _customEndpointModelId, StringComparison.OrdinalIgnoreCase)))
            {
                // Untested field against arbitrary OpenAI-compatible servers -- omit it rather than
                // assume support. temperature/top_p/tools/tool_choice are left enabled as normal.
                return !string.Equals(parameterName, "reasoning", StringComparison.OrdinalIgnoreCase);
            }

            if (normalizedModelId.StartsWith("openai/gpt-oss-", StringComparison.OrdinalIgnoreCase))
            {
                // gpt-oss models don't support top_p or the reasoning field.
                return !string.Equals(parameterName, "top_p", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(parameterName, "reasoning", StringComparison.OrdinalIgnoreCase);
            }

            if (normalizedModelId.StartsWith("qwen/qwen3-coder", StringComparison.OrdinalIgnoreCase))
            {
                return !string.Equals(parameterName, "reasoning", StringComparison.OrdinalIgnoreCase);
            }

            if (normalizedModelId.StartsWith("meta-llama/", StringComparison.OrdinalIgnoreCase))
            {
                return !string.Equals(parameterName, "reasoning", StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }

        private static bool ContainsIgnoredProvidersMessage(string responseBody)
        {
            return !string.IsNullOrWhiteSpace(responseBody)
                && responseBody.Contains("All providers have been ignored", StringComparison.OrdinalIgnoreCase);
        }

        // Distinguishes "the key itself has no usage left" from a transient per-model throttle.
        // 402 always means the account is out of credits. A 429 means quota exhaustion only when
        // OpenRouter's body names the per-day free-model limit (per-minute throttles recover on
        // their own and are handled by the retry/fallback paths instead).
        private static bool IsKeyUsageExhausted(HttpStatusCode statusCode, string responseBody)
        {
            if (statusCode == HttpStatusCode.PaymentRequired)
                return true;

            if (statusCode != HttpStatusCode.TooManyRequests || string.IsNullOrWhiteSpace(responseBody))
                return false;

            return responseBody.Contains("free-models-per-day", StringComparison.OrdinalIgnoreCase)
                || responseBody.Contains("per-day", StringComparison.OrdinalIgnoreCase)
                || responseBody.Contains("daily limit", StringComparison.OrdinalIgnoreCase)
                || responseBody.Contains("daily quota", StringComparison.OrdinalIgnoreCase)
                || (responseBody.Contains("quota", StringComparison.OrdinalIgnoreCase)
                    && responseBody.Contains("exceeded", StringComparison.OrdinalIgnoreCase));
        }

        private bool ShouldRetryWithFallback(HttpStatusCode statusCode, string modelId)
        {
            if (string.IsNullOrWhiteSpace(modelId))
                return false;

            return statusCode == HttpStatusCode.NotFound
                || statusCode == HttpStatusCode.TooManyRequests
                || statusCode == HttpStatusCode.BadGateway
                || statusCode == HttpStatusCode.ServiceUnavailable
                || statusCode == HttpStatusCode.GatewayTimeout;
        }

        private IEnumerable<OpenRouterModelProfile> GetValidationProfiles(OpenRouterModelProfile requestedModelProfile)
        {
            if (requestedModelProfile != null)
                yield return requestedModelProfile;

            foreach (OpenRouterModelProfile candidate in AllKnownModelProfiles)
            {
                if (candidate == null)
                    continue;
                if (requestedModelProfile != null && string.Equals(candidate.AliasId, requestedModelProfile.AliasId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!IsSelectableModelAvailable(candidate.AliasId))
                    continue;

                yield return candidate;
            }
        }

        /// <summary>
        /// The error shown when a model's provider fails, with the provider's own reason when it
        /// gave one. Owner, 2026-12-20: Computer Use on Hepha failed with only "temporarily
        /// unavailable" while plain chat worked; the provider was saying "content safety screening
        /// is temporarily unavailable", which it runs on images only.
        /// </summary>
        internal static string ProviderUnavailableMessage(string modelLabel, string? responseBody, bool requestHadImages)
        {
            string reason = ProviderErrorReason(responseBody);
            var text = new StringBuilder($"OpenRouter provider for {modelLabel} is temporarily unavailable");
            if (reason.Length > 0)
                text.Append(" (").Append(reason).Append(')');
            text.Append('.');
            if (requestHadImages)
                text.Append(" The request carried an image; the provider can fail on images while plain text still works.");
            text.Append(" Try again shortly or switch models.");
            return text.ToString();
        }

        /// <summary>"Nvidia: content safety screening is temporarily unavailable", from OpenRouter's error.metadata.</summary>
        internal static string ProviderErrorReason(string? responseBody)
        {
            if (string.IsNullOrWhiteSpace(responseBody))
                return string.Empty;
            try
            {
                using JsonDocument document = JsonDocument.Parse(responseBody);
                if (!document.RootElement.TryGetProperty("error", out JsonElement error)
                    || error.ValueKind != JsonValueKind.Object
                    || !error.TryGetProperty("metadata", out JsonElement metadata)
                    || metadata.ValueKind != JsonValueKind.Object)
                    return string.Empty;
                string provider = metadata.TryGetProperty("provider_name", out JsonElement name) && name.ValueKind == JsonValueKind.String
                    ? name.GetString() ?? string.Empty
                    : string.Empty;
                string raw = metadata.TryGetProperty("raw", out JsonElement rawElement) && rawElement.ValueKind == JsonValueKind.String
                    ? rawElement.GetString() ?? string.Empty
                    : string.Empty;
                // The provider's own body is often JSON again: {"error":{"message":"..."}}.
                try
                {
                    using JsonDocument inner = JsonDocument.Parse(raw);
                    if (inner.RootElement.ValueKind == JsonValueKind.Object
                        && inner.RootElement.TryGetProperty("error", out JsonElement innerError))
                    {
                        if (innerError.ValueKind == JsonValueKind.String)
                            raw = innerError.GetString() ?? raw;
                        else if (innerError.ValueKind == JsonValueKind.Object
                            && innerError.TryGetProperty("message", out JsonElement innerMessage)
                            && innerMessage.ValueKind == JsonValueKind.String)
                            raw = innerMessage.GetString() ?? raw;
                    }
                }
                catch (JsonException) { }
                raw = Regex.Replace(raw, @"\s+", " ").Trim();
                if (raw.Length > 160)
                    raw = raw[..160].TrimEnd() + "...";
                if (raw.Length == 0)
                    return string.Empty;
                return provider.Length > 0 ? provider + ": " + raw : raw;
            }
            catch (JsonException)
            {
                return string.Empty;
            }
        }

        private static bool IsTransientProviderFailure(HttpStatusCode statusCode, string responseBody)
        {
            if (statusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                return true;

            return !string.IsNullOrWhiteSpace(responseBody)
                && (responseBody.Contains("Provider returned error", StringComparison.OrdinalIgnoreCase)
                    || responseBody.Contains("no healthy upstream", StringComparison.OrdinalIgnoreCase)
                    || responseBody.Contains("temporarily unavailable", StringComparison.OrdinalIgnoreCase));
        }

        // Free-tier providers blip together: the whole fallback chain can 429/503 inside one second
        // (observed: Gemma rate-limited while both Nemotron routes were "temporarily overloaded"),
        // which killed tool-loop turns midway. Allow ONE delayed restart of the chain per request;
        // the marker in attemptedModelIds survives the reset so the restart can never recur.
        private const string FallbackChainRestartMarker = "\u0000fallback-chain-restarted";
        private static readonly TimeSpan FallbackChainRestartDelay = TimeSpan.FromSeconds(6);

        private async Task<bool> TryBeginFallbackChainRestartAsync(
            OpenRouterModelProfile failedProfile,
            ISet<string> attemptedModelIds,
            string reason,
            CancellationToken cancellationToken)
        {
            if (failedProfile.IsCustomEndpoint || failedProfile.IsManagedEndpoint || attemptedModelIds.Contains(FallbackChainRestartMarker))
                return false;

            attemptedModelIds.Clear();
            attemptedModelIds.Add(FallbackChainRestartMarker);
            await BackendLogService.LogEventAsync(
                "OpenRouterFallbackChainRestart",
                $"LastModel:{failedProfile.AliasLabel}\nReason:{reason}\nDelaySeconds:{FallbackChainRestartDelay.TotalSeconds:F0}");
            await Task.Delay(FallbackChainRestartDelay, cancellationToken);
            return true;
        }

        private string GetFallbackModelId(string currentModelId, ISet<string> attemptedModelIds)
        {
            // Each alias maps to a distinct free model. Cascading on a rate-limit/transient failure
            // preserves availability while keeping the user's selected model as the first attempt.
            IEnumerable<OpenRouterModelProfile> fallbackSequence = currentModelId switch
            {
                Edios15ModelId =>
                    [FindModelProfile(Hepha25CoderModelId), FindModelProfile(DeepSeekV4F1017ModelId), FindModelProfile(WorkplaceCouncilDefaultModelId)],
                Hepha25CoderModelId =>
                    [FindModelProfile(Edios15ModelId), FindModelProfile(DeepSeekV4F1017ModelId), FindModelProfile(WorkplaceCouncilDefaultModelId)],
                DeepSeekV4F1017ModelId =>
                    [FindModelProfile(Hepha25CoderModelId), FindModelProfile(Edios15ModelId), FindModelProfile(WorkplaceCouncilDefaultModelId)],
                // The Workplace runs on its one model only; it never silently becomes another.
                WorkplaceCouncilDefaultModelId => [],
                // The custom endpoint is a single self-hosted model with no OpenRouter alternates --
                // a transient failure should fail cleanly, never silently cross over to a real
                // OpenRouter model (which could fire with a missing/invalid OpenRouter key).
                CustomEndpointModelId => [],
                AxiomManagedModelId => [],
                _ => AllKnownModelProfiles
            };

            foreach (OpenRouterModelProfile candidate in fallbackSequence)
            {
                if (candidate == null)
                    continue;
                if (string.Equals(candidate.AliasId, currentModelId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (attemptedModelIds?.Contains(candidate.AliasId) == true)
                    continue;
                if (!IsSelectableModelAvailable(candidate.AliasId))
                    continue;

                return candidate.AliasId;
            }

            return string.Empty;
        }

        private async Task<(HttpStatusCode StatusCode, string ResponseBody)> ProbeModelAvailabilityAsync(string effectiveModelId, CancellationToken cancellationToken)
        {
            for (int retryAttempt = 0; ; retryAttempt++)
            {
                using var request = BuildChatRequest(
                    BuildConversation(new List<OpenRouterMessage>(), "Reply with OK."),
                    "You are validating model connectivity. Reply with OK.",
                    effectiveModelId,
                    false,
                    0.1,
                    0.8,
                    8,
                    null);

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                string responseBody = await ReadBodyWithTimeoutAsync(response, cancellationToken);
                if (response.StatusCode == HttpStatusCode.OK)
                    return (response.StatusCode, responseBody);

                bool shouldRetry = (response.StatusCode == HttpStatusCode.TooManyRequests || IsTransientProviderFailure(response.StatusCode, responseBody))
                    && retryAttempt < TransientOpenRouterRetryLimit;
                if (!shouldRetry)
                    return (response.StatusCode, responseBody);

                TimeSpan retryDelay = GetRetryDelay(response, responseBody, retryAttempt);
                await BackendLogService.LogEventAsync("OpenRouterTransientRetry", $"Model:{effectiveModelId}\nStatus:{(int)response.StatusCode} ({response.StatusCode})\nRetryInSeconds:{retryDelay.TotalSeconds:F1}\nAttempt:{retryAttempt + 1}");
                await Task.Delay(retryDelay, cancellationToken);
            }
        }

        // Hard cap on any in-place retry wait. Free-tier 429s report retry_after of 30s, but blocking
        // a chat for 30s is unacceptable — we'd rather fall back to a different working model fast.
        private static readonly TimeSpan MaxInPlaceRetryDelay = TimeSpan.FromSeconds(4);

        private static bool IsServerTransientStatus(HttpStatusCode statusCode)
            => statusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

        private static TimeSpan GetRetryDelay(HttpResponseMessage response, string responseBody, int retryAttempt)
        {
            TimeSpan delay = TimeSpan.FromSeconds(Math.Min(8, 2 + (retryAttempt * 2)));

            if (response?.Headers?.RetryAfter?.Delta is TimeSpan retryAfterDelta && retryAfterDelta > TimeSpan.Zero)
                delay = retryAfterDelta;
            else if (response?.Headers?.RetryAfter?.Date is DateTimeOffset retryAfterDate
                && retryAfterDate - DateTimeOffset.UtcNow is TimeSpan untilRetry && untilRetry > TimeSpan.Zero)
                delay = untilRetry;
            else
            {
                Match retryAfterMatch = RetryAfterSecondsRegex.Match(responseBody ?? string.Empty);
                if (retryAfterMatch.Success && int.TryParse(retryAfterMatch.Groups["value"].Value, out int retryAfterSeconds) && retryAfterSeconds > 0)
                    delay = TimeSpan.FromSeconds(retryAfterSeconds);
            }

            if (delay > MaxInPlaceRetryDelay)
                delay = MaxInPlaceRetryDelay;
            // Jitter keeps parallel retries (chat + workplace) from landing on the provider together.
            return TimeSpan.FromMilliseconds(delay.TotalMilliseconds * (0.8 + Random.Shared.NextDouble() * 0.2));
        }

        // Uncapped retry-delay extraction (seconds) for the rate-limit exception. The caller decides
        // how long it is willing to wait; here we just surface what the provider asked for.
        private static int ParseRetryAfterSeconds(HttpResponseMessage? response, string? responseBody)
        {
            if (response?.Headers?.RetryAfter?.Delta is TimeSpan retryAfterDelta && retryAfterDelta > TimeSpan.Zero)
                return (int)Math.Ceiling(retryAfterDelta.TotalSeconds);

            if (response?.Headers?.RetryAfter?.Date is DateTimeOffset retryAfterDate
                && retryAfterDate - DateTimeOffset.UtcNow is TimeSpan untilRetry && untilRetry > TimeSpan.Zero)
                return (int)Math.Ceiling(untilRetry.TotalSeconds);

            Match retryAfterMatch = RetryAfterSecondsRegex.Match(responseBody ?? string.Empty);
            if (retryAfterMatch.Success && int.TryParse(retryAfterMatch.Groups["value"].Value, out int retryAfterSeconds) && retryAfterSeconds > 0)
                return retryAfterSeconds;

            return 0;
        }

        private string ResolveRequestedModelId(OpenRouterModelProfile profile)
        {
            if (profile.IsManagedEndpoint || profile.IsCustomEndpoint)
                return profile.PrimaryApiModelId;
            return ResolveAvailableApiModelId(profile) ?? profile.PrimaryApiModelId;
        }

        private OpenRouterModelProfile ResolveRequestedModelProfile(string modelId)
        {
            string normalized = NormalizeModelId(modelId);
            // Always honour the caller's selection — silent model switching causes wrong-model routing.
            // Fallback after an actual request failure is handled by the retry/fallback loop.
            return FindModelProfile(normalized) ?? SupportedModelProfiles[0];
        }

        private bool IsProfileAvailable(OpenRouterModelProfile profile)
        {
            return ResolveAvailableApiModelId(profile) != null;
        }

        private string ResolveAvailableApiModelId(OpenRouterModelProfile profile)
        {
            if (profile == null)
                return null;

            foreach (string apiModelId in profile.AllApiModelIds)
            {
                if (_availableModels.Any(m => string.Equals(m.Id, apiModelId, StringComparison.OrdinalIgnoreCase)))
                    return apiModelId;
            }

            if (string.Equals(profile.AliasId, DeepSeekV4F1017ModelId, StringComparison.OrdinalIgnoreCase))
            {
                (string Id, string Label, bool IsFree) namedMatch = _availableModels.FirstOrDefault(m =>
                    string.Equals(m.Label, DeepSeekV4F1017OpenRouterDisplayName, StringComparison.OrdinalIgnoreCase)
                    || m.Label.StartsWith(DeepSeekV4F1017OpenRouterDisplayName, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(namedMatch.Id))
                    return namedMatch.Id;
            }

            return null;
        }

        private OpenRouterModelProfile FindModelProfile(string modelId)
        {
            string normalized = (modelId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(normalized))
                return SupportedModelProfiles[0];

            // Migrate persisted selections from the retired aliases/API IDs without leaving users
            // on an unknown model after upgrading Axiom.
            if (string.Equals(normalized, LegacyEidos1ModelId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, LegacyEidos1ApiModelId, StringComparison.OrdinalIgnoreCase))
            {
                normalized = Edios15ModelId;
            }
            else if (string.Equals(normalized, LegacyHepha1ModelId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, LegacyHepha1ApiModelId, StringComparison.OrdinalIgnoreCase))
            {
                normalized = Hepha25CoderModelId;
            }
            else if (string.Equals(normalized, DeepSeekV4F1017OpenRouterDisplayName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, DeepSeekV4F1017ModelLabel, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, LegacyDeepSeekV4F1017ModelLabel, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, LegacyThrenody10ModelId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, LegacyThrenody10ModelLabel, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, LegacyThrenody10OpenRouterDisplayName, StringComparison.OrdinalIgnoreCase))
            {
                normalized = DeepSeekV4F1017ModelId;
            }

            if (string.Equals(normalized, AxiomManagedModelId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, AxiomManagedModelLabel, StringComparison.OrdinalIgnoreCase)
                || (HasValidManagedEndpoint
                    && !string.Equals(_customEndpointModelId, AxiomSubscriptionModel, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(normalized, AxiomSubscriptionModel, StringComparison.OrdinalIgnoreCase)))
            {
                return new OpenRouterModelProfile(
                    AliasId: AxiomManagedModelId,
                    AliasLabel: AxiomManagedModelLabel,
                    PrimaryApiModelId: AxiomSubscriptionModel,
                    AlternativeApiModelIds: [],
                    IsCodeSpecialized: true,
                    ApproximateContextWindowTokens: 1_048_576,
                    DefaultMaxCompletionTokens: 16384,
                    IsCustomEndpoint: false,
                    KnownImageInput: true,
                    IsManagedEndpoint: true);
            }

            if (string.Equals(normalized, CustomEndpointModelId, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(_customEndpointModelId)
                    && string.Equals(normalized, _customEndpointModelId, StringComparison.OrdinalIgnoreCase)))
            {
                // Built on demand from runtime settings, not a static array entry -- the base URL,
                // model, and key can change at any time via Settings, unlike the fixed OpenRouter
                // aliases below.
                return new OpenRouterModelProfile(
                    AliasId: CustomEndpointModelId,
                    AliasLabel: AgentCardLabels.HybridModelDisplayName(_customEndpointModelId),
                    PrimaryApiModelId: _customEndpointModelId,
                    AlternativeApiModelIds: [],
                    IsCodeSpecialized: true,
                    ApproximateContextWindowTokens: CustomEndpointResolvedContextWindowTokens,
                    DefaultMaxCompletionTokens: CustomEndpointDefaultMaxCompletionTokens,
                    IsCustomEndpoint: true);
            }

            // A name of a profile first: Hepha 2.5 Coder and Workplace's default share an API model
            // (Nemotron 3.5 Super VL), so a lookup by API id must not shadow either profile's name.
            return AllKnownModelProfiles.FirstOrDefault(profile =>
                    string.Equals(profile.AliasId, normalized, StringComparison.OrdinalIgnoreCase))
                ?? AllKnownModelProfiles.FirstOrDefault(profile =>
                    profile.AllApiModelIds.Any(apiModelId => string.Equals(apiModelId, normalized, StringComparison.OrdinalIgnoreCase)));
        }

        private static IEnumerable<OpenRouterModelProfile> AllKnownModelProfiles => SupportedModelProfiles.Concat(WorkplaceOnlyModelProfiles);

        private static double ResolveTemperature(OpenRouterModelProfile profile, bool isCodingRequest, bool isPythonRequest)
        {
            if (string.Equals(profile?.AliasId, Edios15ModelId, StringComparison.OrdinalIgnoreCase))
                return isCodingRequest ? (isPythonRequest ? 0.08 : 0.14) : 0.4;

            if (string.Equals(profile?.AliasId, Hepha25CoderModelId, StringComparison.OrdinalIgnoreCase))
                return isCodingRequest ? (isPythonRequest ? 0.06 : 0.1) : 0.2;

            if (string.Equals(profile?.AliasId, DeepSeekV4F1017ModelId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(profile?.AliasId, AxiomManagedModelId, StringComparison.OrdinalIgnoreCase))
                return isCodingRequest ? (isPythonRequest ? 0.06 : 0.1) : 0.25;

            if (profile?.IsCodeSpecialized == true)
                return isCodingRequest ? (isPythonRequest ? 0.08 : 0.12) : 0.2;

            return isCodingRequest ? (isPythonRequest ? 0.1 : 0.16) : 0.55;
        }

        private static double ResolveTopP(OpenRouterModelProfile profile, bool isCodingRequest)
        {
            if (string.Equals(profile?.AliasId, Edios15ModelId, StringComparison.OrdinalIgnoreCase))
                return isCodingRequest ? 0.78 : 0.88;

            if (string.Equals(profile?.AliasId, Hepha25CoderModelId, StringComparison.OrdinalIgnoreCase))
                return isCodingRequest ? 0.7 : 0.82;

            if (string.Equals(profile?.AliasId, DeepSeekV4F1017ModelId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(profile?.AliasId, AxiomManagedModelId, StringComparison.OrdinalIgnoreCase))
                return isCodingRequest ? 0.75 : 0.85;

            if (profile?.IsCodeSpecialized == true)
                return isCodingRequest ? 0.72 : 0.82;

            return isCodingRequest ? 0.8 : 0.9;
        }

        private static string Truncate(string value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            string trimmed = value.Trim();
            return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
        }

        private bool DetectCodingRequest(string userMessage)
        {
            if (string.IsNullOrWhiteSpace(userMessage))
                return false;

            return CodingRequestSignals.Any(signal => userMessage.Contains(signal, StringComparison.OrdinalIgnoreCase));
        }

        private bool DetectPythonRequest(string userMessage)
        {
            if (string.IsNullOrWhiteSpace(userMessage))
                return false;

            return PythonRequestSignals.Any(signal => userMessage.Contains(signal, StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizeRole(string role)
        {
            if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase)
                || string.Equals(role, "model", StringComparison.OrdinalIgnoreCase))
                return "assistant";

            if (string.Equals(role, "system", StringComparison.OrdinalIgnoreCase))
                return "system";

            if (string.Equals(role, "tool", StringComparison.OrdinalIgnoreCase))
                return "tool";

            return "user";
        }

        private string NormalizeModelId(string modelId)
        {
            string normalized = (modelId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(normalized))
                return DefaultModelId;

            OpenRouterModelProfile profile = FindModelProfile(normalized);
            return profile?.AliasId ?? DefaultModelId;
        }
    }
}
