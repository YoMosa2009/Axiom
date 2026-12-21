using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Malx_AI
{
    public sealed record WorkplaceCanvasFileLink(
        string DisplayName,
        string FilePath,
        string Extension,
        string TypeBadge,
        string ActionLabel,
        string? InlineContent = null);

    /// <summary>A screenshot shown on a card: its small preview and the file or data: URL it came from.</summary>
    public sealed record ViewedImageItem(ImageSource Thumbnail, string Source);

    public sealed class WorkplaceChatMessage : INotifyPropertyChanged
    {
        private string _content = "";
        private string? _formattedContentCache;
        private WorkplaceExecutionSummary? _executionSummary;
        private IReadOnlyList<string> _attachedImagePaths = Array.Empty<string>();
        private IReadOnlyList<ImageSource>? _attachedImagesCache;
        private IReadOnlyList<string> _viewedImagePaths = Array.Empty<string>();
        private IReadOnlyList<ImageSource>? _viewedImagesCache;
        private IReadOnlyList<WorkplaceFileChange> _fileChanges = Array.Empty<WorkplaceFileChange>();
        private IReadOnlyList<WorkplaceCanvasFileLink> _canvasFiles = Array.Empty<WorkplaceCanvasFileLink>();
        private bool _fileChangesExpanded;
        private bool _canUndoFileChanges;
        private bool _isCompacting;

        public IReadOnlyList<WorkplaceCanvasFileLink> CanvasFiles
        {
            get => _canvasFiles;
            set
            {
                _canvasFiles = value ?? Array.Empty<WorkplaceCanvasFileLink>();
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasCanvasFiles));
            }
        }
        public bool HasCanvasFiles => CanvasFiles.Count > 0;

        public IReadOnlyList<WorkplaceFileChange> FileChanges
        {
            get => _fileChanges;
            set
            {
                _fileChanges = value ?? Array.Empty<WorkplaceFileChange>();
                foreach (string name in new[] { nameof(FileChanges), nameof(HasFileChanges), nameof(FileChangesTitle),
                    nameof(AddedLinesLabel), nameof(RemovedLinesLabel), nameof(FileChangesScope), nameof(VisibleFileChanges),
                    nameof(HasMoreFileChanges), nameof(MoreFileChangesLabel) }) OnPropertyChanged(name);
            }
        }
        public bool HasFileChanges => FileChanges.Count > 0;
        public string FileChangesTitle
        {
            get
            {
                int files = FileChanges.Count(c => c.Kind != "Canvas");
                return files == 0 ? "Updated canvas" : $"Edited {files} file{(files == 1 ? "" : "s")}" + (files < FileChanges.Count ? " · Canvas updated" : "");
            }
        }
        public string AddedLinesLabel => FileChanges.Any(c => c.Additions.HasValue) ? $"+{FileChanges.Sum(c => (long)(c.Additions ?? 0)):N0}" : "Not counted";
        public string RemovedLinesLabel => FileChanges.Any(c => c.Removals.HasValue) ? $"−{FileChanges.Sum(c => (long)(c.Removals ?? 0)):N0}" : "";
        public string FileChangesScope => "Recorded file-tool and applied patch edits, plus canvas updates. Shell-command changes may not be included."
            + (FileChanges.Any(c => !c.Additions.HasValue) ? " Some files could not be counted; totals cover readable text only." : "");
        public IReadOnlyList<WorkplaceFileChange> VisibleFileChanges => FileChangesExpanded ? FileChanges : FileChanges.Take(3).ToArray();
        public bool HasMoreFileChanges => FileChanges.Count > 3;
        public string MoreFileChangesLabel => FileChangesExpanded ? "Show fewer files  ⌃" : $"Show {FileChanges.Count - 3} more file{(FileChanges.Count == 4 ? "" : "s")}  ⌄";
        public bool FileChangesExpanded
        {
            get => _fileChangesExpanded;
            set { _fileChangesExpanded = value; OnPropertyChanged(nameof(VisibleFileChanges)); OnPropertyChanged(nameof(MoreFileChangesLabel)); }
        }
        public bool CanUndoFileChanges
        {
            get => _canUndoFileChanges;
            set { _canUndoFileChanges = value; OnPropertyChanged(); }
        }

        public string Role { get; init; } = "system";

        /// <summary>
        /// On a user message that started an Agent Access run: the folder of that run's undo record.
        /// Rewinding to this message undoes this run and every later one, newest first.
        /// </summary>
        public string? CheckpointRoot { get; set; }

        /// <summary>User messages can be rewound to (the conversation, and files when runs followed).</summary>
        public bool CanRewind => string.Equals(Role, "user", StringComparison.Ordinal);

        /// <summary>A "compaction" row whose compaction is still running (shimmers; the text says what is happening).</summary>
        public bool IsCompacting
        {
            get => _isCompacting;
            set { _isCompacting = value; OnPropertyChanged(); }
        }

        private string _thinkingContent = string.Empty;
        private bool _isThinkingExpanded;
        private bool _isThinkingWorking;
        private DateTime? _thinkingStartedUtc;
        private TimeSpan? _thinkingElapsed;

        /// <summary>
        /// The model's own reasoning during this run, when the provider returns it. Shown as a
        /// collapsed "Thought for …" block above the answer (the same ThinkingTrace as Normal Chat).
        /// </summary>
        public string ThinkingContent
        {
            get => _thinkingContent;
            set
            {
                _thinkingContent = value ?? string.Empty;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasThinking));
                OnPropertyChanged(nameof(ThinkingSettledLabel));
            }
        }

        public bool HasThinking => _thinkingContent.Length > 0 || _isThinkingWorking;

        public bool IsThinkingExpanded
        {
            get => _isThinkingExpanded;
            set { _isThinkingExpanded = value; OnPropertyChanged(); }
        }

        /// <summary>True from the first reasoning of a run until the run ends.</summary>
        public bool IsThinkingWorking
        {
            get => _isThinkingWorking;
            set
            {
                if (_isThinkingWorking == value)
                    return;
                _isThinkingWorking = value;
                if (!value && _thinkingStartedUtc is DateTime started)
                    _thinkingElapsed = DateTime.UtcNow - started;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasThinking));
                OnPropertyChanged(nameof(ThinkingSettledLabel));
            }
        }

        public string ThinkingSettledLabel => Malx_AI.Controls.ThinkingTraceModel.SettledReasoningLabel(_thinkingElapsed, null);

        /// <summary>The whole reasoning of a finished answer, with how long the model took.</summary>
        public void SetThinking(string reasoning, TimeSpan? elapsed)
        {
            _thinkingElapsed = elapsed;
            _isThinkingWorking = false;
            ThinkingContent = (reasoning ?? string.Empty).Trim();
            OnPropertyChanged(nameof(IsThinkingWorking));
        }

        // True after a turn's reasoning is complete: the next piece starts a new paragraph.
        private bool _thinkingTurnClosed;

        /// <summary>Adds one turn's reasoning; turns are separated by a blank line.</summary>
        public void AppendThinking(string reasoning)
        {
            string text = (reasoning ?? string.Empty).Trim();
            if (text.Length == 0)
                return;
            _thinkingStartedUtc ??= DateTime.UtcNow;
            IsThinkingWorking = true;
            ThinkingContent = _thinkingContent.Length == 0 ? text : _thinkingContent + "\n\n" + text;
            _thinkingTurnClosed = true;
        }

        /// <summary>Reasoning as it streams, so a long think shows progress instead of a bare timer.</summary>
        public void AppendThinkingLive(string delta)
        {
            if (string.IsNullOrEmpty(delta))
                return;
            _thinkingStartedUtc ??= DateTime.UtcNow;
            IsThinkingWorking = true;
            string separator = _thinkingTurnClosed && _thinkingContent.Length > 0 ? "\n\n" : string.Empty;
            _thinkingTurnClosed = false;
            ThinkingContent = _thinkingContent + separator + (separator.Length > 0 ? delta.TrimStart() : delta);
        }

        /// <summary>The turn whose reasoning streamed live has ended.</summary>
        public void CloseThinkingTurn() => _thinkingTurnClosed = true;

        /// <summary>
        /// Empties the live thinking block: an agent step's thinking has moved into its step
        /// list as a "Thinking process" row.
        /// </summary>
        public void ClearLiveThinking()
        {
            _thinkingTurnClosed = false;
            _thinkingStartedUtc = null;
            _isThinkingWorking = false;
            ThinkingContent = string.Empty;
            OnPropertyChanged(nameof(IsThinkingWorking));
        }

        /// <summary>Tool steps a Council or Single Model role took while this card was live.</summary>
        public List<string> ActivitySteps { get; } = new();

        public IReadOnlyList<string> AttachedImagePaths
        {
            get => _attachedImagePaths;
            set
            {
                _attachedImagePaths = value ?? Array.Empty<string>();
                _attachedImagesCache = null;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AttachedImages));
                OnPropertyChanged(nameof(HasAttachedImages));
            }
        }

        public IReadOnlyList<ImageSource> AttachedImages => _attachedImagesCache ??= LoadImageSources(_attachedImagePaths);

        // Transient activity only. Snapshot persistence intentionally uses AttachedImagePaths,
        // never these screenshot previews, and completion clears them before final output.
        public IReadOnlyList<string> ViewedImagePaths
        {
            get => _viewedImagePaths;
            set
            {
                _viewedImagePaths = value ?? Array.Empty<string>();
                _viewedImagesCache = null;
                OnPropertyChanged(nameof(ViewedImages));
                OnPropertyChanged(nameof(ViewedImageItems));
                OnPropertyChanged(nameof(HasViewedImages));
            }
        }
        public IReadOnlyList<ImageSource> ViewedImages => _viewedImagesCache ??= LoadImageSources(_viewedImagePaths, 160);
        public bool HasViewedImages => ViewedImages.Count > 0;

        /// <summary>The screenshots with where each came from, so a click can open the full picture.</summary>
        public IReadOnlyList<ViewedImageItem> ViewedImageItems
        {
            get
            {
                var items = new List<ViewedImageItem>();
                foreach (string source in _viewedImagePaths)
                {
                    IReadOnlyList<ImageSource> thumb = LoadImageSources([source], 160);
                    if (thumb.Count == 1)
                        items.Add(new ViewedImageItem(thumb[0], source));
                }
                return items;
            }
        }

        public bool HasAttachedImages => AttachedImages.Count > 0;

        internal static IReadOnlyList<ImageSource> LoadImageSources(IEnumerable<string>? sources, int decodePixelWidth = 320)
        {
            if (sources == null)
                return Array.Empty<ImageSource>();

            var list = new List<ImageSource>();
            foreach (string raw in sources)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                try
                {
                    if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        int comma = raw.IndexOf(',');
                        if (comma >= 0 && comma + 1 < raw.Length)
                        {
                            byte[] bytes = Convert.FromBase64String(raw[(comma + 1)..]);
                            using var ms = new MemoryStream(bytes);
                            var bmp = new BitmapImage();
                            bmp.BeginInit();
                            bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.StreamSource = ms;
                            bmp.DecodePixelWidth = decodePixelWidth;
                            bmp.EndInit();
                            bmp.Freeze();
                            list.Add(bmp);
                        }
                    }
                    else if (File.Exists(raw))
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.UriSource = new Uri(raw, UriKind.Absolute);
                        bmp.DecodePixelWidth = decodePixelWidth;
                        bmp.EndInit();
                        bmp.Freeze();
                        list.Add(bmp);
                    }
                }
                catch
                {
                    // Skip unreadable image paths gracefully.
                }
            }
            return list;
        }

        public string Content
        {
            get => _content;
            set
            {
                if (_content == value) return;
                _content = value;
                _formattedContentCache = null;
                _executionSummary = null;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FormattedContent));
                OnPropertyChanged(nameof(FormattedDocument));
                OnPropertyChanged(nameof(IsGeneratingStatus));
                OnPropertyChanged(nameof(ShowGeneratingStatusInCard));
                OnPropertyChanged(nameof(GenerationStatusText));
                OnPropertyChanged(nameof(HasExecutionSteps));
                OnPropertyChanged(nameof(ExecutionStepsLabel));
                OnPropertyChanged(nameof(ExecutionStepsDocument));
                OnPropertyChanged(nameof(ExecutionStepsView));
            }
        }

        // Cached per content change: bindings can re-read this several times per update, and
        // the markdown strip is regex work proportional to the message size.
        public string FormattedContent => _formattedContentCache ??= MarkdownParser.ToDisplayText(Content);

        // NEVER cache this document. WPF allows a FlowDocument to be hosted by exactly ONE
        // FlowDocumentScrollViewer; the council re-adds streaming cards (and "Show earlier
        // messages" re-materializes containers), so a cached instance gets claimed by a second
        // viewer and throws "Document belongs to another FlowDocumentScrollViewer already" on
        // every refresh. A fresh instance per read gives each viewer its own document. Reads
        // happen once per PropertyChanged, which is already throttled during streaming.
        private WorkplaceExecutionSummary ExecutionSummary => _executionSummary ??=
            WorkplaceExecutionSummary.Parse(Content, !string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase));
        public bool HasExecutionSteps => ExecutionSummary.Count > 0;
        public string ExecutionStepsLabel => AgentActivityRows.Summary(ExecutionStepLines);

        private IReadOnlyList<string> ExecutionStepLines => ExecutionSummary.Steps.Split('\n')
            .Select(line => line.TrimStart().StartsWith("- ", StringComparison.Ordinal) ? line.TrimStart()[2..] : line)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToList();

        /// <summary>
        /// A finished run's steps: the summary line, closed, opening to a row per step. A new
        /// control per read, for the same reason as the documents below.
        /// </summary>
        public System.Windows.UIElement? ExecutionStepsView => ExecutionSummary.Count == 0
            ? null
            : new AgentActivityView(ExecutionStepLines, AgentActivityView.DonePrefix + AgentActivityView.StableHash(ExecutionSummary.Steps), openByDefault: false);
        public FlowDocument ExecutionStepsDocument => WorkplaceMarkdownDocumentFactory.Create(
            // The steps in the expander read as muted one-liners, like the live card.
            AgentCardMarkup.Activity(ExecutionSummary.Steps.Split('\n')
                .Select(line => line.TrimStart().StartsWith("- ", StringComparison.Ordinal) ? line.TrimStart()[2..] : line)));
        public FlowDocument FormattedDocument => WorkplaceMarkdownDocumentFactory.Create(
            Role is "assistant" or "agent" or "builder"
                ? PersonaMemoryService.Shared.Presentation.Apply(ExecutionSummary.Body)
                : ExecutionSummary.Body);
        public bool IsGeneratingStatus
        {
            get
            {
                string normalized = (Content ?? string.Empty).Trim();
                return string.IsNullOrWhiteSpace(normalized)
                    || (normalized.Contains("Generating", StringComparison.OrdinalIgnoreCase) && normalized.Length <= 48);
            }
        }

        public string GenerationStatusText => Role switch
        {
            "agent" => "Agent working…",
            "builder" => "Builder working…",
            "architect" => "Architect planning…",
            "critic" or "critic-final" => "Critic checking…",
            _ => "Working…"
        };

        // Every role shows the same shimmer line while it waits for its first words. Builder and
        // Agent cards used to be excluded, which left an empty card with only a header.
        public bool ShowGeneratingStatusInCard => IsGeneratingStatus
            && !string.Equals(Role, "user", StringComparison.OrdinalIgnoreCase);

        public DateTime Timestamp { get; init; } = DateTime.Now;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        private string? _modelLabel;

        /// <summary>
        /// The model that wrote an agent card (Agent Access, @ComputerUse, Single Model). Shown
        /// in the card header in the theme accent instead of a generic green "Agent" label.
        /// </summary>
        public string? ModelLabel
        {
            get => _modelLabel;
            set
            {
                // Old chats saved retired model names; show the current one.
                _modelLabel = string.IsNullOrWhiteSpace(value) ? null : OpenRouterChatService.MigrateLegacyModelLabel(value.Trim());
                OnPropertyChanged();
                OnPropertyChanged(nameof(RoleLabel));
            }
        }

        /// <summary>Agent cards take the user's theme accent (a DynamicResource in XAML).</summary>
        public bool UsesThemeAccent => string.Equals(Role, "agent", StringComparison.Ordinal);

        public string RoleLabel => Role switch
        {
            "user" => "You",
            "agent" => ModelLabel ?? "Agent",
            "architect" => "Architect",
            "builder" => "Builder",
            "critic" => "Critic",
            "critic-final" => "Critic — Final Review",
            "error" => "Error",
            "sandbox" => "Sandbox",
            "warning" => "Warning",
            "notice" => "Notice",
            "memory" => "Memory",
            "compaction" => "Context",
            _ => "System"
        };

        public string TimestampLabel => Timestamp.ToString("HH:mm:ss");

        // Brushes are shared, frozen singletons: the old per-access `new SolidColorBrush(...)`
        // allocated a fresh brush every time a card rendered or its bindings refreshed, which is
        // constant churn while a role streams. Frozen brushes are also safely shareable across
        // the UI. Backgrounds are warm-tinted to sit naturally on the app's notebook theme
        // instead of the old cool blue-gray tints.
        private static SolidColorBrush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static readonly SolidColorBrush UserCardBrush = Frozen(0x24, 0x22, 0x1E);
        private static readonly SolidColorBrush ArchitectCardBrush = Frozen(0x1E, 0x1D, 0x26);
        private static readonly SolidColorBrush BuilderCardBrush = Frozen(0x1B, 0x21, 0x1C);
        private static readonly SolidColorBrush CriticCardBrush = Frozen(0x25, 0x20, 0x18);
        private static readonly SolidColorBrush ErrorCardBrush = Frozen(0x26, 0x1A, 0x19);
        private static readonly SolidColorBrush SandboxCardBrush = Frozen(0x19, 0x20, 0x22);
        private static readonly SolidColorBrush MemoryCardBrush = Frozen(0x20, 0x1D, 0x26);
        private static readonly SolidColorBrush SystemCardBrush = Frozen(0x21, 0x1F, 0x1D);

        private static readonly SolidColorBrush UserAccentBrush = Frozen(0xC2, 0xC0, 0xB6);
        private static readonly SolidColorBrush ArchitectAccentBrush = Frozen(0x8B, 0x8D, 0xF5);
        private static readonly SolidColorBrush BuilderAccentBrush = Frozen(0x34, 0xD1, 0x78);
        private static readonly SolidColorBrush CriticAccentBrush = Frozen(0xF5, 0xA6, 0x23);
        private static readonly SolidColorBrush ErrorAccentBrush = Frozen(0xFF, 0x5C, 0x5C);
        private static readonly SolidColorBrush SandboxAccentBrush = Frozen(0x22, 0xB8, 0xCE);
        private static readonly SolidColorBrush WarningAccentBrush = Frozen(0xF9, 0x73, 0x16);
        private static readonly SolidColorBrush MemoryAccentBrush = Frozen(0xA7, 0x8B, 0xFA);
        private static readonly SolidColorBrush SystemAccentBrush = Frozen(0x8A, 0x82, 0x79);

        public SolidColorBrush CardBackground => Role switch
        {
            "user" => UserCardBrush,
            "agent" => BuilderCardBrush,
            "architect" => ArchitectCardBrush,
            "builder" => BuilderCardBrush,
            "critic" or "critic-final" => CriticCardBrush,
            "error" => ErrorCardBrush,
            "sandbox" => SandboxCardBrush,
            "warning" => CriticCardBrush,
            "notice" => CriticCardBrush,
            "memory" => MemoryCardBrush,
            _ => SystemCardBrush
        };

        public SolidColorBrush AccentBrush => Role switch
        {
            "user" => UserAccentBrush,
            "agent" => BuilderAccentBrush,
            "architect" => ArchitectAccentBrush,
            "builder" => BuilderAccentBrush,
            "critic" or "critic-final" => CriticAccentBrush,
            "error" => ErrorAccentBrush,
            "sandbox" => SandboxAccentBrush,
            "warning" => WarningAccentBrush,
            "notice" => WarningAccentBrush,
            "memory" => MemoryAccentBrush,
            _ => SystemAccentBrush
        };
    }
}
