using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;

namespace Malx_AI
{
    public class ChatMessage : INotifyPropertyChanged
    {
        private static readonly Regex FencedCodeBlockRegex = new(@"```(?<language>[^\r\n`]*)\r?\n?(?<code>[\s\S]*?)```", RegexOptions.Compiled);
        private static readonly Regex ExcessiveBlankLinesRegex = new(@"(?:\r?\n){3,}", RegexOptions.Compiled);
        private static readonly string[] MathFenceLanguages = ["latex", "tex", "math", "katex"];
        private const int StreamingRevealIntervalMs = 18;

        public Guid Id { get; set; } = Guid.NewGuid();
        public int CloudPromptTokens { get; set; }
        public int CloudCompletionTokens { get; set; }
        public int CloudTotalTokens { get; set; }
        private string _content;
        private string _formattedContent;
        private string _displayFormattedContent;
        private string _thinkingContent = "";
        private string _formattedThinkingContent = "";
        private string _thinkingHeaderText = "Thinking";
        private bool _isThinkingExpanded;
        private bool _isThinkingInProgress;
        private DateTime? _thinkingStartedUtc;
        private TimeSpan? _thinkingElapsed;
        private bool _isStreaming;
        private bool _preferPlainTextRendering;
        private bool _isCodeBlockCollapsed;
        private bool _isSearchMatch;
        private string _streamingDisplayTarget = string.Empty;
        private string _canvasReplyText = string.Empty;
        private IReadOnlyList<string> _attachedImageSources = Array.Empty<string>();
        private IReadOnlyList<ImageSource>? _attachedImagesCache;
        private System.Windows.Threading.DispatcherTimer? _streamingRevealTimer;

        public ObservableCollection<ChatMessageCodeBlock> CodeBlocks { get; } = new();

        public IReadOnlyList<string> AttachedImageSources
        {
            get => _attachedImageSources;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => AttachedImageSources = value))
                    return;
                _attachedImageSources = value ?? Array.Empty<string>();
                _attachedImagesCache = null;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AttachedImages));
                OnPropertyChanged(nameof(HasAttachedImages));
            }
        }

        public IReadOnlyList<ImageSource> AttachedImages =>
            _attachedImagesCache ??= WorkplaceChatMessage.LoadImageSources(_attachedImageSources);

        public bool HasAttachedImages => AttachedImages.Count > 0;

        public string Role { get; set; } // "user", "assistant", or "system"

        public string Content
        {
            get => _content;
            set
            {
                StopStreamingReveal();
                SetContentCore(value, preserveFormatting: false, notifyRichRendering: true);
            }
        }

        public bool IsStreaming
        {
            get => _isStreaming;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => IsStreaming = value))
                    return;

                if (_isStreaming != value)
                {
                    _isStreaming = value;
                    if (!value)
                    {
                        _liveStatus = string.Empty;
                        // A reply that ends while still "thinking" (reasoning only) settles here.
                        if (_isThinkingInProgress)
                            RecordThinkingElapsed();
                    }
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ShouldShowGenerationStatus));
                    OnPropertyChanged(nameof(GenerationStatusText));
                    NotifyThinkingTraceChanged();
                }
            }
        }

        public bool PreferPlainTextRendering
        {
            get => _preferPlainTextRendering;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => PreferPlainTextRendering = value))
                    return;

                if (_preferPlainTextRendering != value)
                {
                    _preferPlainTextRendering = value;
                    OnPropertyChanged();
                }
            }
        }

        public DateTime Timestamp { get; set; }

        // Notifies: the label is set again when the reply finishes, to name the model that
        // actually answered (a stand-in when the chosen one was busy).
        private string _modelLabel = "";
        public string ModelLabel
        {
            get => _modelLabel;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => ModelLabel = value))
                    return;

                // Old chats saved retired model names; show the current one.
                string normalized = OpenRouterChatService.MigrateLegacyModelLabel(value);
                if (_modelLabel != normalized)
                {
                    _modelLabel = normalized;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>
        /// Set when this reply's deliverable was rendered into Project Canvas: the conversational
        /// text the bubble shows instead of the artifact source. <see cref="Content"/> keeps the
        /// full response so conversation history (and follow-up edits) still see the artifact.
        /// </summary>
        public string CanvasReplyText
        {
            get => _canvasReplyText;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => CanvasReplyText = value))
                    return;

                string normalized = value ?? string.Empty;
                if (_canvasReplyText == normalized)
                    return;

                _canvasReplyText = normalized;
                if (!_isStreaming)
                    UpdateCodeBlockPresentation(PresentationContent);
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasCanvasArtifact));
                OnPropertyChanged(nameof(RichRenderContent));
                OnPropertyChanged(nameof(SupportsRichRendering));
            }
        }

        public bool HasCanvasArtifact => !string.IsNullOrWhiteSpace(_canvasReplyText);

        /// <summary>
        /// True while this reply is being generated for Project Canvas. Streaming then shows the
        /// model's lead-in and a progress line instead of raw artifact source scrolling by.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsCanvasDeliveryTurn { get; set; }

        internal const string CanvasStreamingProgressText = "_Building it in Project Canvas..._";

        private string PresentationContent => HasCanvasArtifact ? _canvasReplyText : _content;

        public string ThinkingContent
        {
            get => _thinkingContent;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => ThinkingContent = value))
                    return;

                if (_thinkingContent != value)
                {
                    _thinkingContent = value ?? string.Empty;
                    _formattedThinkingContent = MarkdownParser.ToDisplayText(_thinkingContent);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(FormattedThinkingContent));
                    OnPropertyChanged(nameof(RichThinkingContent));
                    OnPropertyChanged(nameof(HasThinkingContent));
                    OnPropertyChanged(nameof(ShouldShowThinkingHeader));
                    OnPropertyChanged(nameof(SupportsRichThinkingRendering));
                    NotifyThinkingTraceChanged();
                }
            }
        }

        public bool IsThinkingExpanded
        {
            get => _isThinkingExpanded;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => IsThinkingExpanded = value))
                    return;

                if (_isThinkingExpanded != value)
                {
                    _isThinkingExpanded = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsThinkingInProgress
        {
            get => _isThinkingInProgress;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => IsThinkingInProgress = value))
                    return;

                if (_isThinkingInProgress != value)
                {
                    _isThinkingInProgress = value;
                    if (value)
                        _thinkingStartedUtc ??= DateTime.UtcNow;
                    else
                        RecordThinkingElapsed();
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ShouldShowThinkingHeader));
                    OnPropertyChanged(nameof(GenerationStatusText));
                    NotifyThinkingTraceChanged();
                }
            }
        }

        /// <summary>
        /// How long this reply spent thinking (from the first "thinking" state to the first
        /// visible answer, or the end of the reply). In memory only; null for restored history.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public TimeSpan? ThinkingElapsed => _thinkingElapsed;

        /// <summary>The reasoning trace shimmers its active label while this is true.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsThinkingTraceWorking => _isThinkingInProgress && _isStreaming;

        /// <summary>The reasoning trace shows while the reply is thinking, and afterwards when it has reasoning.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool ShouldShowThinkingTrace => HasThinkingContent || IsThinkingTraceWorking;

        /// <summary>The trace's settled header, e.g. "Thought for 4 seconds".</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string ThinkingTraceSettledLabel => Malx_AI.Controls.ThinkingTraceModel.SettledReasoningLabel(
            _thinkingElapsed,
            string.IsNullOrWhiteSpace(_thinkingHeaderText) ? null : _thinkingHeaderText);

        private void RecordThinkingElapsed()
        {
            if (_thinkingStartedUtc is DateTime started)
                _thinkingElapsed = DateTime.UtcNow - started;
        }

        private void NotifyThinkingTraceChanged()
        {
            OnPropertyChanged(nameof(IsThinkingTraceWorking));
            OnPropertyChanged(nameof(ShouldShowThinkingTrace));
            OnPropertyChanged(nameof(ThinkingTraceSettledLabel));
            OnPropertyChanged(nameof(ThinkingHeaderText));
        }

        public bool IsSearchMatch
        {
            get => _isSearchMatch;
            set
            {
                if (_isSearchMatch == value)
                    return;
                _isSearchMatch = value;
                OnPropertyChanged();
            }
        }

        public bool HasThinkingContent => !string.IsNullOrWhiteSpace(_thinkingContent);
        public bool ShouldShowThinkingHeader => HasThinkingContent;
        public bool ShouldShowGenerationStatus => string.Equals(Role, "assistant", StringComparison.OrdinalIgnoreCase) && IsStreaming;
        public string GenerationStatusText => !string.IsNullOrWhiteSpace(_liveStatus)
            ? _liveStatus
            : IsThinkingInProgress || !HasDisplayContent ? "Thinking" : "Generating";

        private string _liveStatus = string.Empty;

        /// <summary>
        /// The model's own "doing now" sentence while it works through tools (AgentNarration);
        /// shown in place of the plain Thinking/Generating line until the answer arrives.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string LiveStatus
        {
            get => _liveStatus;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => LiveStatus = value))
                    return;

                string normalized = value ?? string.Empty;
                if (_liveStatus == normalized)
                    return;
                _liveStatus = normalized;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GenerationStatusText));
            }
        }

        public string ThinkingHeaderText
        {
            // Once this reply's thinking time is known, a placeholder header ("Thinking",
            // "View reasoning") reads back as "Thought for N seconds", so the saved history keeps
            // the real time without any change to the saved shape.
            get => _thinkingElapsed is TimeSpan elapsed
                   && !_isThinkingInProgress
                   && HasThinkingContent
                   && Malx_AI.Controls.ThinkingTraceModel.IsGenericReasoningHeader(_thinkingHeaderText)
                ? Malx_AI.Controls.ThinkingTraceModel.FormatThoughtFor(elapsed)
                : string.IsNullOrWhiteSpace(_thinkingHeaderText) ? "Thinking" : _thinkingHeaderText;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => ThinkingHeaderText = value))
                    return;

                string normalized = string.IsNullOrWhiteSpace(value) ? "Thinking" : value;
                if (_thinkingHeaderText != normalized)
                {
                    _thinkingHeaderText = normalized;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ThinkingTraceSettledLabel));
                }
            }
        }

        public string FormattedThinkingContent
        {
            get => _formattedThinkingContent;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => FormattedThinkingContent = value))
                    return;

                if (_formattedThinkingContent != value)
                {
                    _formattedThinkingContent = value;
                    OnPropertyChanged();
                }
            }
        }

        public string DisplayFormattedContent
        {
            get => _displayFormattedContent;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => DisplayFormattedContent = value))
                    return;

                if (_displayFormattedContent != value)
                {
                    _displayFormattedContent = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasDisplayContent));
                    OnPropertyChanged(nameof(GenerationStatusText));
                }
            }
        }

        public bool HasDisplayContent => !string.IsNullOrWhiteSpace(_displayFormattedContent);

        public string RichRenderContent => NormalizeMathCodeFences(ApplyPersonaPresentation(PresentationContent));

        public string RichThinkingContent => NormalizeMathCodeFences(_thinkingContent);

        public bool HasCodeBlocks => CodeBlocks.Count > 0;

        public bool IsCodeBlockCollapsed
        {
            get => _isCodeBlockCollapsed;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => IsCodeBlockCollapsed = value))
                    return;

                if (_isCodeBlockCollapsed != value)
                {
                    _isCodeBlockCollapsed = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CodeBlockToggleText));
                }
            }
        }

        public string CodeBlockToggleText => _isCodeBlockCollapsed ? "Show" : "Hide";

        public string CodeBlockHeaderText => CodeBlocks.Count == 1 ? "Code" : $"Code ({CodeBlocks.Count})";

        public bool SupportsRichThinkingRendering => MessageHtmlRenderer.NeedsHtmlRendering(RichThinkingContent);

        public bool IsPinned { get; set; }
        public MessageImportance Importance { get; set; } = MessageImportance.Low;
        public bool IsCompactionProtected { get; set; }
        public bool IsCompactionMarker { get; set; }
        public List<CompactionSummaryEntry>? CompactionSummaries { get; set; }

        public string FormattedContent
        {
            get => _formattedContent;
            set
            {
                if (InvokeOnUiThreadIfRequired(() => FormattedContent = value))
                    return;

                if (_formattedContent != value)
                {
                    _formattedContent = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool SupportsRichRendering => MessageHtmlRenderer.NeedsHtmlRendering(RichRenderContent);

        public event PropertyChangedEventHandler PropertyChanged;

        public ChatMessage(string role, string content)
        {
            Role = role;
            _content = content;
            _formattedContent = MarkdownParser.ToDisplayText(content);
            _displayFormattedContent = _formattedContent;
            AdoptRawHtmlDocumentAsCanvasReply(content);
            UpdateCodeBlockPresentation(PresentationContent);
            Timestamp = DateTime.Now;
        }

        public void SetStreamingContent(string? content)
        {
            if (IsCanvasDeliveryTurn)
                content = ArtifactRenderService.BuildCanvasStreamingPreview(content, CanvasStreamingProgressText);
            SetContentCore(content, preserveFormatting: true, notifyRichRendering: false, smoothStreaming: true);
        }

        public void FinalizeStreamingContent(string? content)
        {
            StopStreamingReveal();
            SetContentCore(content, preserveFormatting: false, notifyRichRendering: true);
        }

        private void SetContentCore(string? value, bool preserveFormatting, bool notifyRichRendering, bool smoothStreaming = false)
        {
            if (InvokeOnUiThreadIfRequired(() => SetContentCore(value, preserveFormatting, notifyRichRendering, smoothStreaming)))
                return;

            string normalized = value ?? string.Empty;
            bool contentChanged = _content != normalized;
            if (!contentChanged && !smoothStreaming && preserveFormatting)
                return;

            _content = normalized;
            _formattedContent = preserveFormatting
                ? normalized
                : MarkdownParser.ToDisplayText(normalized);
            if (preserveFormatting)
            {
                ReplaceCodeBlocks([]);
                if (smoothStreaming)
                    SetStreamingDisplayTarget(normalized);
                else
                    DisplayFormattedContent = normalized;
            }
            else
            {
                // A new reply body invalidates a canvas reply derived from the old one.
                if (contentChanged && _canvasReplyText.Length > 0)
                {
                    _canvasReplyText = string.Empty;
                    OnPropertyChanged(nameof(CanvasReplyText));
                    OnPropertyChanged(nameof(HasCanvasArtifact));
                }

                AdoptRawHtmlDocumentAsCanvasReply(normalized);
                UpdateCodeBlockPresentation(HasCanvasArtifact ? _canvasReplyText : normalized);
            }

            if (contentChanged)
            {
                OnPropertyChanged(nameof(Content));
                OnPropertyChanged(nameof(FormattedContent));
                OnPropertyChanged(nameof(RichRenderContent));
                if (notifyRichRendering)
                    OnPropertyChanged(nameof(SupportsRichRendering));
            }
        }

        /// <summary>
        /// A finished assistant reply that is a raw (unfenced) HTML document is a rendered
        /// deliverable, whatever model, mode, or Skill produced it — including chats saved before
        /// canvas replies existed. Show a conversational reply instead of rendering the page
        /// inside the bubble; the source stays in <see cref="Content"/> for Open in Canvas.
        /// </summary>
        private void AdoptRawHtmlDocumentAsCanvasReply(string? content)
        {
            if (HasCanvasArtifact || !string.Equals(Role, "assistant", StringComparison.OrdinalIgnoreCase))
                return;

            string reply = ArtifactRenderService.BuildCanvasReplyForRawHtmlDocument(content);
            if (reply.Length == 0)
                return;

            _canvasReplyText = reply;
            OnPropertyChanged(nameof(CanvasReplyText));
            OnPropertyChanged(nameof(HasCanvasArtifact));
            OnPropertyChanged(nameof(SupportsRichRendering));
        }

        private void SetStreamingDisplayTarget(string target)
        {
            _streamingDisplayTarget = target ?? string.Empty;

            if (string.IsNullOrEmpty(_streamingDisplayTarget))
            {
                StopStreamingReveal();
                DisplayFormattedContent = string.Empty;
                return;
            }

            if (!_streamingDisplayTarget.StartsWith(_displayFormattedContent ?? string.Empty, StringComparison.Ordinal))
                DisplayFormattedContent = string.Empty;

            EnsureStreamingRevealTimer();
            RevealStreamingTextStep();
        }

        private void EnsureStreamingRevealTimer()
        {
            if (_streamingRevealTimer == null)
            {
                _streamingRevealTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(StreamingRevealIntervalMs)
                };
                _streamingRevealTimer.Tick += (_, _) => RevealStreamingTextStep();
            }

            if (!_streamingRevealTimer.IsEnabled)
                _streamingRevealTimer.Start();
        }

        private void RevealStreamingTextStep()
        {
            int currentLength = _displayFormattedContent?.Length ?? 0;
            int targetLength = _streamingDisplayTarget.Length;

            if (currentLength >= targetLength)
            {
                _streamingRevealTimer?.Stop();
                return;
            }

            int remaining = targetLength - currentLength;
            int chunkSize = CalculateStreamingRevealChunkSize(remaining);
            int nextLength = Math.Min(targetLength, currentLength + chunkSize);
            DisplayFormattedContent = _streamingDisplayTarget.Substring(0, nextLength);

            if (nextLength >= targetLength)
                _streamingRevealTimer?.Stop();
        }

        private static int CalculateStreamingRevealChunkSize(int remaining)
        {
            if (remaining > 600) return 96;
            if (remaining > 240) return 56;
            if (remaining > 80) return 28;
            if (remaining > 24) return 12;
            return 4;
        }

        private void StopStreamingReveal()
        {
            if (InvokeOnUiThreadIfRequired(StopStreamingReveal))
                return;

            _streamingRevealTimer?.Stop();
            _streamingDisplayTarget = string.Empty;
        }

        private void UpdateCodeBlockPresentation(string content)
        {
            var codeBlocks = new List<ChatMessageCodeBlock>();
            foreach (Match match in FencedCodeBlockRegex.Matches(content ?? string.Empty))
            {
                string language = match.Groups["language"].Value.Trim();
                if (IsMathFenceLanguage(language))
                    continue;

                string code = match.Groups["code"].Value.Replace("\r\n", "\n").TrimEnd();
                if (string.IsNullOrWhiteSpace(code))
                    continue;

                codeBlocks.Add(new ChatMessageCodeBlock(language, code));
            }

            ReplaceCodeBlocks(codeBlocks);

            string prose = NormalizeMathCodeFences(FencedCodeBlockRegex.Replace(content ?? string.Empty, match =>
            {
                string language = match.Groups["language"].Value.Trim();
                return IsMathFenceLanguage(language)
                    ? NormalizeMathFenceContent(match.Groups["code"].Value)
                    : Environment.NewLine;
            })).Trim();
            prose = ExcessiveBlankLinesRegex.Replace(prose, Environment.NewLine + Environment.NewLine).Trim();
            DisplayFormattedContent = MarkdownParser.ToDisplayText(ApplyPersonaPresentation(prose));
        }

        private string ApplyPersonaPresentation(string text) =>
            string.Equals(Role, "assistant", StringComparison.OrdinalIgnoreCase) && !HasCanvasArtifact
                ? PersonaMemoryService.Shared.Presentation.Apply(text)
                : text;

        private static string NormalizeMathCodeFences(string? content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return string.Empty;

            return FencedCodeBlockRegex.Replace(content, match =>
            {
                string language = match.Groups["language"].Value.Trim();
                return IsMathFenceLanguage(language)
                    ? NormalizeMathFenceContent(match.Groups["code"].Value)
                    : match.Value;
            });
        }

        private static bool IsMathFenceLanguage(string? language)
        {
            if (string.IsNullOrWhiteSpace(language))
                return false;

            return MathFenceLanguages.Any(candidate => string.Equals(candidate, language.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizeMathFenceContent(string code)
        {
            string normalized = (code ?? string.Empty).Replace("\r\n", "\n").Trim();
            return string.IsNullOrWhiteSpace(normalized)
                ? string.Empty
                : "$$\n" + normalized + "\n$$";
        }

        private void ReplaceCodeBlocks(IEnumerable<ChatMessageCodeBlock> codeBlocks)
        {
            if (InvokeOnUiThreadIfRequired(() => ReplaceCodeBlocks(codeBlocks)))
                return;

            CodeBlocks.Clear();
            foreach (ChatMessageCodeBlock codeBlock in codeBlocks ?? [])
                CodeBlocks.Add(codeBlock);

            if (CodeBlocks.Count == 0)
                IsCodeBlockCollapsed = false;

            OnPropertyChanged(nameof(CodeBlocks));
            OnPropertyChanged(nameof(HasCodeBlocks));
            OnPropertyChanged(nameof(CodeBlockHeaderText));
            OnPropertyChanged(nameof(CodeBlockToggleText));
        }

        private static bool InvokeOnUiThreadIfRequired(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
                return false;

            dispatcher.Invoke(action);
            return true;
        }

        protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    public sealed class ChatMessageCodeBlock
    {
        public ChatMessageCodeBlock(string language, string code)
        {
            Language = language ?? string.Empty;
            Code = code ?? string.Empty;
        }

        public string Language { get; }
        public string Code { get; }
        public bool HasLanguage => !string.IsNullOrWhiteSpace(Language);
    }

    public sealed class ChatDocumentAttachment
    {
        public string Name { get; set; } = "";
        public string Content { get; set; } = "";
        public string Kind { get; set; } = "text";
        public string MimeType { get; set; } = "";
        public string Base64Data { get; set; } = "";
        public long FileSizeBytes { get; set; }
        public DateTime ImportedAt { get; set; } = DateTime.Now;

        /// <summary>
        /// True while the attachment is staged in the input box and not yet sent. The input
        /// tray shows only pending chips, so they clear once the message is sent — but the
        /// document stays in <c>_chatDocuments</c> as conversation context so follow-up
        /// questions about it still work.
        /// </summary>
        public bool IsPending { get; set; } = true;

        public bool HasTextContent => !string.IsNullOrWhiteSpace(Content);
        public bool IsImage => string.Equals(Kind, "image", StringComparison.OrdinalIgnoreCase);
    }

    public class ChatSession : INotifyPropertyChanged
    {
        private string _name;

        public int Id { get; set; }

        public string Name
        {
            get => _name;
            set
            {
                if (_name != value)
                {
                    _name = value;
                    OnPropertyChanged();
                }
            }
        }

        public ObservableCollection<ChatMessage> Messages { get; set; }
        public List<ChatDocumentAttachment> AttachedDocuments { get; set; } = new();
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        public event PropertyChangedEventHandler PropertyChanged;

        public ChatSession(string name)
        {
            Name = name;
            Messages = new ObservableCollection<ChatMessage>();
            CreatedAt = DateTime.Now;
            UpdatedAt = DateTime.Now;
        }

        protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
