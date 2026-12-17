using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Data;
using System.Globalization;
using System.Collections.Specialized;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using LLama;
using LLama.Common;
using LLama.Sampling;
using LLama.Transformers;
using Malx_AI.Mcp;

namespace Malx_AI
{
    public partial class MainWindow : Window
    {
        private static readonly string EmptyChatLogoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AxiomLogo.png");
        private LLamaWeights _model;
        private InteractiveExecutor _executor;
        private LLama.ChatSession _chatSession;
        private ModelParams _activeModelParams;
        private MtmdWeights _mtmdWeights;
        private string _mmprojPath = "";
        private CancellationTokenSource _cancellationTokenSource;
        private int _tokenCount = 0;
        private string _modelName = "No Model Loaded";
        private Stopwatch _inferenceTimer = new Stopwatch();
        private string _systemPrompt = "";
        private bool _isProcessing = false;
        private ImageSource _emptyChatLogoSource;
        private double _savedLocalTemperature = 0.7;
        private double _savedLocalMinP = 0.05;
        private double _savedLocalContextLength = 8192;
        private bool _isUpdatingInferenceSettingsUi;

        private DatabaseService _database;
        private JsonChatPersistence _jsonPersistence;
        private int _chatCounter = 0;
        private Dictionary<int, string> _chatContent = new Dictionary<int, string>();
        private int _currentChatId = -1;
        private Button _activeChatButton = null;
        private readonly Dictionary<int, string> _chatNames = new();
        private readonly HashSet<int> _pinnedChatIds = new();
        private CancellationTokenSource? _chatSearchCancellation;
        private bool _isDarkMode = true;
        private HardwareProfile _detectedHardware = new HardwareProfile();
        private bool _isSettingsAnimating = false;
        // Set while SyncProcessingModeComboTo updates the Processing Mode combo programmatically,
        // so its SelectionChanged handler doesn't fire a redundant model reload.
        private bool _suppressProcessingModeComboReload = false;
        // True after a local council run released the Normal-Chat model to free VRAM/RAM; the
        // model is reloaded when the user returns to the chat view.
        private bool _chatModelReleasedForCouncil = false;
        private bool _isViewTransitionAnimating = false;
        private Action? _pendingViewSwitch;
        private bool _isSidebarAnimating = false;
        private bool _isSidebarCollapsed = false;
        private bool _isWorkplaceSidebarCollapsed = false;
        private bool _isWorkplaceTabActive = false;
        private bool _useGemma4LocalCliMode = false;
        private string _gemma4ModelPath = "";
        private readonly PersonaMemoryService _personaMemoryService = PersonaMemoryService.Shared;
        private readonly WebSearchService _webSearchService = new();
        private PersonaMemoryViewModel _personaMemoryViewModel;
        private readonly ChatWorkspaceStatePersistence _chatWorkspaceStatePersistence = new();
        private readonly SemaphoreSlim _coordinatedPersistenceGate = new(1, 1);
        private readonly SemaphoreSlim _notificationGate = new(1, 1);
        private readonly ChatAdvancedStatePersistence _chatAdvancedStatePersistence = new();
        private readonly List<ChatDocumentAttachment> _chatDocuments = new();
        private readonly DocumentRetriever _documentRetriever = new();
        private readonly ObservableCollection<PinnedMessageEntry> _pinnedMessages = new();
        private readonly List<ChatBranch> _branches = new();
        private Guid _activeBranchId = Guid.Empty;
        private readonly List<PromptTemplateEntry> _promptTemplates = new();
        private readonly List<SystemPromptPresetEntry> _systemPromptPresets = new();
        private string _nextMessageModelOverride = "";
        private readonly Dictionary<int, WorkplaceSessionSnapshot> _workplaceChats = new();
        private readonly Dictionary<int, string> _workplaceChatNames = new();
        private readonly Dictionary<int, string> _workplaceProjectFolders = new();
        private readonly Dictionary<int, DateTime> _workplaceUpdatedAt = new();
        private readonly List<string> _pinnedProjectFolders = new();
        private bool _hideEmptyProjectFolders;
        private TokenActivityViewMode _activeProfileViewMode = TokenActivityViewMode.Daily;
        private int _workplaceChatCounter = 0;
        private int _currentWorkplaceChatId = -1;
        private Button _activeWorkplaceButton = null;

        // Hexes written in code are default-palette tokens; AppTheme maps them to the active theme.
        private static SolidColorBrush BrushFromHex(string hex)
            => AppTheme.Brush(hex);

        private void LoadEmptyChatLogo()
        {
            if (_emptyChatLogoSource != null)
            {
                EmptyChatLogoImage.Source = _emptyChatLogoSource;
                return;
            }

            try
            {
                using Stream stream = File.OpenRead(EmptyChatLogoPath);
                var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                _emptyChatLogoSource = TintEmptyChatLogo(decoder.Frames[0]);
                EmptyChatLogoImage.Source = _emptyChatLogoSource;
            }
            catch (Exception ex)
            {
                EmptyChatLogoImage.Visibility = Visibility.Collapsed;
                Debug.WriteLine($"Empty chat logo load error: {ex.Message}");
            }
        }

        private static BitmapSource TintEmptyChatLogo(BitmapSource source)
        {
            var formatted = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

            int stride = formatted.PixelWidth * 4;
            byte[] pixels = new byte[formatted.PixelHeight * stride];
            formatted.CopyPixels(pixels, stride, 0);

            for (int index = 0; index < pixels.Length; index += 4)
            {
                byte alpha = pixels[index + 3];

                if (alpha == 0)
                    continue;

                // Match NotebookTextBrush (#EDE8E3) while preserving the source alpha matte.
                pixels[index] = 0xE3;
                pixels[index + 1] = 0xE8;
                pixels[index + 2] = 0xED;
            }

            var processed = BitmapSource.Create(
                formatted.PixelWidth,
                formatted.PixelHeight,
                formatted.DpiX,
                formatted.DpiY,
                PixelFormats.Bgra32,
                null,
                pixels,
                stride);

            processed.Freeze();
            return processed;
        }

        private void RefreshInferenceSettingsUi()
        {
            if (TemperatureSlider == null || TopPSlider == null || CtxSlider == null)
                return;

            _isUpdatingInferenceSettingsUi = true;
            try
            {
                if (_cloudModeActive)
                {
                    OpenRouterInferenceSettingsSnapshot snapshot = _openRouterChatService.GetInferenceSettingsSnapshot(_selectedOpenRouterModelId);

                    TemperatureSlider.Value = Math.Clamp(snapshot.Temperature, TemperatureSlider.Minimum, TemperatureSlider.Maximum);
                    TopPSlider.Value = Math.Clamp(snapshot.TopP, TopPSlider.Minimum, TopPSlider.Maximum);
                    // Cloud profiles carry Top-P; the local slider is Min-P. Say which one is shown.
                    if (TopPLabelText != null)
                        TopPLabelText.Text = "Top-P";
                    CtxSlider.Value = Math.Clamp(snapshot.ContextWindowTokens, CtxSlider.Minimum, CtxSlider.Maximum);

                    TemperatureSlider.IsEnabled = false;
                    TopPSlider.IsEnabled = false;
                    CtxSlider.IsEnabled = false;

                    if (TemperatureValueText != null)
                        TemperatureValueText.Text = snapshot.Temperature.ToString("F2", CultureInfo.InvariantCulture);
                    if (TopPValueText != null)
                        TopPValueText.Text = snapshot.TopP.ToString("F2", CultureInfo.InvariantCulture);
                    if (ContextLengthValueText != null)
                        ContextLengthValueText.Text = snapshot.ContextWindowTokens.ToString("F0", CultureInfo.InvariantCulture) + " tokens";
                    if (InferenceSettingsSourceText != null)
                        InferenceSettingsSourceText.Text = $"Cloud mode active. Showing {snapshot.ModelLabel} inference profile values for Temperature, Top-P, and Context Length.";
                }
                else
                {
                    TemperatureSlider.Value = Math.Clamp(_savedLocalTemperature, TemperatureSlider.Minimum, TemperatureSlider.Maximum);
                    TopPSlider.Value = Math.Clamp(_savedLocalMinP, TopPSlider.Minimum, TopPSlider.Maximum);
                    if (TopPLabelText != null)
                        TopPLabelText.Text = "Min-P";
                    CtxSlider.Value = Math.Clamp(_savedLocalContextLength, CtxSlider.Minimum, CtxSlider.Maximum);

                    TemperatureSlider.IsEnabled = true;
                    TopPSlider.IsEnabled = true;
                    CtxSlider.IsEnabled = true;

                    if (TemperatureValueText != null)
                        TemperatureValueText.Text = TemperatureSlider.Value.ToString("F1", CultureInfo.InvariantCulture);
                    if (TopPValueText != null)
                        TopPValueText.Text = TopPSlider.Value.ToString("F2", CultureInfo.InvariantCulture);
                    if (ContextLengthValueText != null)
                        ContextLengthValueText.Text = CtxSlider.Value.ToString("F0", CultureInfo.InvariantCulture) + " tokens";
                    if (InferenceSettingsSourceText != null)
                        InferenceSettingsSourceText.Text = "Local mode active. These controls affect the loaded on-device model.";
                }
            }
            finally
            {
                _isUpdatingInferenceSettingsUi = false;
            }
        }

        private void CacheLocalInferenceSettings()
        {
            if (_cloudModeActive || _isUpdatingInferenceSettingsUi || TemperatureSlider == null || TopPSlider == null || CtxSlider == null)
                return;

            _savedLocalTemperature = TemperatureSlider.Value;
            _savedLocalMinP = TopPSlider.Value;
            _savedLocalContextLength = CtxSlider.Value;

            if (TemperatureValueText != null)
                TemperatureValueText.Text = _savedLocalTemperature.ToString("F1", CultureInfo.InvariantCulture);
            if (TopPValueText != null)
                TopPValueText.Text = _savedLocalMinP.ToString("F2", CultureInfo.InvariantCulture);
            if (ContextLengthValueText != null)
                ContextLengthValueText.Text = _savedLocalContextLength.ToString("F0", CultureInfo.InvariantCulture) + " tokens";
        }
        private readonly RotateTransform _inlineSpinnerRotate = new();
        private readonly System.Windows.Threading.DispatcherTimer _toolActivityTimer = new();
        private DateTime _toolActivityStartedUtc;
        private string _activeToolIndicatorLabel = string.Empty;
        private bool _loadedPersistedWorkplaceChats;
        private Button? _normalThinkingToggleButton;
        private System.Windows.Controls.Primitives.ToggleButton? _normalWebSearchToggleButton;
        private Button? _localModeButton;
        private Button? _cloudModeButton;
        private Button? _axiomManagedModelButton;
        private Button? _edios15ModelButton;
        private Button? _hepha25CoderModelButton;
        private Button? _deepSeekV4F1017ModelButton;
        private Button? _hybridLocalModeButton;
        private Button? _customEndpointModelButton;
        private bool _isFetchingOpenRouterUsage;
        private double _openRouterUsageRemainingPercent;
        private readonly PythonExecutionService _pythonExecutionService = new();
        private readonly OpenRouterChatService _openRouterChatService = new();
        private readonly OpenRouterUsageRefreshThrottle _openRouterUsageRefreshThrottle = new(TimeSpan.FromSeconds(60));
        private McpConnectorService? _mcpConnectorService;
        private int _mcpMentionAtIndex = -1;
        private int _mcpMentionSelectedIndex;
        private bool _mcpMentionPopupOpen;
        private bool _isApplyingMcpMentionCompletion;
        private bool _isRefreshingMcpConnectorsUi;
        private ScrollViewer? _chatDisplayScrollViewer;
        private ChatScrollFollower? _chatScrollFollower;
        private bool _chatFollowResumePending;
        private int _coordinatedPersistenceVersion;
        private bool _cloudModeActive;
        private string _selectedOpenRouterModelId = OpenRouterChatService.DefaultModelId;
        private bool _isTestingOpenRouterKey;
        private bool _isTestingCustomEndpoint;
        private const int CloudHistoryTokenBudget = 6000;
        private const int CloudToolResultCharacterLimit = 6000;
        // Room for a whole task in one reply. At 8, tool chains ended part way and the user had to
        // ask the chat to continue; repeating calls are stopped separately.
        private const int CloudToolLoopIterationLimit = 40;
        // Replies cut off by the output limit are resumed this many times.
        private const int CloudCutOffContinuations = 4;
        private const int CloudContextNoticeThresholdPercent = 80;
        private const int CloudContextCriticalThresholdPercent = 92;
        private const string OpenRouterModelSettingKey = "openrouter_model_id";
        private const int SandboxEligibilityThreshold = 4;
        private const int ContextSelectionThresholdTokens = 1500;
        private const string AttachedDocumentHeaderLine = "ATTACHED DOCUMENT — YOU MUST READ AND USE THIS";
        private const string AttachedDocumentEndLine = "END OF DOCUMENT";
        private const string AttachedDocumentRequiredReferenceInstruction = "The user has attached one or more files. The relevant attached-file text is included below between the [[DOCUMENT CONTEXT]] markers — it is ALREADY provided to you here. Never ask the user to attach, upload, paste, or share the file: you can read it right now. Base your answer on this content.";
        private static readonly string[] ExplicitWebSearchMarkers =
        [
            "[web]", "search the web", "search online", "search for ", "look up", "lookup",
            "find online", "check online", "web search", "browse the web", "look it up",
            "google it", "bing it", "internet search"
        ];

        private static readonly string[] SandboxUnitWords =
        [
            "kilometers", "km", "meters", "miles", "kilograms", "kg", "pounds", "grams", "liters", "gallons",
            "seconds", "minutes", "hours", "degrees", "percent", "dollars", "euros", "watts", "volts", "amps",
            "newtons", "joules"
        ];

        private static readonly string[] SandboxQuantityPhrases =
        [
            "how many", "how much", "how far", "how long", "how fast", "what is the total", "what is the average",
            "what is the rate", "what is the ratio", "convert", "calculate", "compute", "solve for"
        ];

        private static readonly string[] SandboxDomainWords =
        [
            "velocity", "acceleration", "force", "mass", "momentum", "energy", "power", "voltage", "resistance",
            "frequency", "probability", "interest", "compound", "principal", "depreciation", "density", "pressure",
            "temperature", "distance", "area", "volume"
        ];

        private static readonly Regex SandboxExpressionRegex = new(@"\d+(?:\.\d+)?\s*[\+\-\*/\^]\s*\d+(?:\.\d+)?", RegexOptions.Compiled);
        private static readonly Regex SandboxPythonCodeBlockRegex = new(@"```(?:python)?\s*(?<code>[\s\S]*?)```", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SandboxNumberWithUnitRegex = new(@"(?<label>[A-Za-z][A-Za-z0-9_-]*)?\s*(?<number>-?\d+(?:\.\d+)?)\s*(?<unit>kilometers|km|meters|miles|kilograms|kg|pounds|grams|liters|gallons|seconds|minutes|hours|degrees|percent|dollars|euros|watts|volts|amps|newtons|joules)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex PythonResultLineRegex = new(@"^(?<label>[^:=]+?)\s*[:=]\s*(?<value>-?\d+(?:\.\d+)?(?:[eE][\+\-]?\d+)?(?:\s*[%A-Za-z/]+)?)$", RegexOptions.Compiled);
        private static readonly Regex PythonNameErrorRegex = new(@"NameError:\s*name\s+'(?<name>[A-Za-z_][A-Za-z0-9_]*)'\s+is\s+not\s+defined", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly string[] DynamicInputIntentPhrases =
        [
            "user inputs", "user enters", "ask the user", "prompt the user", "takes input"
        ];

        private static readonly string[] CodingIntentPhrases =
        [
            "write", "code", "script", "function", "program", "generate", "build", "create", "implement",
            "python", "javascript", "c#", "java", "html", "css", "sql", "debug", "fix this", "error", "bug"
        ];

        private static readonly string[] PythonIntentPhrases =
        [
            "python", "python 3", "main.py", "online python compiler", "python compiler", "python interpreter"
        ];

        private static readonly string[] ComplexityReasoningPhrases =
        [
            "debug", "fix this", "why does", "trace", "step by step", "explain how", "walk me through"
        ];

        private static readonly string[] ComplexityAnalysisWords =
        [
            "design", "architect", "compare", "evaluate", "analyze", "plan"
        ];

        private static readonly string[] ComplexityConditionalWords =
        [
            "if", "when", "unless", "assuming", "given that"
        ];

        private static readonly string[] ConversationalFollowUpPhrases =
        [
            "continue", "go on", "expand", "elaborate", "more on that", "what about that", "how about that",
            "based on that", "from that", "compare that", "same topic", "same subject", "tell me more"
        ];

        private static readonly HashSet<string> CappedInjectionLabels = new(StringComparer.OrdinalIgnoreCase)
        {
            "WEB SEARCH DATA",
            "PROJECT KNOWLEDGE BASE",
            "PRIOR KNOWLEDGE",
            "CALCULATOR TOOL RESULTS"
        };

        private static readonly HashSet<string> StalePrunableInjectionLabels = new(StringComparer.OrdinalIgnoreCase)
        {
            "WEB SEARCH DATA",
            "PRIOR KNOWLEDGE",
            "CALCULATOR TOOL RESULTS",
            "PYTHON RESULT"
        };

        private static readonly Regex LabeledInjectionBlockRegex = new(@"\[\[(?<label>[A-Z0-9 _-]+)\]\]\s*(?<body>[\s\S]*?)\s*\[\[END \k<label>\]\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex QwenThinkBlockStripRegex = new(@"<think>[\s\S]*?</think>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LeadingBlankLinesRegex = new(@"^(?:[^\S\r\n]*\r?\n)+", RegexOptions.Compiled);
        private static readonly Regex CloudHistoryBracketedMetadataBlockRegex = new(@"\[\[(?<label>WEB SEARCH RESULTS|PYTHON RESULT|CALCULATOR RESULTS|VERIFIED CONSTANTS|PRIOR COMPUTATION RESULTS|PYTHON EXECUTION RESULTS)\]\][\s\S]*?\[\[END \k<label>\]\]\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex CloudHistoryPlainMetadataBlockRegex = new(@"(?ims)^[ \t]*(?:WEB SEARCH RESULTS|PYTHON RESULT|CALCULATOR RESULTS|VERIFIED CONSTANTS|PRIOR COMPUTATION RESULTS|PYTHON EXECUTION RESULTS)(?::|\s*$)\s*(?:\r?\n)?[\s\S]*?(?=^[ \t]*(?:WEB SEARCH RESULTS|PYTHON RESULT|CALCULATOR RESULTS|VERIFIED CONSTANTS|PRIOR COMPUTATION RESULTS|PYTHON EXECUTION RESULTS)(?::|\s*$)|^\s*$|\z)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);
        private static readonly Regex DigitLetterMultiplicationRegex = new(@"(?<digit>\d)(?<letter>[A-Za-z])", RegexOptions.Compiled);
        private static readonly Regex CaretExponentRegex = new(@"(?<left>[A-Za-z0-9_\)\.]+)\s*\^\s*(?<right>[A-Za-z0-9_\(\.]+)", RegexOptions.Compiled);
        private static readonly Regex SqrtRegex = new(@"\bsqrt\s*(?=\(|[A-Za-z0-9])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PiRegex = new(@"\bpi\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NumericOnlyLineRegex = new(@"^(?<value>-?\d+(?:\.\d+)?(?:[eE][\+\-]?\d+)?)$", RegexOptions.Compiled);
        private static readonly Regex NumericWithOptionalLabelRegex = new(@"^(?:(?<label>[^:=]+?)\s*[:=]\s*)?(?<value>-?\d+(?:\.\d+)?(?:[eE][\+\-]?\d+)?)(?<suffix>\s*[%A-Za-z/]+)?$", RegexOptions.Compiled);
        // Plain text on purpose: a message bubble only switches to HTML rendering when its text
        // looks like markdown, so an HTML placeholder was displayed literally, tags included.
        private const string EmptyStrippedResponseNotice = "The model did not produce a response for this input.";

        // Shown when the model streamed reasoning but no answer -- usually the whole token budget
        // went to thinking. Naming that is far more actionable than "no response".
        private const string ReasoningOnlyResponseNotice = "The model spent this turn on reasoning and returned no answer. Open \u201CView reasoning\u201D to see it, or turn Thinking off (or raise the response limit) and try again.";
        private const string LocalMathLatexInstruction = "When writing mathematical expressions, use LaTeX notation. Use single dollar signs for inline math and double dollar signs for standalone equations on their own line.";

        // One steady heading: a rotating set of chatbot pleasantries ("I'm here to help") read as a
        // generic chat wrapper.
        private static readonly string[] EmptyChatGreetings =
        [
            "What are we working on?"
        ];

        private const string NormalChatAttachmentDialogFilter = "Supported files (documents;spreadsheets;presentations;e-books;notebooks;code;images)|*.pdf;*.txt;*.md;*.markdown;*.json;*.jsonc;*.xml;*.yaml;*.yml;*.toml;*.csv;*.tsv;*.xlsx;*.docx;*.pptx;*.odt;*.ods;*.odp;*.epub;*.ipynb;*.rtf;*.log;*.ini;*.config;*.cs;*.js;*.ts;*.jsx;*.tsx;*.html;*.htm;*.css;*.sql;*.py;*.java;*.cpp;*.c;*.h;*.go;*.rs;*.rb;*.php;*.ps1;*.bat;*.sh;*.tex;*.srt;*.vtt;*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp|Documents (*.pdf;*.docx;*.pptx;*.odt;*.odp;*.epub;*.rtf;*.txt;*.md)|*.pdf;*.docx;*.pptx;*.odt;*.odp;*.epub;*.rtf;*.txt;*.md;*.markdown|Spreadsheets and data (*.xlsx;*.ods;*.csv;*.tsv;*.json;*.ipynb)|*.xlsx;*.ods;*.csv;*.tsv;*.json;*.ipynb|Images (*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp|All files (*.*)|*.*";

        private readonly ObservableCollection<ChatMessage> _chatMessages = new();
        private ChatMessage _currentStreamingMessage;
        private readonly SmartContextCompactionEngine _compactionEngine = new();
        private static readonly string KvStateFolder = Path.Combine(AppDataPaths.ChatHistory, "KvStates");
        private const int StreamFlushTokenThreshold = 16;
        private const int StreamUiFlushIntervalMs = 75;
        private bool _normalThinkingModeEnabled;
        private bool _normalWebSearchEnabled = false;
        private bool _chatScrollPending;
        private CouncilPetWindow? _councilPetWindow;
        private bool _isLoadingCouncilNotificationSetting;

        // Speed of the reply in progress or the last one, shown under the context meter.
        private readonly GenerationMonitor _generationMonitor = new();
        private GenerationReadout? _generationReadout;

        /// <summary>The Chat composer's microphone: voice typing into the prompt box.</summary>
        private DictationController _chatDictation = null!;

        public MainWindow()
        {
            try
            {
                InitializeComponent();
                InitializeReplyContext();
                _chatDictation = new DictationController(ChatMicButton,
                    () => InputBox.Text,
                    text => { InputBox.Text = text; InputBox.CaretIndex = text.Length; },
                    problem => AxiomDialog.Show(this, problem, "Voice typing", MessageBoxButton.OK, MessageBoxImage.Information));
                Deactivated += (_, _) =>
                {
                    WorkplaceViewControl?.CloseAllPopups();
                    CloseMcpMentionPopup();
                    SkillsPopup.IsOpen = false;
                    PluginsPopup.IsOpen = false;
                };
                InitializeUnifiedTitleBar();
                _generationReadout = new GenerationReadout(_generationMonitor, GenerationStatsRow, GenerationStatsTitle, GenerationStatsLabel);
                _generationMonitor.LiveChanged += () => Dispatcher.BeginInvoke(() =>
                {
                    (GenerationStatsSnapshot? stats, string modeLabel, bool isLive) = _generationMonitor.Read();
                    if (!isLive && string.Equals(modeLabel, "Local", StringComparison.OrdinalIgnoreCase))
                    {
                        ShowAxiomCloudSuggestion(CloudUpgradeSuggestionPolicy.TryEvaluateSlowLocal(
                            _cloudModeActive,
                            HasActivePaidAxiomSubscription,
                            _cloudSuggestionDismissedThisSession,
                            stats));
                    }
                });
                // The native caption is not WPF's to paint, so a dark app otherwise sits under a
                // bright system title bar.
                WindowTitleBarTheme.Apply(this);
                InitializeResponsiveDesktopLayout();
                InitializeCapabilities();
                // Let a LOCAL council run free the Normal-Chat model before it loads its own role
                // models — on a single GPU both cannot be resident at once (see the method).
                WorkplaceViewControl.ReleaseHostChatModelAsync = ReleaseChatModelForCouncilAsync;
                WorkplaceViewControl.CouncilPetToggleRequested += WorkplaceCouncilPetToggleRequested;
                WorkplaceViewControl.CouncilPetStatusChanged += WorkplaceCouncilPetStatusChanged;
                WorkplaceViewControl.CouncilRunFinished += WorkplaceCouncilRunFinished;
                _openRouterChatService.TokenUsageRecorded += OpenRouterChatService_TokenUsageRecorded;
                InitializeOpenRouterUsageRefresh();
                LoadEmptyChatLogo();
                TemperatureSlider.ValueChanged += InferenceSettingsSlider_ValueChanged;
                TopPSlider.ValueChanged += InferenceSettingsSlider_ValueChanged;
                CtxSlider.ValueChanged += InferenceSettingsSlider_ValueChanged;
                CacheLocalInferenceSettings();
                SetRandomEmptyChatGreeting();

                try
                {
                    _database = new DatabaseService();
                }

                catch (Exception ex)
                {
                    Debug.WriteLine($"Database init error: {ex.Message}");
                    _database = null;
                }

                try
                {
                    _jsonPersistence = new JsonChatPersistence();
                    Directory.CreateDirectory(KvStateFolder);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"JSON persistence init error: {ex.Message}");
                    _jsonPersistence = null;
                }

                try
                {
                    LoadThemePreference();
                    InitializeTheme();
                    // Palette selection runs after the legacy dark/light setup so the saved
                    // palette is what ends up on screen.
                    InitializeThemeSelector();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Theme init error: {ex.Message}");
                }

                try
                {
                    ChatDisplay.ItemsSource = _chatMessages;
                    Debug.WriteLine("Axiom initialized. Ready to import model.");
                    Debug.WriteLine($"Backend: {NativeBackendInit.DiagnosticMessage}");

                    // A native llama.cpp abort kills the process with no managed exception —
                    // the decode marker is the only record of what it was doing. Surface it.
                    string? decodeCrashReport = NativeDecodeForensics.ConsumeCrashReport();
                    if (!string.IsNullOrWhiteSpace(decodeCrashReport))
                    {
                        // The native llama.cpp log is the only place the actual GGML_ASSERT /
                        // abort reason is recorded — pull its tail so the crash is self-diagnosing.
                        string nativeTail = NativeLlamaLogCapture.ReadTail(3000);
                        _ = BackendLogService.LogEventAsync(
                            "CrashForensics",
                            "Previous session terminated during a native decode (likely llama.cpp abort).\n" + decodeCrashReport
                            + (string.IsNullOrWhiteSpace(nativeTail) ? string.Empty : "\n--- native llama.cpp log tail ---\n" + nativeTail));

                        // Self-healing: record a GPU strike against the model that died so its
                        // next load is forced onto CPU (stable) instead of crashing again.
                        string? crashedModel = NativeCrashLedger.RecordFromCrashMarker(decodeCrashReport);
                        string recoveryNote = string.IsNullOrWhiteSpace(crashedModel)
                            ? "If this repeats, try a smaller attachment, a New Chat, or switch to CPU mode."
                            : $"\"{crashedModel}\" will be loaded on CPU for stability next time it runs (a clean run re-enables GPU).";
                        AddChatMessage("system",
                            "⚠ The previous session crashed inside the local inference backend while processing a prompt. " +
                            recoveryNote);
                    }
                    ShowFirstRunGuideIfNeeded();
                    _chatMessages.CollectionChanged += (_, _) => UpdateEmptyChatGreetingVisibility();
                    UpdateEmptyChatGreetingVisibility();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"ChatDisplay init error: {ex.Message}");
                }

                RefreshNormalThinkingToggleUi();
                RefreshNormalWebToggleUi();
                LoadOpenRouterSettings();
                LoadStoredOpenRouterApiKey();
                LoadStoredCustomEndpointSettings();
                RestoreAxiomAccount();
                InitializeMcpConnectors();
                try
                {
                    WorkplaceViewControl?.SetMcpConnectorService(_mcpConnectorService);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Workplace MCP wiring error: {ex.Message}");
                }
                LoadCouncilNotificationSetting();
                LoadBackgroundExecutionSettings();
                if (_keepInSystemTray)
                    InitializeSystemTray();
                RefreshCloudModeToggleUi();
                RefreshInferenceSettingsUi();

                _personaMemoryViewModel = new PersonaMemoryViewModel(_personaMemoryService);
                PersonaMemoryView.DataContext = _personaMemoryViewModel;
                _ = _personaMemoryViewModel.InitializeAsync();

                PurgeKvStateFromPreviousRun();
                _ = InitializePersistedNormalChatsAsync();
                LoadChatAdvancedState();
                InitializeBranchingIfEmpty();
                InitializePromptAndPresetDefaults();
                PopulateNextMessageModelSelector();
                UpdateTokenUsageIndicator();
                InitializeWorkplaceChats();
                SmartCompactionToggle.IsChecked = _compactionEngine.IsEnabled;
                DiagnosticsToggle.IsChecked = DiagnosticsService.Enabled;

                _ = InitializeProcessingModeAsync();
                string? installedUpdateVersion = UpdateApplyService.ConsumeSuccessMarker();
                if (!string.IsNullOrWhiteSpace(installedUpdateVersion))
                {
                    ShowTransientStatus($"Axiom {installedUpdateVersion} was installed successfully.");
                    _ = Task.Run(async () =>
                    {
                        // The staged helper starts this installed copy immediately before it exits.
                        // Give Windows time to release the helper executable, then remove every
                        // completed download/staging directory from the configured update root.
                        await Task.Delay(TimeSpan.FromSeconds(15));
                        UpdateApplyService.CleanupCompletedUpdateArtifacts();
                    });
                }
                else
                {
                    _ = Task.Run(UpdateApplyService.CleanupOldStagingDirectories);
                }
                _ = CheckForAppUpdateOnStartupAsync();
                _toolActivityTimer.Interval = TimeSpan.FromMilliseconds(500);
                _toolActivityTimer.Tick += ToolActivityTimer_Tick;
                _chatMessages.CollectionChanged += ChatMessages_CollectionChanged;
                WorkplaceViewControl.ProjectCanvasShownChanged += WorkplaceView_ProjectCanvasShownChanged;
                WorkplaceViewControl.SessionMetadataChanged += WorkplaceView_SessionMetadataChanged;
                WorkplaceViewControl.ManagedUsageChanged += () => Dispatcher.InvokeAsync(() => _ = RefreshAxiomSubscriptionAsync());
                GenerationTelemetry.OnTokensCommitted = tokens => UserProfileStatsService.Shared.RecordTokens(tokens);
                UserProfileStatsService.Shared.Changed += () => Dispatcher.InvokeAsync(RefreshUserProfileUi);
                RefreshUserProfileUi();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CRITICAL: MainWindow constructor failed: {ex}");
                MessageBox.Show($"Failed to initialize application:\n\n{ex.Message}\n\n{ex.StackTrace}", "Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // Sidebar collapse is a Workplace-only affordance (button beside the tabs, or Ctrl+B).
        // The choice is remembered for Workplace; every other tab always shows the sidebar.
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.B && Keyboard.Modifiers == ModifierKeys.Control && _isWorkplaceTabActive)
            {
                ToggleWorkplaceSidebar();
                e.Handled = true;
                return;
            }

            if (TryHandleGlobalShortcut(e))
            {
                e.Handled = true;
                return;
            }

            base.OnPreviewKeyDown(e);
        }

        private void SidebarCollapseButton_Click(object sender, RoutedEventArgs e)
            => ToggleWorkplaceSidebar();

        private void ToggleWorkplaceSidebar()
        {
            _isWorkplaceSidebarCollapsed = !_isSidebarCollapsed;
            SetSidebarCollapsed(_isWorkplaceSidebarCollapsed, animated: true);
        }

        // Called on every tab switch.
        private void SetWorkplaceTabActive(bool active)
        {
            _isWorkplaceTabActive = active;
            SidebarCollapseButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            SetSidebarCollapsed(active && _isWorkplaceSidebarCollapsed, animated: true);
        }

        private void SetSidebarCollapsed(bool collapse, bool animated)
        {
            if (collapse == _isSidebarCollapsed)
                return;

            _isSidebarCollapsed = collapse;
            ((ScaleTransform)SidebarCollapseGlyph.RenderTransform).ScaleX = collapse ? -1 : 1;
            SidebarCollapseButton.ToolTip = collapse ? "Show sidebar (Ctrl+B)" : "Hide sidebar (Ctrl+B)";
            ((ScaleTransform)SidebarNavigationToggleGlyph.RenderTransform).ScaleX = collapse ? -1 : 1;
            SidebarHideButton.ToolTip = collapse ? "Show sidebar (Ctrl+B)" : "Hide sidebar (Ctrl+B)";
            System.Windows.Automation.AutomationProperties.SetName(SidebarHideButton, collapse ? "Show sidebar" : "Hide sidebar");
            double chatLeftPad = ActualWidth < CompactDesktopBreakpoint ? 20 : 28;
            ChatHeaderBorder.Padding = ActualWidth < CompactDesktopBreakpoint
                ? new Thickness(chatLeftPad, 10, 20, 2)
                : new Thickness(chatLeftPad, 14, 28, 4);

            if (animated && !_isSidebarAnimating)
            {
                AnimateSidebar(collapse);
                return;
            }

            // Instant path, also used to interrupt an in-flight animation.
            SidebarBorder.BeginAnimation(UIElement.OpacityProperty, null);
            if (SidebarBorder.RenderTransform is TranslateTransform slide)
                slide.BeginAnimation(TranslateTransform.XProperty, null);
            SidebarBorder.RenderTransform = new TranslateTransform(0, 0);
            SidebarBorder.Opacity = 1;
            SidebarBorder.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
            SidebarColumn.Width = new GridLength(collapse ? 0 : GetResponsiveSidebarWidth());
            _isSidebarAnimating = false;
        }

        private void AnimateSidebar(bool collapse)
        {
            _isSidebarAnimating = true;
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };

            if (SidebarBorder.RenderTransform is not TranslateTransform)
                SidebarBorder.RenderTransform = new TranslateTransform(0, 0);

            if (!collapse)
            {
                SidebarColumn.Width = new GridLength(GetResponsiveSidebarWidth());
                SidebarBorder.Visibility = Visibility.Visible;
                SidebarBorder.Opacity = 0;
                SidebarBorder.RenderTransform = new TranslateTransform(-24, 0);
            }

            var opacityAnim = new DoubleAnimation
            {
                Duration = TimeSpan.FromMilliseconds(180),
                To = collapse ? 0 : 1,
                EasingFunction = ease
            };

            var slideAnim = new DoubleAnimation
            {
                Duration = TimeSpan.FromMilliseconds(180),
                To = collapse ? -24 : 0,
                EasingFunction = ease
            };

            opacityAnim.Completed += (_, _) =>
            {
                // Skip if an instant change superseded this animation mid-flight.
                if (collapse && _isSidebarCollapsed)
                {
                    SidebarBorder.Visibility = Visibility.Collapsed;
                    SidebarColumn.Width = new GridLength(0);
                }
                _isSidebarAnimating = false;
            };

            SidebarBorder.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
            ((TranslateTransform)SidebarBorder.RenderTransform).BeginAnimation(TranslateTransform.XProperty, slideAnim);
        }



        private bool ShouldUseDocumentContext(string query) => ShouldUseDocumentContext(query, _chatDocuments);

        private string BuildAttachmentKindSummary()
        {
            if (_chatDocuments.Count == 0)
                return string.Empty;

            int textCount = _chatDocuments.Count(doc => !doc.IsImage);
            int imageCount = _chatDocuments.Count(doc => doc.IsImage);
            var parts = new List<string>();
            if (textCount > 0)
                parts.Add(textCount == 1 ? "1 text/file document" : $"{textCount} text/file documents");
            if (imageCount > 0)
                parts.Add(imageCount == 1 ? "1 image" : $"{imageCount} images");

            return string.Join(" and ", parts);
        }

        private void UpsertChatAttachment(ChatDocumentAttachment attachment)
        {
            if (attachment == null || string.IsNullOrWhiteSpace(attachment.Name))
                return;

            _chatDocuments.RemoveAll(d => string.Equals(d.Name, attachment.Name, StringComparison.OrdinalIgnoreCase));
            _chatDocuments.Add(attachment);
        }

        private bool ShouldInjectPersistentDocumentContext(string currentUserMessage)
            => ShouldInjectPersistentDocumentContext(currentUserMessage, _chatDocuments, _chatMessages);

        private string BuildDocumentRetrievalQuery(string currentUserMessage)
            => BuildDocumentRetrievalQuery(currentUserMessage, _chatMessages, _chatDocuments);

        private bool MentionsAttachedDocumentName(string text)
            => MentionsAttachedDocumentName(text, _chatDocuments);

        private static bool ContainsDocumentFollowUpCue(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string lower = text.ToLowerInvariant();
            string[] followUpCues =
            [
                "that document", "that file", "those documents", "those files", "the attachment", "attached file",
                "attached document", "continue", "go on", "expand", "elaborate", "more on that", "what about that"
            ];

            return followUpCues.Any(lower.Contains);
        }

        private void RebuildChatDocumentIndex()
        {
            _documentRetriever.ClearChunks();
            AddChatDocumentChunksToRetriever(_documentRetriever, _chatDocuments);
        }

        private static int AddChatDocumentChunksToRetriever(DocumentRetriever retriever, IEnumerable<ChatDocumentAttachment>? documents)
        {
            if (retriever == null || documents == null)
                return 0;

            int chunkCount = 0;
            foreach (var doc in documents)
            {
                // Images only carry a placeholder summary — indexing it pollutes retrieval.
                if (doc == null || !doc.HasTextContent || doc.IsImage)
                    continue;

                List<DocumentChunk> chunks = DocumentChunker.ChunkDocument(doc.Name, doc.Content);
                if (chunks.Count > 0)
                {
                    retriever.AddChunks(chunks);
                    chunkCount += chunks.Count;
                }
            }

            return chunkCount;
        }

        private static DocumentRetriever BuildChatDocumentRetriever(IEnumerable<ChatDocumentAttachment> documents)
        {
            var retriever = new DocumentRetriever();
            AddChatDocumentChunksToRetriever(retriever, documents);
            return retriever;
        }

        private string BuildAttachedDocumentMemoryBlock(string? currentUserMessage = null)
        {
            if (_chatDocuments.Count == 0)
                return string.Empty;

            // Compact per-document manifest. Always injected while documents are attached, so the
            // model can identify every file (name, type, size) even when the full content does not
            // fit the current turn's document budget. Entries are numbered in attach order because
            // the user refers to them by position ("the 3rd attached image").
            IReadOnlyList<AttachmentReferenceEntry> index = BuildChatAttachmentIndex();
            var builder = new StringBuilder();
            builder.Append("[ATTACHED DOCUMENT MEMORY] The following files are attached to this chat and remain persistent conversation context for follow-up questions:");
            for (int i = 0; i < _chatDocuments.Count && i < Math.Min(12, index.Count); i++)
            {
                ChatDocumentAttachment doc = _chatDocuments[i];
                AttachmentReferenceEntry entry = index[i];
                builder.Append("\n- ").Append(entry.Number).Append(". ").Append(doc.Name)
                    .Append(" (").Append(entry.KindLabel)
                    .Append(", ").Append(entry.PositionLabel)
                    .Append(", ").Append(FormatAttachmentSize(doc.FileSizeBytes));
                if (!doc.IsImage && doc.HasTextContent)
                    builder.Append($", ~{Math.Max(1, doc.Content.Length / 6):N0} words");
                builder.Append(')');
            }

            if (_chatDocuments.Count > 12)
                builder.Append($"\n- ... plus {_chatDocuments.Count - 12} more attached files");

            builder.Append("\nIf document excerpts are provided for the current turn, use them directly instead of saying the files are unavailable.");

            bool hasImages = _chatDocuments.Any(doc => doc.IsImage && !string.IsNullOrWhiteSpace(doc.Base64Data));
            bool hasLocalVisionImages = !_cloudModeActive && _mtmdWeights != null && hasImages;
            bool hasCloudVisionImages = HasVisionAttachmentForCloudTurn()
                && _openRouterChatService.SupportsImageInput(_selectedOpenRouterModelId);

            if (hasCloudVisionImages || hasLocalVisionImages)
                builder.Append(" Image attachments are provided to you directly in this chat — analyze them when relevant.");
            else if (hasImages)
                builder.Append(" Image attachments cannot be analyzed by the current model (no vision support); only their file names are known to you. Say so if asked about image content.");

            builder.Append("\nThe numbering above is authoritative: \"the first attached image\" is the first image in that list, \"attachment 2\" is number 2, and so on. Never renumber or reorder them.");

            // Positional references are resolved here rather than left to the model, so a tiny
            // local model maps "the 3rd attached image" to the same file a large cloud model does.
            string resolution = AttachmentReferenceResolver.BuildResolutionBlock(currentUserMessage, index);
            if (!string.IsNullOrEmpty(resolution))
                builder.Append("\n\n").Append(resolution);

            return builder.ToString();
        }

        private static string GetAttachmentKindLabel(ChatDocumentAttachment doc)
        {
            if (doc.IsImage)
                return "image";

            string extension = Path.GetExtension(doc.Name ?? string.Empty).ToLowerInvariant();
            return extension switch
            {
                ".pdf" => "PDF document",
                ".docx" or ".odt" or ".rtf" => "word-processing document",
                ".xlsx" or ".ods" or ".csv" or ".tsv" => "spreadsheet",
                ".pptx" or ".odp" => "presentation",
                ".epub" => "e-book",
                ".ipynb" => "Jupyter notebook",
                ".md" or ".markdown" or ".txt" => "text document",
                _ => "text/code file"
            };
        }

        private static string FormatAttachmentSize(long bytes)
        {
            if (bytes >= 1024 * 1024)
                return $"{bytes / (1024.0 * 1024.0):F1} MB";
            if (bytes >= 1024)
                return $"{bytes / 1024.0:F0} KB";
            return $"{Math.Max(0, bytes)} B";
        }

        private string BuildPersistentDocumentContextBlock(string currentUserMessage, bool isCloudMode)
            => BuildPersistentDocumentContextBlock(
                currentUserMessage,
                isCloudMode,
                _chatDocuments,
                _chatMessages,
                GetLoadedLocalContextSize());

        /// <summary>
        /// The context size the local model was actually allocated with — budgets derived from
        /// the UI slider can disagree with the loaded model and overflow the real window.
        /// </summary>
        private int GetLoadedLocalContextSize()
        {
            uint loadedContext = _activeModelParams?.ContextSize ?? 0;
            if (loadedContext >= 512)
                return (int)loadedContext;

            return (int)Math.Max(512, CtxSlider?.Value ?? 2048);
        }

        private async Task DeleteChatAsync(int deleteId)
        {
            if (deleteId < 0)
                return;

            bool deletingCurrent = deleteId == _currentChatId;
            _chatContent.Remove(deleteId);
            _chatNames.Remove(deleteId);
            _pinnedChatIds.Remove(deleteId);
            _database?.DeleteChat(deleteId);
            if (_jsonPersistence != null)
            {
                await _jsonPersistence.DeleteChatAsync(deleteId);
            }

            try
            {
                string chatKv = GetChatKvStatePath(deleteId);
                if (File.Exists(chatKv))
                    File.Delete(chatKv);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Delete chat KV cleanup warning: {ex.Message}");
            }

            if (!deletingCurrent)
            {
                RebuildNormalChatHistoryUi();
            }
            else if (_chatContent.Count == 0)
            {
                NewChat_Click(this, new RoutedEventArgs());
            }
            else
            {
                // Forget the deleted id first: the rebuild re-adds the current chat if it is
                // missing from the index, which would resurrect the row just deleted.
                _currentChatId = -1;
                RebuildNormalChatHistoryUi();
                int nextId = _chatContent.Keys.OrderBy(k => k).First();
                string nextName = _chatNames.TryGetValue(nextId, out string? storedName) ? storedName : $"Chat{nextId}";
                await LoadChatAsync(nextId, nextName);
            }
            _ = QueueWorkspaceStateSaveAsync();
            SaveChatAdvancedState();
        }

        private void CopyMessage_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not ChatMessage msg)
                return;

            if (!string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                Clipboard.SetText(msg.Content ?? string.Empty);
                ShowTransientStatus("Copied assistant response.");
            }
            catch (Exception ex)
            {
                ShowTransientStatus($"Copy failed: {ex.Message}");
            }
        }

        private async void ImportChatDocument_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Filter = NormalChatAttachmentDialogFilter,
                Multiselect = true
            };

            if (dialog.ShowDialog() != true)
                return;

            await ImportChatAttachmentFilesAsync(dialog.FileNames);
        }

        private async Task ImportChatAttachmentFilesAsync(IReadOnlyList<string> filePaths)
        {
            if (filePaths == null || filePaths.Count == 0)
                return;

            var importedNames = new List<string>();
            foreach (string file in filePaths)
            {
                try
                {
                    ChatAttachmentImportResult result = await ChatAttachmentImportService.ImportAsync(file);
                    UpsertChatAttachment(result.Attachment);
                    importedNames.Add(result.Attachment.Name);

                    // Warn when a text document yielded almost no readable content (e.g. a
                    // scanned/image-only PDF that still parses to page markers). Otherwise the
                    // model receives an effectively empty "document" and truthfully replies that
                    // it cannot read the file — surfacing this at import explains why.
                    if (!result.Attachment.IsImage)
                    {
                        int readableChars = (result.Attachment.Content ?? string.Empty).Count(char.IsLetterOrDigit);
                        if (readableChars < 40)
                        {
                            ShowTransientStatus(
                                $"⚠ Only {readableChars} readable characters were extracted from {result.Attachment.Name}. " +
                                "It may be a scanned/image-only PDF or an unsupported format, so the model may not be able to read it. " +
                                "Try a text-based export of the file.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    ShowTransientStatus($"Attachment import failed for {Path.GetFileName(file)}: {ex.Message}");
                }
            }

            RebuildChatDocumentIndex();
            RefreshAttachmentTray(importedNames);

            if (importedNames.Count > 0)
            {
                string summary = BuildAttachmentKindSummary();
                bool hasImages = _chatDocuments.Any(d => d.IsImage);
                string imageNote = !hasImages
                    ? string.Empty
                    : _cloudModeActive
                        ? _openRouterChatService.SupportsImageInput(_selectedOpenRouterModelId)
                            ? " Images can be analyzed by the selected cloud vision model."
                            : " The selected cloud model has no vision support — images will be listed by name only."
                        : _mtmdWeights != null
                            ? " Images can be analyzed by the loaded local vision model."
                            : " Images need a vision model: place the matching mmproj .gguf next to the model file and re-import, or switch to cloud mode.";
                ShowTransientStatus($"Attached: {string.Join(", ", importedNames)} ({summary} total).{imageNote}");
                SaveCurrentChat();
            }
        }

        private void InputContainer_PreviewDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = e.Data.GetDataPresent(DataFormats.FileDrop);
        }

        private async void InputContainer_PreviewDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
                return;

            e.Handled = true;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                await ImportChatAttachmentFilesAsync(files);
        }

        /// <summary>
        /// Rebuilds the attachment preview tray above the Normal Chat prompt box. Chips named in
        /// <paramref name="animateNames"/> get an entrance animation. Each chip carries the same
        /// number the model is told about, so "the 2nd attached image" means the same thing to
        /// the user and to the model.
        /// </summary>
        private void RefreshAttachmentTray(IReadOnlyCollection<string>? animateNames = null)
        {
            if (AttachmentTrayPanel == null)
                return;

            AttachmentTrayPanel.Children.Clear();

            // Only attachments that have not been sent yet appear in the input tray; once a
            // message is sent its chips clear, though the document stays in conversation context.
            IReadOnlyList<AttachmentReferenceEntry> index = BuildChatAttachmentIndex();
            var pending = new List<(ChatDocumentAttachment Document, AttachmentReferenceEntry Entry)>();
            for (int i = 0; i < _chatDocuments.Count && i < index.Count; i++)
            {
                if (_chatDocuments[i].IsPending)
                    pending.Add((_chatDocuments[i], index[i]));
            }

            if (pending.Count == 0)
            {
                AttachmentTrayPanel.Visibility = Visibility.Collapsed;
                return;
            }

            AttachmentTrayPanel.Visibility = Visibility.Visible;
            foreach ((ChatDocumentAttachment document, AttachmentReferenceEntry entry) in pending)
            {
                bool animate = animateNames?.Contains(document.Name, StringComparer.OrdinalIgnoreCase) == true;
                string attachmentName = document.Name;
                var item = new AttachmentPreviewItem
                {
                    Number = entry.Number,
                    Name = entry.Name,
                    KindLabel = entry.KindLabel,
                    SizeLabel = FormatAttachmentSize(document.FileSizeBytes),
                    IsImage = document.IsImage,
                    Base64Data = document.Base64Data,
                    PositionLabel = entry.PositionLabel,
                    TotalCount = index.Count
                };

                FrameworkElement? chip = null;
                chip = AttachmentPreviewChip.Build(item, () => RemoveAttachmentWithAnimation(chip!, attachmentName), animate);
                AttachmentTrayPanel.Children.Add(chip);
            }
        }

        /// <summary>Numbered view of every file attached to this chat, in attach order.</summary>
        private IReadOnlyList<AttachmentReferenceEntry> BuildChatAttachmentIndex()
            => BuildChatAttachmentIndex(_chatDocuments);

        private static IReadOnlyList<AttachmentReferenceEntry> BuildChatAttachmentIndex(
            IReadOnlyList<ChatDocumentAttachment>? documents)
            => AttachmentReferenceResolver.BuildIndex(
                (documents ?? []).Select(doc => (doc.Name, doc.IsImage, GetAttachmentKindLabel(doc))));

        private UpdateCheckResult? _availableUpdate;
        private bool _updateDownloadInProgress;
        private CancellationTokenSource? _updateDownloadCts;

        private async Task CheckForAppUpdateOnStartupAsync()
        {
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    AppVersionLabel.Text = $"Version {UpdateCheckService.GetCurrentVersionText()}";
                    UpdateCheckStatusText.Text = "Checking GitHub for updates…";
                    CheckForUpdatesButton.IsEnabled = false;
                });

                UpdateCheckResult? result = await UpdateCheckService.CheckForUpdateAsync().ConfigureAwait(false);
                await Dispatcher.InvokeAsync(() => ApplyUpdateCheckResult(result, notifyIfAvailable: true));
            }
            catch (Exception ex)
            {
                // Offline or rate-limited startup must never surface an error for an optional check.
                Debug.WriteLine($"Update check failed: {ex.Message}");
                await Dispatcher.InvokeAsync(() =>
                {
                    UpdateCheckStatusText.Text = "Could not check GitHub. Axiom will try again later.";
                    CheckForUpdatesButton.IsEnabled = true;
                });
            }
        }

        private async void CheckForUpdatesButton_Click(object sender, RoutedEventArgs e)
        {
            if (_updateDownloadInProgress)
                return;

            CheckForUpdatesButton.IsEnabled = false;
            UpdateCheckStatusText.Text = "Checking GitHub for updates…";
            try
            {
                UpdateCheckResult? result = await UpdateCheckService.CheckForUpdateAsync();
                ApplyUpdateCheckResult(result, notifyIfAvailable: false);
            }
            catch (Exception ex)
            {
                await BackendLogService.LogErrorAsync("ManualUpdateCheck", ex);
                UpdateCheckStatusText.Text = "Could not reach GitHub. Check your connection and try again.";
            }
            finally
            {
                CheckForUpdatesButton.IsEnabled = true;
            }
        }

        private void ApplyUpdateCheckResult(UpdateCheckResult? result, bool notifyIfAvailable)
        {
            CheckForUpdatesButton.IsEnabled = true;
            if (result == null)
            {
                UpdateCheckStatusText.Text = "Could not reach GitHub. Axiom will check again next launch.";
                return;
            }

            if (!result.IsNewerVersionAvailable)
            {
                _availableUpdate = null;
                UpdateCheckStatusText.Text = $"Axiom {UpdateCheckService.GetCurrentVersionText()} is up to date.";
                return;
            }

            _availableUpdate = result;
            string size = result.PackageSizeBytes > 0 ? $" · {FormatFileSize(result.PackageSizeBytes)}" : string.Empty;
            UpdateCheckStatusText.Text = result.HasPackageAsset
                ? $"{result.LatestVersionTag} is available{size}."
                : $"{result.LatestVersionTag} is available, but the release has no supported Windows package.";
            ShowUpdateBanner(result);

            if (notifyIfAvailable)
                WindowsToastNotificationService.ShowUpdateAvailableIfInactive(result.LatestVersionTag);
        }

        private void ShowUpdateBanner(UpdateCheckResult update)
        {
            if (UpdateBannerBorder == null)
                return;

            UpdateBannerTitleText.Text = $"Axiom {update.LatestVersionTag} is available";
            string size = update.PackageSizeBytes > 0 ? $" ({FormatFileSize(update.PackageSizeBytes)})" : string.Empty;
            string installText = update.HasPackageAsset
                ? $"Download and install{size}. Chats and settings are preserved."
                : "This release has no supported Windows package. Open its GitHub page instead.";
            UpdateBannerDetailText.Text = string.IsNullOrWhiteSpace(update.ReleaseSummary)
                ? installText
                : update.ReleaseSummary + Environment.NewLine + installText;
            UpdateBannerActionButton.Content = update.HasPackageAsset ? "Update now" : "Open GitHub";
            UpdateBannerActionButton.IsEnabled = true;
            UpdateBannerBorder.Visibility = Visibility.Visible;

            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var slideDown = new DoubleAnimation(-24, 0, TimeSpan.FromMilliseconds(340))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };

            UpdateBannerBorder.BeginAnimation(OpacityProperty, fadeIn);
            ((TranslateTransform)UpdateBannerBorder.RenderTransform).BeginAnimation(TranslateTransform.YProperty, slideDown);
        }

        private void HideUpdateBanner()
        {
            if (UpdateBannerBorder == null || UpdateBannerBorder.Visibility != Visibility.Visible)
                return;

            var fadeOut = new DoubleAnimation(UpdateBannerBorder.Opacity, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            fadeOut.Completed += (_, _) => UpdateBannerBorder.Visibility = Visibility.Collapsed;

            var slideUp = new DoubleAnimation(0, -16, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };

            UpdateBannerBorder.BeginAnimation(OpacityProperty, fadeOut);
            ((TranslateTransform)UpdateBannerBorder.RenderTransform).BeginAnimation(TranslateTransform.YProperty, slideUp);
        }

        private void UpdateBannerClose_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (_updateDownloadInProgress)
                return;

            HideUpdateBanner();
        }

        private async void UpdateBannerActionButton_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            UpdateCheckResult? update = _availableUpdate;
            if (update == null || _updateDownloadInProgress)
                return;

            if (!update.HasPackageAsset)
            {
                if (!string.IsNullOrWhiteSpace(update.ReleasePageUrl))
                    Process.Start(new ProcessStartInfo { FileName = update.ReleasePageUrl, UseShellExecute = true });
                return;
            }

            if (!UpdateCheckService.CanApplyUpdates)
            {
                AxiomDialog.Show(
                    "Automatic installation is disabled in Visual Studio/Debug builds. Test it from a clean Release publish ZIP.",
                    "Axiom updater",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            _updateDownloadInProgress = true;
            _updateDownloadCts?.Dispose();
            _updateDownloadCts = new CancellationTokenSource();
            UpdateBannerCloseButton.IsEnabled = false;
            UpdateBannerActionButton.IsEnabled = false;
            try
            {
                if (update.PackageKind == UpdatePackageKind.Zip
                    && UpdateDeltaPackage.FindFor(update) is { } delta)
                {
                    // Only the files that changed since this version (a few MB instead of the
                    // full package). Any problem falls through to the full ZIP below.
                    try
                    {
                        UpdateBannerTitleText.Text = $"Downloading Axiom {update.LatestVersionTag}…";
                        UpdateBannerDetailText.Text = $"Downloading only what changed ({FormatFileSize(delta.SizeBytes)})…";
                        var deltaProgress = new Progress<double>(percent =>
                            UpdateBannerDetailText.Text = $"{percent:F0}% downloaded · {FormatFileSize(delta.SizeBytes)} (changes only)");
                        string deltaPath = await UpdateCheckService.DownloadDeltaAsync(update, delta, deltaProgress, _updateDownloadCts.Token);
                        UpdateBannerTitleText.Text = "Preparing update…";
                        UpdateBannerDetailText.Text = "Verifying every file and staging the new Axiom version.";
                        PreparedUpdate preparedDelta = await UpdateApplyService.PrepareDeltaUpdateAsync(
                            update, delta, deltaPath, _updateDownloadCts.Token);
                        _ = BackendLogService.LogEventAsync("UpdateDelta",
                            $"Staged {update.LatestVersionTag} from {delta.Name} ({delta.SizeBytes:N0} bytes) instead of the full package ({update.PackageSizeBytes:N0} bytes).");

                        UpdateBannerTitleText.Text = "Restarting to update";
                        UpdateBannerDetailText.Text = "Saving your work. Axiom will close and reopen automatically—do not relaunch it manually.";
                        await PrepareForUpdateShutdownAsync();
                        UpdateApplyService.LaunchPreparedUpdate(preparedDelta, Environment.ProcessId);
                        await Task.Delay(500);
                        ShutdownAxiomForUpdate();
                        return;
                    }
                    catch (Exception deltaError) when (deltaError is not OperationCanceledException)
                    {
                        await BackendLogService.LogEventAsync("UpdateDelta",
                            $"Delta update not used ({deltaError.Message}); downloading the full package.");
                    }
                }

                if (update.PackageKind == UpdatePackageKind.Zip)
                {
                    UpdateBannerTitleText.Text = $"Downloading Axiom {update.LatestVersionTag}…";
                    UpdateBannerDetailText.Text = "Starting secure download…";
                    var zipProgress = new Progress<double>(percent =>
                        UpdateBannerDetailText.Text = $"{percent:F0}% downloaded · {FormatFileSize(update.PackageSizeBytes)} total");

                    string packagePath = await UpdateCheckService.DownloadPackageAsync(
                        update,
                        zipProgress,
                        _updateDownloadCts.Token);

                    UpdateBannerTitleText.Text = "Preparing update…";
                    UpdateBannerDetailText.Text = "Verifying and staging the new Axiom files.";
                    PreparedUpdate prepared = await UpdateApplyService.PrepareZipUpdateAsync(
                        update,
                        packagePath,
                        _updateDownloadCts.Token);

                    UpdateBannerTitleText.Text = "Restarting to update";
                    UpdateBannerDetailText.Text = "Saving your work. Axiom will close and reopen automatically—do not relaunch it manually.";
                    await PrepareForUpdateShutdownAsync();
                    UpdateApplyService.LaunchPreparedUpdate(prepared, Environment.ProcessId);
                    await Task.Delay(500);
                    ShutdownAxiomForUpdate();
                    return;
                }

                UpdateBannerTitleText.Text = $"Downloading Axiom {update.LatestVersionTag}…";
                UpdateBannerDetailText.Text = "Starting download…";
                var progress = new Progress<double>(percent => UpdateBannerDetailText.Text = $"{percent:F0}% downloaded");

                string installerPath = await UpdateCheckService.DownloadInstallerAsync(
                    update.InstallerDownloadUrl,
                    update.InstallerFileName,
                    progress,
                    CancellationToken.None);

                UpdateBannerTitleText.Text = "Download complete";
                UpdateBannerDetailText.Text = "Launching the installer — Axiom will close.";
                Process.Start(new ProcessStartInfo { FileName = installerPath, UseShellExecute = true });

                await Task.Delay(900);
                ShutdownAxiomCompletely();
            }
            catch (Exception ex)
            {
                await BackendLogService.LogErrorAsync("UpdateDownload", ex);
                UpdateBannerTitleText.Text = "Update download failed";
                UpdateBannerDetailText.Text = "Click to open the release page and download manually.";
                // Keep the original release metadata so the user can retry a transient download
                // or staging failure without restarting Axiom.
                _availableUpdate = update;
                UpdateBannerActionButton.Content = "Try again";
            }
            finally
            {
                _updateDownloadInProgress = false;
                if (UpdateBannerCloseButton != null)
                    UpdateBannerCloseButton.IsEnabled = true;
                if (UpdateBannerActionButton != null)
                    UpdateBannerActionButton.IsEnabled = true;
            }
        }

        private static string FormatFileSize(long bytes)
        {
            if (bytes <= 0)
                return "unknown size";

            string[] units = ["B", "KB", "MB", "GB"];
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return $"{value:0.#} {units[unit]}";
        }

        private void RemoveAttachmentWithAnimation(FrameworkElement chip, string attachmentName)
        {
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            fade.Completed += (_, _) =>
            {
                _chatDocuments.RemoveAll(d => string.Equals(d.Name, attachmentName, StringComparison.OrdinalIgnoreCase));
                RebuildChatDocumentIndex();
                RefreshAttachmentTray();
                SaveCurrentChat();
            };

            var sink = new DoubleAnimation(0, 8, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            chip.BeginAnimation(OpacityProperty, fade);
            if (chip.RenderTransform is TranslateTransform slide)
                slide.BeginAnimation(TranslateTransform.YProperty, sink);
        }

        private void OpenPromptTemplates_Click(object sender, RoutedEventArgs e)
        {
            var categories = _promptTemplates.GroupBy(t => t.Category).OrderBy(g => g.Key).ToList();
            string summary = string.Join("\n\n", categories.Select(g => $"[{g.Key}]\n- " + string.Join("\n- ", g.Select(x => x.Text))));
            string? picked = PromptForText("Prompt Templates", "Paste/edit template text to insert into input. Use Add Custom by prefixing with custom:<category>:<text>", summary);
            if (string.IsNullOrWhiteSpace(picked)) return;

            if (picked.StartsWith("custom:", StringComparison.OrdinalIgnoreCase))
            {
                string payload = picked[7..];
                int idx = payload.IndexOf(':');
                if (idx > 0)
                {
                    string cat = payload[..idx].Trim();
                    string text = payload[(idx + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(cat) && !string.IsNullOrWhiteSpace(text))
                    {
                        _promptTemplates.Add(new PromptTemplateEntry { Category = cat, Text = text, IsCustom = true });
                        SaveChatAdvancedState();
                        InputBox.Text = text;
                    }
                }
                return;
            }

            InputBox.Text = picked;
            InputBox.Focus();
            InputBox.SelectAll();
        }

        private void OpenSystemPromptEditor_Click(object sender, RoutedEventArgs e)
        {
            string presets = string.Join("\n", _systemPromptPresets.Select(p => $"- {p.Name}"));
            string? edited = PromptForText("System Prompt Editor", $"Edit active system prompt.\n\nPresets:\n{presets}\n\nUse preset:<name> to load preset. Use savepreset:<name> to save current text.", SystemPromptBox.Text);
            if (string.IsNullOrWhiteSpace(edited)) return;

            if (edited.StartsWith("preset:", StringComparison.OrdinalIgnoreCase))
            {
                string presetName = edited[7..].Trim();
                var preset = _systemPromptPresets.FirstOrDefault(p => string.Equals(p.Name, presetName, StringComparison.OrdinalIgnoreCase));
                if (preset != null)
                    SystemPromptBox.Text = preset.Prompt;
            }
            else if (edited.StartsWith("savepreset:", StringComparison.OrdinalIgnoreCase))
            {
                string name = edited[11..].Trim();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    _systemPromptPresets.Add(new SystemPromptPresetEntry { Name = name, Prompt = SystemPromptBox.Text, IsBuiltIn = false });
                    SaveChatAdvancedState();
                }
            }
            else
            {
                SystemPromptBox.Text = edited;
            }

            RebuildChatSession();
            SaveChatAdvancedState();
        }

        private void PinMessage_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not ChatMessage msg || !string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                return;

            if (_pinnedMessages.Any(p => p.Content == msg.Content && p.Timestamp == msg.Timestamp))
                return;

            _pinnedMessages.Add(new PinnedMessageEntry { Role = msg.Role, Content = msg.Content, Timestamp = msg.Timestamp });
            msg.IsPinned = true;
            msg.IsCompactionProtected = true;
            msg.Importance = MessageImportance.High;
            SaveChatAdvancedState();
        }

        private void ClearReferences_Click(object sender, RoutedEventArgs e)
        {
            _pinnedMessages.Clear();
            SaveChatAdvancedState();
        }

        private void ExpandReference_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is PinnedMessageEntry p)
            {
                AxiomDialog.Show(p.Content, $"Pinned Message ({p.Timestamp:HH:mm:ss})", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void CopyReference_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is PinnedMessageEntry p)
            {
                try { Clipboard.SetText(p.Content ?? ""); } catch { }
            }
        }

        private void UnpinReference_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is PinnedMessageEntry p)
            {
                _pinnedMessages.Remove(p);
                SaveChatAdvancedState();
            }
        }

        private static ChatMessageState CreateChatMessageState(ChatMessage msg)
        {
            return new ChatMessageState
            {
                Id = msg.Id,
                Role = msg.Role,
                Content = msg.Content,
                ThinkingContent = msg.ThinkingContent,
                ThinkingHeaderText = msg.ThinkingHeaderText,
                ModelLabel = msg.ModelLabel,
                Timestamp = msg.Timestamp,
                Importance = msg.Importance.ToString(),
                IsCompactionProtected = msg.IsCompactionProtected,
                IsCompactionMarker = msg.IsCompactionMarker,
                CompactionSummaries = msg.CompactionSummaries,
                CloudPromptTokens = msg.CloudPromptTokens,
                CloudCompletionTokens = msg.CloudCompletionTokens,
                CloudTotalTokens = msg.CloudTotalTokens,
                CanvasReplyText = msg.CanvasReplyText,
                AttachedImageSources = msg.AttachedImageSources?.ToList() ?? new List<string>()
            };
        }

        private static ChatMessage CreateChatMessageFromState(ChatMessageState state)
        {
            return new ChatMessage(state.Role, state.Content)
            {
                Id = state.Id,
                ThinkingContent = state.ThinkingContent,
                ThinkingHeaderText = string.IsNullOrWhiteSpace(state.ThinkingHeaderText) ? "Thinking" : state.ThinkingHeaderText,
                ModelLabel = state.ModelLabel,
                Timestamp = state.Timestamp,
                Importance = Enum.TryParse<MessageImportance>(state.Importance, out var importance) ? importance : MessageImportance.Low,
                IsCompactionProtected = state.IsCompactionProtected,
                CloudPromptTokens = state.CloudPromptTokens,
                CloudCompletionTokens = state.CloudCompletionTokens,
                CloudTotalTokens = state.CloudTotalTokens,
                CanvasReplyText = state.CanvasReplyText,
                AttachedImageSources = state.AttachedImageSources?.ToList() ?? new List<string>()
            };
        }

        private string BuildBranchActionLabel(string prefix, string content)
        {
            string firstLine = (content ?? string.Empty)
                .Replace("\r\n", "\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.Length > 0) ?? "Branch";
            string label = string.IsNullOrWhiteSpace(prefix) ? firstLine : $"{prefix}: {firstLine}";
            return label.Length > 32 ? label[..32] + "..." : label;
        }

        private async Task<ChatBranch?> ForkActiveConversationForResendAsync(int prefixMessageCount, int forkMessageIndex, string label)
        {
            if (_isProcessing)
            {
                ShowTransientStatus("Wait for the current response to finish first.");
                return null;
            }

            prefixMessageCount = Math.Clamp(prefixMessageCount, 0, _chatMessages.Count);
            await PersistCurrentChatSessionAsync();

            var branch = new ChatBranch
            {
                Name = string.IsNullOrWhiteSpace(label) ? $"Branch {_branches.Count}" : label,
                ForkMessageIndex = Math.Max(0, forkMessageIndex),
                Messages = _chatMessages
                    .Take(prefixMessageCount)
                    .Where(m => !IsNormalChatNotificationRole(m.Role))
                    .Select(CreateChatMessageState)
                    .ToList()
            };

            _branches.Add(branch);
            _activeBranchId = branch.Id;
            LoadMessagesFromBranch(branch);
            RefreshBranchNavigator();
            SaveChatAdvancedState();
            ShowTransientStatus($"Created branch '{branch.Name}'.");

            if (!_cloudModeActive)
            {
                await RebuildChatSessionFromMessagesAsync(CancellationToken.None);
                _ = TrySaveKvStateAsync(GetBranchKvStatePath(branch.Id), CancellationToken.None);
            }

            return branch;
        }

        private void LoadMessagesFromBranch(ChatBranch branch)
        {
            _chatMessages.Clear();
            foreach (var m in branch.Messages)
            {
                if (IsNormalChatNotificationRole(m.Role))
                    continue;

                _chatMessages.Add(CreateChatMessageFromState(m));
            }

            UpdateTokenUsageIndicator();
            UpdateNormalChatChrome();
            ScrollChatToEnd(resume: true);
        }

        private async void RegenerateMessage_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not ChatMessage msg)
                return;

            int assistantIndex = _chatMessages.IndexOf(msg);
            if (assistantIndex < 0 || !string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                return;

            int userIndex = FindPreviousUserMessageIndex(assistantIndex);
            if (userIndex < 0)
            {
                ShowTransientStatus("No user message found to regenerate from.");
                return;
            }

            string userMessage = _chatMessages[userIndex].Content ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userMessage))
                return;

            if (await ForkActiveConversationForResendAsync(userIndex, userIndex, BuildBranchActionLabel("Regenerate", userMessage)) == null)
                return;

            await SendUserMessageFromInputAsync(userMessage);
        }

        private async void EditResendMessage_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not ChatMessage msg)
                return;

            int userIndex = _chatMessages.IndexOf(msg);
            if (userIndex < 0 || !string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase))
                return;

            string? edited = PromptForText("Edit & Resend", "Edit the message, then resend it on a new branch.", msg.Content ?? string.Empty);
            if (string.IsNullOrWhiteSpace(edited))
                return;

            if (await ForkActiveConversationForResendAsync(userIndex, userIndex, BuildBranchActionLabel("Edit", edited)) == null)
                return;

            await SendUserMessageFromInputAsync(edited.Trim());
        }

        private async void RetryOtherCloudModel_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not ChatMessage msg)
                return;

            if (!_cloudModeActive || !_openRouterChatService.HasValidKey)
            {
                ShowTransientStatus("Retry with other model is available in cloud mode.");
                return;
            }

            int assistantIndex = _chatMessages.IndexOf(msg);
            if (assistantIndex < 0 || !string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                return;

            int userIndex = FindPreviousUserMessageIndex(assistantIndex);
            if (userIndex < 0)
            {
                ShowTransientStatus("No user message found to retry.");
                return;
            }

            string userMessage = _chatMessages[userIndex].Content ?? string.Empty;
            if (string.IsNullOrWhiteSpace(userMessage))
                return;

            string alternateModelId = ResolveOtherCloudModelId(msg.ModelLabel);
            string alternateLabel = _openRouterChatService.ResolveModelLabel(alternateModelId);
            if (await ForkActiveConversationForResendAsync(userIndex, userIndex, BuildBranchActionLabel($"Retry {alternateLabel}", userMessage)) == null)
                return;

            await SendUserMessageFromInputAsync(userMessage, alternateModelId);
        }

        private int FindPreviousUserMessageIndex(int startIndex)
        {
            for (int i = Math.Min(startIndex - 1, _chatMessages.Count - 1); i >= 0; i--)
            {
                if (string.Equals(_chatMessages[i].Role, "user", StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return -1;
        }

        private string ResolveOtherCloudModelId(string? previousModelLabel)
        {
            if (string.Equals(previousModelLabel, OpenRouterChatService.Edios15ModelLabel, StringComparison.OrdinalIgnoreCase)
                || string.Equals(previousModelLabel, "Eidos 1", StringComparison.OrdinalIgnoreCase))
                return OpenRouterChatService.DeepSeekV4F1017ModelId;

            if (string.Equals(previousModelLabel, OpenRouterChatService.Hepha25CoderModelLabel, StringComparison.OrdinalIgnoreCase)
                || string.Equals(previousModelLabel, "Hepha 1", StringComparison.OrdinalIgnoreCase))
                return OpenRouterChatService.DeepSeekV4F1017ModelId;

            if (string.Equals(previousModelLabel, OpenRouterChatService.DeepSeekV4F1017ModelLabel, StringComparison.OrdinalIgnoreCase))
                return OpenRouterChatService.Hepha25CoderModelId;

            if (string.Equals(_selectedOpenRouterModelId, OpenRouterChatService.Edios15ModelId, StringComparison.OrdinalIgnoreCase))
                return OpenRouterChatService.Hepha25CoderModelId;

            return string.Equals(_selectedOpenRouterModelId, OpenRouterChatService.Hepha25CoderModelId, StringComparison.OrdinalIgnoreCase)
                ? OpenRouterChatService.DeepSeekV4F1017ModelId
                : OpenRouterChatService.Edios15ModelId;
        }

        private void BranchMessage_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not ChatMessage msg)
                return;

            int idx = _chatMessages.IndexOf(msg);
            if (idx < 0) return;

            string label = _chatMessages.Skip(idx + 1).FirstOrDefault(m => m.Role == "user")?.Content ?? "Branch";
            if (label.Length > 24) label = label[..24] + "...";

            var branch = new ChatBranch
            {
                Name = string.IsNullOrWhiteSpace(label) ? $"Branch {_branches.Count}" : label,
                ForkMessageIndex = idx,
                Messages = _chatMessages.Take(idx + 1).Select(CreateChatMessageState).ToList()
            };
            _branches.Add(branch);
            _activeBranchId = branch.Id;
            RefreshBranchNavigator();
            SaveChatAdvancedState();
            ShowTransientStatus($"Created branch '{branch.Name}'.");
            _ = CloneKvStateForBranchAsync(branch.Id);
        }

        private async void BranchNavigatorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (BranchNavigatorCombo.SelectedItem is not ChatBranch branch)
                return;

            await PersistCurrentChatSessionAsync();
            _activeBranchId = branch.Id;
            LoadMessagesFromBranch(branch);

            await TryLoadKvStateForBranchAsync(branch.Id, CancellationToken.None);

            UpdateTokenUsageIndicator();
            SaveChatAdvancedState();
        }

        private void LoadThemePreference()
        {
            string themeSetting = _database?.GetSetting("theme") ?? "";
            _isDarkMode = string.IsNullOrEmpty(themeSetting) || themeSetting == "dark";
        }

        private void InitializeTheme()
        {
            if (_isDarkMode)
                ApplyDarkMode();
            else
                ApplyLightMode();
        }

        private void ApplyDarkMode()
        {
            try
            {
                _isDarkMode = true;
                if (_database != null)
                {
                    _database.SaveSetting("theme", "dark");
                }
                this.Background = (Brush)Application.Current.Resources["NotebookBackgroundBrush"];
                // Theme toggle button removed from UI
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ApplyDarkMode error: {ex.Message}");
            }
        }

        private void ApplyLightMode()
        {
            try
            {
                _isDarkMode = false;
                if (_database != null)
                {
                    _database.SaveSetting("theme", "light");
                }
                this.Background = (Brush)Application.Current.Resources["NotebookBackgroundBrush"];
                // Theme toggle button removed from UI
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ApplyLightMode error: {ex.Message}");
            }
        }

        private void SetDarkMode_Click(object sender, RoutedEventArgs e) => ApplyDarkMode();
        private void SetLightMode_Click(object sender, RoutedEventArgs e) => ApplyLightMode();

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            if (_isSettingsAnimating)
                return;

            bool shouldShow = SettingsPanel.Visibility != Visibility.Visible;
            AnimateSettingsPanel(shouldShow);

            if (shouldShow)
            {
                _ = EnsureOpenRouterUsageLoadedAsync();
                ShowSettingsPage("Inference");
                RefreshMcpConnectorsUi();
                RefreshAppDataProfileLabel();
            }
        }

        /// <summary>Opens Settings on one page and puts the cursor in the given field.</summary>
        private void OpenSettingsAt(string page, Control? focusTarget = null)
        {
            if (SettingsPanel.Visibility != Visibility.Visible && !_isSettingsAnimating)
            {
                AnimateSettingsPanel(true);
                _ = EnsureOpenRouterUsageLoadedAsync();
                RefreshMcpConnectorsUi();
                RefreshAppDataProfileLabel();
            }

            ShowSettingsPage(page);
            if (focusTarget != null)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    focusTarget.BringIntoView();
                    focusTarget.Focus();
                }, System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        private void RefreshAppDataProfileLabel()
        {
            if (AppDataProfilePathText == null)
                return;

            AppDataProfilePathText.Text =
                $"Profile: {AppDataPaths.ProfileLabel}\nFolder: {AppDataPaths.Root}\n" +
                "Published packages never include this folder.";
        }

        private void OpenLocalAppDataFolderButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(AppDataPaths.Root);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{AppDataPaths.Root}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AxiomDialog.Show(
                    "Could not open the data folder:\n" + ex.Message,
                    "Open data folder",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private void ResetLocalAppDataButton_Click(object sender, RoutedEventArgs e)
        {
            MessageBoxResult confirm = AxiomDialog.Show(
                "This permanently deletes chats, Workplace sessions, menu/settings values, connectors, API keys, and caches " +
                "for this app profile only:\n\n" + AppDataPaths.Root +
                "\n\nIt does not modify the installed/published app files. Other profiles (for example Axiom-Dev vs Axiom) are left alone." +
                "\n\nAxiom will close after reset so the next launch is clean. Continue?",
                "Reset all local app data",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
                return;

            if (!AppDataPaths.TryResetAllLocalData(out string? error))
            {
                AxiomDialog.Show(
                    "Could not fully reset local data:\n" + (error ?? "Unknown error") +
                    "\n\nClose Axiom and delete the folder manually if needed.",
                    "Reset failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            AxiomDialog.Show(
                "Local app data was cleared (chats, Workplace, settings/menu state, connectors, keys, caches). " +
                "Axiom will now exit — open it again for a fresh start.",
                "Reset complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            ShutdownAxiomCompletely();
        }

        private void SettingsNavButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not string page)
                return;
            ShowSettingsPage(page);
            if (string.Equals(page, "Connectors", StringComparison.OrdinalIgnoreCase))
                RefreshMcpConnectorsUi();
        }

        private void ShowSettingsPage(string page)
        {
            SettingsContentScrollViewer.ScrollToTop();
            string key = (page ?? "Inference").Trim();
            if (SettingsPageInference != null)
                SettingsPageInference.Visibility = string.Equals(key, "Inference", StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible : Visibility.Collapsed;
            if (SettingsPageCloud != null)
                SettingsPageCloud.Visibility = string.Equals(key, "Cloud", StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible : Visibility.Collapsed;
            if (SettingsPageConnectors != null)
                SettingsPageConnectors.Visibility = string.Equals(key, "Connectors", StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible : Visibility.Collapsed;
            if (SettingsPageGeneral != null)
                SettingsPageGeneral.Visibility = string.Equals(key, "General", StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible : Visibility.Collapsed;
            if (SettingsPageUsage != null)
                SettingsPageUsage.Visibility = string.Equals(key, "Usage", StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible : Visibility.Collapsed;
            if (SettingsPageProfile != null)
                SettingsPageProfile.Visibility = string.Equals(key, "Profile", StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Visible : Visibility.Collapsed;

            bool isGeneralOrProfile = string.Equals(key, "General", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "Profile", StringComparison.OrdinalIgnoreCase);

            HighlightSettingsNavButton(SettingsNavInferenceButton, string.Equals(key, "Inference", StringComparison.OrdinalIgnoreCase));
            HighlightSettingsNavButton(SettingsNavCloudButton, string.Equals(key, "Cloud", StringComparison.OrdinalIgnoreCase));
            HighlightSettingsNavButton(SettingsNavConnectorsButton, string.Equals(key, "Connectors", StringComparison.OrdinalIgnoreCase));
            HighlightSettingsNavButton(SettingsNavGeneralButton, isGeneralOrProfile);
            HighlightSettingsNavButton(SettingsNavUsageButton, string.Equals(key, "Usage", StringComparison.OrdinalIgnoreCase));

            if (isGeneralOrProfile)
                RefreshUserProfileUi();
            if (string.Equals(key, "Cloud", StringComparison.OrdinalIgnoreCase))
                _ = RefreshAxiomSubscriptionAsync();
            if (string.Equals(key, "Usage", StringComparison.OrdinalIgnoreCase))
            {
                RenderAxiomUsageUi(_lastAxiomSubscriptionStatus);
                _ = RefreshAxiomSubscriptionAsync();
            }
        }

        private void OpenYourProfileButton_Click(object sender, RoutedEventArgs e)
            => ShowSettingsPage("Profile");

        private void BackToGeneralSettings_Click(object sender, RoutedEventArgs e)
            => ShowSettingsPage("General");

        private void EditProfileName_Click(object sender, RoutedEventArgs e)
        {
            string current = UserProfileStatsService.Shared.GetSummary().DisplayName;
            string? entered = PromptForText("Your Name", "Enter your display name for Axiom Profile:", current);
            if (entered == null)
                return;
            UserProfileStatsService.Shared.SetDisplayName(entered);
            RefreshUserProfileUi();
        }

        private void ProfileModeButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string modeStr)
                return;

            _activeProfileViewMode = modeStr switch
            {
                "Weekly" => TokenActivityViewMode.Weekly,
                "Cumulative" => TokenActivityViewMode.Cumulative,
                _ => TokenActivityViewMode.Daily
            };
            RefreshUserProfileUi();
        }

        private void RefreshUserProfileUi()
        {
            if (ProfileDisplayNameText == null || ProfileHeatmapGrid == null)
                return;

            UserProfileSummary summary = UserProfileStatsService.Shared.GetSummary(DateTime.Now);
            if (ProfileCardTitleText != null)
                ProfileCardTitleText.Text = summary.DisplayName;
            if (ProfileCardSubtitleText != null)
                ProfileCardSubtitleText.Text = $"{summary.FormattedLifetimeTokens} lifetime tokens · {summary.CurrentStreakDays} day streak";

            ProfileDisplayNameText.Text = summary.DisplayName;
            if (ProfileLifetimeTokensText != null)
                ProfileLifetimeTokensText.Text = summary.FormattedLifetimeTokens;
            if (ProfileLongestStreakText != null)
                ProfileLongestStreakText.Text = $"{summary.LongestStreakDays} days";
            if (ProfileCurrentStreakText != null)
                ProfileCurrentStreakText.Text = $"{summary.CurrentStreakDays} days";

            HighlightProfileModeButton(ProfileModeDailyButton, _activeProfileViewMode == TokenActivityViewMode.Daily);
            HighlightProfileModeButton(ProfileModeWeeklyButton, _activeProfileViewMode == TokenActivityViewMode.Weekly);
            HighlightProfileModeButton(ProfileModeCumulativeButton, _activeProfileViewMode == TokenActivityViewMode.Cumulative);

            AppThemePalette palette = AppTheme.Current;
            Color emptyColor = ParseHexColorOrDefault(palette.Surface, Color.FromRgb(0x21, 0x1F, 0x1D));
            Color accentColor = ParseHexColorOrDefault(palette.Accent, Color.FromRgb(0xB8, 0x92, 0x4A));
            SolidColorBrush[] levelBrushes =
            [
                new(BlendRgb(emptyColor, Colors.White, 0.04)),
                new(BlendRgb(emptyColor, accentColor, 0.30)),
                new(BlendRgb(emptyColor, accentColor, 0.52)),
                new(BlendRgb(emptyColor, accentColor, 0.76)),
                new(accentColor)
            ];
            foreach (var b in levelBrushes)
                b.Freeze();

            TokenHeatmapGrid grid = UserProfileStatsService.Shared.BuildHeatmap(_activeProfileViewMode, DateTime.Now, 52);
            ProfileHeatmapGrid.Children.Clear();
            ProfileHeatmapGrid.Columns = grid.Weeks;
            ProfileHeatmapGrid.Rows = grid.DaysPerWeek;

            for (int day = 0; day < grid.DaysPerWeek; day++)
            {
                for (int week = 0; week < grid.Weeks; week++)
                {
                    int idx = week * grid.DaysPerWeek + day;
                    TokenHeatmapCell cell = idx < grid.Cells.Count
                        ? grid.Cells[idx]
                        : new TokenHeatmapCell(DateTime.Today, 0, 0, string.Empty);
                    int level = Math.Clamp(cell.IntensityLevel, 0, 4);
                    ProfileHeatmapGrid.Children.Add(new Border
                    {
                        Width = 10,
                        Height = 10,
                        Margin = new Thickness(1.5),
                        CornerRadius = new CornerRadius(2.5),
                        Background = levelBrushes[level],
                        ToolTip = string.IsNullOrWhiteSpace(cell.TooltipText) ? null : cell.TooltipText
                    });
                }
            }

            if (ProfileMonthLabelsGrid != null)
            {
                ProfileMonthLabelsGrid.Children.Clear();
                ProfileMonthLabelsGrid.ColumnDefinitions.Clear();
                for (int week = 0; week < grid.Weeks; week++)
                    ProfileMonthLabelsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                for (int week = 0; week < grid.MonthLabels.Count && week < grid.Weeks; week++)
                {
                    string month = grid.MonthLabels[week];
                    if (string.IsNullOrEmpty(month))
                        continue;
                    var tb = new TextBlock
                    {
                        Text = month,
                        FontSize = 9.5,
                        LineHeight = double.NaN,
                        Foreground = AppBrushCache.Get(palette.TextMuted)
                    };
                    Grid.SetColumn(tb, week);
                    Grid.SetColumnSpan(tb, Math.Min(4, grid.Weeks - week));
                    ProfileMonthLabelsGrid.Children.Add(tb);
                }
            }
        }

        private static void HighlightProfileModeButton(Button? button, bool active)
        {
            if (button == null)
                return;
            AppThemePalette palette = AppTheme.Current;
            button.Background = active ? AppBrushCache.Get(palette.Surface) : Brushes.Transparent;
            button.Foreground = AppBrushCache.Get(active ? palette.Text : palette.TextMuted);
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        private static Color ParseHexColorOrDefault(string? hex, Color fallback)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(hex) && ColorConverter.ConvertFromString(hex) is Color c)
                    return c;
            }
            catch { }
            return fallback;
        }

        private static Color BlendRgb(Color a, Color b, double amount)
        {
            double t = Math.Clamp(amount, 0, 1);
            return Color.FromRgb(
                (byte)Math.Round(a.R + (b.R - a.R) * t),
                (byte)Math.Round(a.G + (b.G - a.G) * t),
                (byte)Math.Round(a.B + (b.B - a.B) * t));
        }

        private static void HighlightSettingsNavButton(Button? button, bool selected)
        {
            if (button == null)
                return;
            button.Background = AppTheme.Brush(selected ? "#2A241B" : "Transparent");
            button.Foreground = AppTheme.Brush(selected ? "#F5D591" : "#B0A89F");
            button.BorderBrush = Brushes.Transparent;
            button.BorderThickness = new Thickness(0);
        }

        private void LoadCouncilNotificationSetting()
        {
            _isLoadingCouncilNotificationSetting = true;
            try
            {
                string stored = _database?.GetSetting("workplace_completion_notifications") ?? string.Empty;
                CouncilCompletionToastToggle.IsChecked = !string.Equals(stored, "false", StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                _isLoadingCouncilNotificationSetting = false;
            }
        }

        private void CouncilCompletionToastToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoadingCouncilNotificationSetting || _database is null)
                return;

            _database.SaveSetting(
                "workplace_completion_notifications",
                CouncilCompletionToastToggle.IsChecked == true ? "true" : "false");
        }

        private void WorkplaceCouncilRunFinished(string message)
        {
            if (CouncilCompletionToastToggle.IsChecked == true)
                WindowsToastNotificationService.ShowWorkplaceCompletionIfInactive(message);
            if (_isHiddenInSystemTray)
                _ = OptimizeBackgroundResourcesAsync();
        }

        private void AnimateSettingsPanel(bool show)
        {
            _isSettingsAnimating = true;

            if (show)
            {
                WorkplaceViewControl?.CloseAllPopups();
                CloseMcpMentionPopup();
                if (UnifiedTitleBar != null)
                    UnifiedTitleBar.IsHitTestVisible = false;
                if (SidebarBorder != null)
                    SidebarBorder.IsHitTestVisible = false;
                if (ContentContainer != null)
                    ContentContainer.IsHitTestVisible = false;
                WorkplaceViewControl?.SetNativePreviewSuppressedForOverlay(true);
                SettingsPanel.Visibility = Visibility.Visible;
            }

            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            var opacityAnimation = new DoubleAnimation
            {
                Duration = TimeSpan.FromMilliseconds(180),
                From = show ? 0 : 1,
                To = show ? 1 : 0,
                EasingFunction = ease
            };

            var slideAnimation = new DoubleAnimation
            {
                Duration = TimeSpan.FromMilliseconds(180),
                From = show ? 28 : 0,
                To = show ? 0 : 28,
                EasingFunction = ease
            };

            var storyboard = new Storyboard();
            storyboard.Children.Add(opacityAnimation);
            storyboard.Children.Add(slideAnimation);

            Storyboard.SetTarget(opacityAnimation, SettingsPanel);
            Storyboard.SetTargetProperty(opacityAnimation, new PropertyPath(UIElement.OpacityProperty));
            Storyboard.SetTarget(slideAnimation, SettingsPanelCard);
            Storyboard.SetTargetProperty(slideAnimation, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.X)"));

            storyboard.Completed += (_, _) =>
            {
                if (!show)
                {
                    SettingsPanel.Visibility = Visibility.Collapsed;
                    if (UnifiedTitleBar != null)
                        UnifiedTitleBar.IsHitTestVisible = true;
                    if (SidebarBorder != null)
                        SidebarBorder.IsHitTestVisible = true;
                    if (ContentContainer != null)
                        ContentContainer.IsHitTestVisible = true;
                    WorkplaceViewControl?.SetNativePreviewSuppressedForOverlay(false);
                }

                _isSettingsAnimating = false;
            };

            storyboard.Begin();
        }

        private void NewChat_Click(object sender, RoutedEventArgs e)
        {
            // Stop any in-flight generation first: the executor reset below must not race
            // an active decode, and the cancelled turn's cleanup path resets safely under
            // the decode gate.
            if (_cancellationTokenSource != null && !_cancellationTokenSource.IsCancellationRequested)
            {
                try { _cancellationTokenSource.Cancel(); } catch { }
            }

            // Pressing New chat while already on an empty new chat used to add another empty
            // "New chat" row each time (UI test 2026-11-25); the rows could not be told apart.
            // Stay on the empty chat instead.
            if (ReferenceEquals(sender, NewChatButton)
                && _currentChatId > 0
                && _chatMessages.Count == 0
                && _chatDocuments.Count == 0
                && _chatNames.TryGetValue(_currentChatId, out string? currentName)
                && string.Equals(currentName, "New chat", StringComparison.Ordinal))
            {
                if (!string.IsNullOrEmpty(ChatHistorySearchBox.Text))
                    ChatHistorySearchBox.Text = string.Empty;
                InputBox.Focus();
                return;
            }

            _chatCounter++;
            _currentChatId = _chatCounter;
            string chatName = "New chat";

            _chatMessages.Clear();
            _chatDocuments.Clear();
            _documentRetriever.ClearChunks();
            ResetNormalProjectCanvas();
            RefreshAttachmentTray();
            SetRandomEmptyChatGreeting();
            _chatContent[_currentChatId] = "";
            _chatNames[_currentChatId] = chatName;
            RefreshTitleBarChatTitle();

            // Start each new chat with a fresh branch lineage to avoid cross-topic KV bleed.
            _branches.Clear();
            _activeBranchId = Guid.Empty;
            InitializeBranchingIfEmpty();
            RefreshBranchNavigator();

            if (_model != null && _activeModelParams != null)
            {
                _ = ResetExecutorContextAsync(CancellationToken.None);
            }

            // SQLite write off the UI thread — DatabaseService serializes internally.
            int chatIdForDb = _currentChatId;
            _ = Task.Run(() => _database?.SaveChat(chatIdForDb, chatName, ""));

            // Register in the JSON index immediately so the chat survives a restart
            // even if the user closes before sending any messages.
            if (_jsonPersistence != null)
            {
                int idToRegister = _currentChatId;
                string nameToRegister = chatName;
                _ = Task.Run(() => _jsonPersistence.SaveChat(new ChatSession(nameToRegister)
                {
                    Id = idToRegister,
                    Name = nameToRegister,
                    CreatedAt = DateTime.Now,
                    UpdatedAt = DateTime.Now
                }));
            }

            if (!string.IsNullOrEmpty(ChatHistorySearchBox.Text))
                ChatHistorySearchBox.Text = string.Empty;
            RebuildNormalChatHistoryUi();
            InputBox.Focus();
            UpdateNormalChatChrome();
        }

        private void SetRandomEmptyChatGreeting()
        {
            if (EmptyChatGreetings.Length == 0)
                return;

            if (FindName("EmptyChatGreetingText") is TextBlock emptyChatGreetingText)
                emptyChatGreetingText.Text = EmptyChatGreetings[new Random().Next(EmptyChatGreetings.Length)];

            UpdateEmptyChatGreetingVisibility();
        }

        private void UpdateEmptyChatGreetingVisibility()
        {
            if (FindName("EmptyChatGreetingPanel") is not StackPanel emptyChatGreetingPanel)
                return;

            bool isEmptyChat = _chatMessages.Count == 0;
            emptyChatGreetingPanel.Visibility = isEmptyChat
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (EmptyChatLogoImage != null)
                EmptyChatLogoImage.Visibility = isEmptyChat && _emptyChatLogoSource != null
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            UpdateNormalChatChrome();
        }

        private void InitializeWorkplaceChats()
        {
            if (_loadedPersistedWorkplaceChats && _workplaceChats.Count > 0)
            {
                int idToLoad = _currentWorkplaceChatId > 0 && _workplaceChats.ContainsKey(_currentWorkplaceChatId)
                    ? _currentWorkplaceChatId
                    : _workplaceChats.Keys.OrderBy(k => k).First();
                RebuildWorkplaceHistoryUi();
                LoadWorkplaceChat(idToLoad, _workplaceChatNames.TryGetValue(idToLoad, out var savedName) ? savedName : "New session");
                return;
            }

            _workplaceChatCounter = 1;
            _currentWorkplaceChatId = 1;
            WorkplaceSessionSnapshot initialSnapshot = WorkplaceViewControl.CaptureSnapshot();
            initialSnapshot.SessionTitle = "New session";
            initialSnapshot.UpdatedAt = DateTime.Now;
            _workplaceChats[_currentWorkplaceChatId] = initialSnapshot;
            _workplaceChatNames[_currentWorkplaceChatId] = "New session";
            _workplaceUpdatedAt[_currentWorkplaceChatId] = initialSnapshot.UpdatedAt;
            _workplaceProjectFolders[_currentWorkplaceChatId] = initialSnapshot.ProjectFolderPath ?? string.Empty;
            RebuildWorkplaceHistoryUi();
        }

        private async void NewWorkplace_Click(object sender, RoutedEventArgs e)
            => await CreateWorkplaceInProjectAsync(null);

        private async Task CreateWorkplaceInProjectAsync(string? projectFolder)
        {
            SaveCurrentWorkplaceChat();

            _workplaceChatCounter++;
            _currentWorkplaceChatId = _workplaceChatCounter;
            string cleanFolder = projectFolder?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(cleanFolder))
                AddPinnedProjectFolder(cleanFolder);

            string name = "New session";
            WorkplaceViewControl.ResetWorkspaceSession(cleanFolder);
            WorkplaceSessionSnapshot snap = WorkplaceViewControl.CaptureSnapshot();
            snap.SessionTitle = name;
            snap.ProjectFolderPath = cleanFolder;
            snap.UpdatedAt = DateTime.Now;

            _workplaceChats[_currentWorkplaceChatId] = snap;
            _workplaceChatNames[_currentWorkplaceChatId] = name;
            _workplaceProjectFolders[_currentWorkplaceChatId] = cleanFolder;
            _workplaceUpdatedAt[_currentWorkplaceChatId] = snap.UpdatedAt;
            RebuildWorkplaceHistoryUi();

            // Await the save so the new workplace is guaranteed to persist even if
            // a background chat save holds the coordinated-persistence gate right now.
            await QueueCoordinatedChatPersistenceAsync(false, false, true, false);
        }

        private async Task DeleteWorkplaceAsync(int deleteId)
        {
            if (deleteId < 0 || !_workplaceChats.ContainsKey(deleteId))
                return;

            if (WorkplaceViewControl.IsAgentRunActive && deleteId == _currentWorkplaceChatId)
            {
                ShowTransientStatus("Stop the running task before deleting this session.");
                return;
            }

            bool deletingCurrent = deleteId == _currentWorkplaceChatId;
            string deletedName = _workplaceChatNames.TryGetValue(deleteId, out string? oldName) ? oldName : "Session";
            _workplaceChats.Remove(deleteId);
            _workplaceChatNames.Remove(deleteId);
            _workplaceProjectFolders.Remove(deleteId);
            _workplaceUpdatedAt.Remove(deleteId);

            if (!deletingCurrent)
            {
                RebuildWorkplaceHistoryUi();
                await QueueCoordinatedChatPersistenceAsync(false, false, true, false);
                ShowTransientStatus($"Deleted {deletedName}");
                return;
            }

            // Deleting the last session leaves a fresh, empty one, the way a new install starts.
            if (_workplaceChats.Count == 0)
            {
                _currentWorkplaceChatId = -1;
                await CreateWorkplaceInProjectAsync(null);
                ShowTransientStatus($"Deleted {deletedName}");
                return;
            }

            // CRITICAL: Invalidate _currentWorkplaceChatId BEFORE calling LoadWorkplaceChat.
            // LoadWorkplaceChat calls SaveCurrentWorkplaceChat() at its top, which does
            // _workplaceChats[_currentWorkplaceChatId] = CaptureSnapshot(). Without this
            // guard the just-deleted entry would be silently re-added to the dict and
            // persisted, causing it to reappear on the next run.
            _currentWorkplaceChatId = -1;

            int next = _workplaceChats.Keys.OrderBy(k => k).First();
            string nextName = _workplaceChatNames.TryGetValue(next, out string? n) ? n : "New session";
            LoadWorkplaceChat(next, nextName);
            RebuildWorkplaceHistoryUi();

            // Await the save so the deletion is guaranteed to be persisted immediately.
            await QueueCoordinatedChatPersistenceAsync(false, false, true, false);
            ShowTransientStatus($"Deleted {deletedName}");
        }

        private void AddWorkplaceToHistory(string name, int workplaceId)
            => RebuildWorkplaceHistoryUi();

        private void RebuildWorkplaceHistoryUi()
        {
            if (WorkplaceHistoryStack == null)
                return;

            WorkplaceHistoryStack.Children.Clear();
            WorkplaceProjectsStack?.Children.Clear();
            _activeWorkplaceButton = null;

            var orderedIds = _workplaceChats.Keys
                .OrderByDescending(id => _workplaceUpdatedAt.TryGetValue(id, out DateTime dt) ? dt : DateTime.MinValue)
                .ThenByDescending(id => id)
                .ToList();

            var knownFolders = new List<string>();
            foreach (string pinned in _pinnedProjectFolders)
            {
                if (!string.IsNullOrWhiteSpace(pinned) && !knownFolders.Any(f => string.Equals(f, pinned, StringComparison.OrdinalIgnoreCase)))
                    knownFolders.Add(pinned);
            }
            foreach (int id in orderedIds)
            {
                if (_workplaceProjectFolders.TryGetValue(id, out string? folder) && !string.IsNullOrWhiteSpace(folder)
                    && !knownFolders.Any(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)))
                {
                    knownFolders.Add(folder);
                }
            }

            if (WorkplaceProjectsStack != null)
            {
                foreach (string folder in knownFolders)
                {
                    var folderSessions = orderedIds
                        .Where(id => _workplaceProjectFolders.TryGetValue(id, out string? f) && string.Equals(f, folder, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (_hideEmptyProjectFolders && folderSessions.Count == 0)
                        continue;
                    WorkplaceProjectsStack.Children.Add(CreateProjectGroupElement(folder, folderSessions));
                }
            }

            var unscopedIds = orderedIds
                .Where(id => !_workplaceProjectFolders.TryGetValue(id, out string? f) || string.IsNullOrWhiteSpace(f))
                .ToList();
            foreach (int id in unscopedIds)
            {
                string title = _workplaceChatNames.TryGetValue(id, out string? n) ? n : "New session";
                DateTime updated = _workplaceUpdatedAt.TryGetValue(id, out DateTime dt) ? dt : DateTime.Now;
                WorkplaceHistoryStack.Children.Add(CreateWorkplaceTreeRow(id, title, updated, indentLeft: 2));
            }

            RefreshWorkplaceHistoryActions();
        }

        private void RefreshWorkplaceHistoryActions()
        {
            ApplyWorkplaceSearchFilter();
        }

        private void SetActiveWorkplaceButton(Button button)
        {
            SetSidebarItemActive(_activeWorkplaceButton, button);
            _activeWorkplaceButton = button;
        }

        private void SaveCurrentWorkplaceChat()
        {
            if (_currentWorkplaceChatId < 0)
                return;

            WorkplaceSessionSnapshot snapshot = WorkplaceViewControl.CaptureSnapshot();
            if (!string.IsNullOrWhiteSpace(snapshot.SessionTitle) && !WorkplaceSessionTitleGenerator.IsPlaceholderName(snapshot.SessionTitle))
                _workplaceChatNames[_currentWorkplaceChatId] = snapshot.SessionTitle;
            else if (_workplaceChatNames.TryGetValue(_currentWorkplaceChatId, out string? existingName) && !string.IsNullOrWhiteSpace(existingName))
                snapshot.SessionTitle = existingName;
            else
            {
                snapshot.SessionTitle = "New session";
                _workplaceChatNames[_currentWorkplaceChatId] = "New session";
            }

            _workplaceChats[_currentWorkplaceChatId] = snapshot;
            _workplaceProjectFolders[_currentWorkplaceChatId] = snapshot.ProjectFolderPath ?? string.Empty;
            _workplaceUpdatedAt[_currentWorkplaceChatId] = snapshot.UpdatedAt == default ? DateTime.Now : snapshot.UpdatedAt;
            AddPinnedProjectFolder(snapshot.ProjectFolderPath);
        }

        private void WorkplaceView_SessionMetadataChanged(string sessionTitle, string projectFolderPath)
        {
            if (_currentWorkplaceChatId < 0)
                return;

            if (!string.IsNullOrWhiteSpace(sessionTitle))
                _workplaceChatNames[_currentWorkplaceChatId] = sessionTitle;
            _workplaceProjectFolders[_currentWorkplaceChatId] = projectFolderPath ?? string.Empty;
            _workplaceUpdatedAt[_currentWorkplaceChatId] = DateTime.Now;
            AddPinnedProjectFolder(projectFolderPath);
            RebuildWorkplaceHistoryUi();
            _ = QueueCoordinatedChatPersistenceAsync(false, false, true, false);
        }

        private void LoadWorkplaceChat(int workplaceId, string workplaceName)
        {
            SaveCurrentWorkplaceChat();

            if (!_workplaceChats.TryGetValue(workplaceId, out var snapshot))
                return;

            _currentWorkplaceChatId = workplaceId;
            WorkplaceViewControl.RestoreSnapshot(snapshot);
            RebuildWorkplaceHistoryUi();

            ShowTransientStatus($"Loaded {workplaceName}");
        }

        private void AddChatToHistory(string chatName, int chatId)
        {
            bool pinned = _pinnedChatIds.Contains(chatId);
            Button chatButton = CreateSidebarItem(chatName, chatId, pinned,
            [
                new SidebarMenuAction("Rename", "\uE8AC", RenameChatMenuItem_Click, chatId),
                new SidebarMenuAction(pinned ? "Unpin" : "Pin to top", pinned ? "\uE77A" : "\uE718", PinChatMenuItem_Click, chatId),
                new SidebarMenuAction("Delete", "\uE74D", DeleteChatMenuItem_Click, chatId, IsDestructive: true)
            ]);

            _chatNames[chatId] = chatName;
            
            chatButton.Click += ChatHistoryButton_Click;
            ChatHistoryStack.Children.Add(chatButton);
            if (chatId == _currentChatId)
                SetActiveChatButton(chatButton);
        }

        private static string FormatChatHistoryLabel(string chatName, bool isPinned)
            => isPinned ? "\u2605 " + chatName : chatName;

        private void SetActiveChatButton(Button button)
        {
            if (button == null)
            {
                Debug.WriteLine("SetActiveChatButton: button parameter is null");
                return;
            }

            try
            {
                SetSidebarItemActive(_activeChatButton, button);
                _activeChatButton = button;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SetActiveChatButton error: {ex.Message}");
            }
        }

        private async Task LoadChatAsync(int chatId, string chatName)
        {
            _currentChatId = chatId;
            _chatMessages.Clear();
            _chatDocuments.Clear();
            _documentRetriever.ClearChunks();
            ResetNormalProjectCanvas();
            _chatNames[chatId] = chatName;
            RefreshTitleBarChatTitle();

            ChatSession? persisted = null;
            if (_jsonPersistence != null)
            {
                persisted = await _jsonPersistence.LoadChatAsync(chatId);
            }

            if (persisted?.Messages != null && persisted.Messages.Count > 0)
            {
                foreach (var m in persisted.Messages)
                {
                    if (IsNormalChatNotificationRole(m.Role))
                        continue;

                    _chatMessages.Add(new ChatMessage(m.Role, m.Content)
                    {
                        Id = m.Id,
                        Timestamp = m.Timestamp,
                        ModelLabel = m.ModelLabel,
                        ThinkingContent = m.ThinkingContent,
                        ThinkingHeaderText = string.IsNullOrWhiteSpace(m.ThinkingHeaderText) ? "Thinking" : m.ThinkingHeaderText,
                        IsPinned = m.IsPinned,
                        IsCompactionProtected = m.IsCompactionProtected,
                        Importance = m.Importance,
                        IsCompactionMarker = m.IsCompactionMarker,
                        CompactionSummaries = m.CompactionSummaries,
                        CloudPromptTokens = m.CloudPromptTokens,
                        CloudCompletionTokens = m.CloudCompletionTokens,
                        CloudTotalTokens = m.CloudTotalTokens,
                        CanvasReplyText = m.CanvasReplyText
                    });
                }

                foreach (var doc in persisted.AttachedDocuments ?? [])
                {
                    if (!string.IsNullOrWhiteSpace(doc?.Name) && !string.IsNullOrWhiteSpace(doc.Content))
                    {
                        doc.IsPending = false; // restored from a saved chat — already sent
                        _chatDocuments.Add(doc);
                    }
                }

                RebuildChatDocumentIndex();
            }
            else if (_chatContent.ContainsKey(chatId))
            {
                ShowTransientStatus($"Loaded chat: {chatName}");
            }

            RefreshAttachmentTray();

            await TryLoadKvStateForCurrentChatAsync(CancellationToken.None);

            if (ChatHistoryStack.Children.Count > 0)
            {
                foreach (UIElement child in ChatHistoryStack.Children)
                {
                    if (child is Button btn && btn.Tag is int id && id == chatId)
                    {
                        SetActiveChatButton(btn);
                        break;
                    }
                }
            }

            UpdateTokenUsageIndicator();
            ScrollChatToEnd(resume: true);
            UpdateNormalChatChrome();
        }

        private static string BuildAutomaticChatTitle(string? userMessage)
        {
            if (string.IsNullOrWhiteSpace(userMessage))
                return "New chat";

            string title = Regex.Replace(userMessage.Trim(), @"\s+", " ");
            title = title.Trim('"', '\'', '.', ',', ':', ';', '-', '—');

            if (title.Length > 34)
                title = title[..34].TrimEnd() + "...";

            return string.IsNullOrWhiteSpace(title) ? "New chat" : title;
        }

        /// <summary>The title bar names the open chat; the window title stays "Axiom - Chat" for the taskbar.</summary>
        private void RefreshTitleBarChatTitle()
        {
            if (FindName("TitleBarChatTitle") is not TextBlock label)
                return;
            if (PersonaMemoryView.IsVisible)
            {
                label.Text = "Persona memory";
                label.ToolTip = null;
                label.SetResourceReference(TextBlock.ForegroundProperty, "NotebookTextBrush");
                return;
            }
            string name = _currentChatId >= 0 && _chatNames.TryGetValue(_currentChatId, out string? n) ? n : string.Empty;
            bool placeholder = string.IsNullOrWhiteSpace(name) || System.Text.RegularExpressions.Regex.IsMatch(name, @"^Chat\d+$")
                || string.Equals(name, "New chat", StringComparison.OrdinalIgnoreCase);
            label.Text = placeholder ? "New chat" : name;
            label.ToolTip = placeholder ? null : name;
            label.SetResourceReference(TextBlock.ForegroundProperty, placeholder ? "MutedTextBrush" : "NotebookTextBrush");
        }

        private void UpdateCurrentChatTitle(string userMessage)
        {
            if (_currentChatId < 0)
                return;

            string currentName = _chatNames.TryGetValue(_currentChatId, out string existingName)
                ? existingName
                : string.Empty;

            bool shouldAutoRename = string.IsNullOrWhiteSpace(currentName)
                || string.Equals(currentName, "New chat", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(currentName, @"^Chat\d+$", RegexOptions.IgnoreCase);

            if (!shouldAutoRename)
                return;

            string title = BuildAutomaticChatTitle(userMessage);
            _chatNames[_currentChatId] = title;
            RefreshTitleBarChatTitle();

            Button? chatButton = ChatHistoryStack.Children
                .OfType<Button>()
                .FirstOrDefault(b => b.Tag is int id && id == _currentChatId);

            if (chatButton != null)
                SetSidebarItemTitle(chatButton, title);
        }

        private async void ChatHistoryButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not int chatId)
                return;

            string chatName = _chatNames.TryGetValue(chatId, out string savedName) ? savedName : $"Chat{chatId}";
            await LoadChatAsync(chatId, chatName);
        }

        private async void RenameChatMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem { Tag: int chatId })
                return;

            string currentName = _chatNames.TryGetValue(chatId, out string savedName) ? savedName : $"Chat{chatId}";
            var dialog = new ChatRenameDialog(currentName) { Owner = this };
            if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.ChatName))
                return;

            string newName = dialog.ChatName;
            _chatNames[chatId] = newName;
            RefreshTitleBarChatTitle();
            if (_jsonPersistence != null)
                await Task.Run(() => _jsonPersistence.UpdateChatMetadata(chatId, name: newName));
            if (chatId == _currentChatId)
                await PersistCurrentChatSessionAsync();
            RebuildNormalChatHistoryUi();
        }

        private async void PinChatMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem { Tag: int chatId })
                return;

            bool pin = !_pinnedChatIds.Contains(chatId);
            if (pin)
                _pinnedChatIds.Add(chatId);
            else
                _pinnedChatIds.Remove(chatId);

            if (_jsonPersistence != null)
            {
                string name = _chatNames.TryGetValue(chatId, out string savedName) ? savedName : $"Chat{chatId}";
                await Task.Run(() => _jsonPersistence.UpdateChatMetadata(chatId, name, pin));
            }
            RebuildNormalChatHistoryUi();
        }

        private void RebuildNormalChatHistoryUi()
        {
            Dispatcher.BeginInvoke(new Action(RefreshTitleBarChatTitle), System.Windows.Threading.DispatcherPriority.Background);
            List<ChatIndexEntry> index = _jsonPersistence?.GetChatIndex() ?? [];
            if (_currentChatId >= 0 && !index.Any(item => item.Id == _currentChatId))
            {
                index.Add(new ChatIndexEntry
                {
                    Id = _currentChatId,
                    Name = _chatNames.TryGetValue(_currentChatId, out string currentName) ? currentName : $"Chat{_currentChatId}",
                    UpdatedAt = DateTime.Now,
                    IsPinned = _pinnedChatIds.Contains(_currentChatId)
                });
            }
            _pinnedChatIds.Clear();
            foreach (ChatIndexEntry entry in index.Where(item => item.IsPinned))
                _pinnedChatIds.Add(entry.Id);

            foreach (ChatIndexEntry entry in index)
                _chatNames[entry.Id] = string.IsNullOrWhiteSpace(entry.Name) ? $"Chat{entry.Id}" : entry.Name;

            RenderChatHistoryList(index);
        }

        private async void ChatHistorySearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (ChatHistorySearchBox is null || ChatHistorySearchStatusText is null)
                return;

            _chatSearchCancellation?.Cancel();
            _chatSearchCancellation?.Dispose();
            _chatSearchCancellation = new CancellationTokenSource();
            CancellationToken token = _chatSearchCancellation.Token;
            string query = ChatHistorySearchBox?.Text?.Trim() ?? string.Empty;

            if (query.Length == 0)
            {
                ChatHistorySearchStatusText.Visibility = Visibility.Collapsed;
                if (_jsonPersistence != null)
                    RebuildNormalChatHistoryUi();
                return;
            }

            if (_jsonPersistence is null)
                return;

            ChatHistorySearchStatusText.Text = "Searching...";
            ChatHistorySearchStatusText.Visibility = Visibility.Visible;
            try
            {
                await Task.Delay(180, token);
                List<ChatSearchResult> results = await _jsonPersistence.SearchChatsAsync(query, 50, token);
                if (!token.IsCancellationRequested && string.Equals(query, ChatHistorySearchBox.Text.Trim(), StringComparison.Ordinal))
                    RenderChatSearchResults(results);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void RenderChatSearchResults(IReadOnlyList<ChatSearchResult> results)
        {
            ChatHistoryStack.Children.Clear();
            _activeChatButton = null;
            ChatHistorySearchStatusText.Text = results.Count == 0
                ? "No matching chats."
                : $"{results.Count} result{(results.Count == 1 ? string.Empty : "s")}";
            ChatHistorySearchStatusText.Visibility = Visibility.Visible;

            foreach (ChatSearchResult result in results)
            {
                var title = new TextBlock
                {
                    Text = FormatChatHistoryLabel(result.ChatName, result.IsPinned),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                title.SetResourceReference(TextBlock.ForegroundProperty, "NotebookTextBrush");
                var snippet = new TextBlock
                {
                    Text = result.Snippet,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 36,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                snippet.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
                var content = new StackPanel();
                content.Children.Add(title);
                content.Children.Add(snippet);
                var button = new Button
                {
                    Content = content,
                    Style = (Style)FindResource("SidebarListItemButtonStyle"),
                    MinHeight = 56,
                    Padding = new Thickness(12, 8, 10, 8),
                    Tag = result
                };
                button.Click += ChatSearchResult_Click;
                ChatHistoryStack.Children.Add(button);
            }
        }

        private async void ChatSearchResult_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: ChatSearchResult result })
                return;

            ChatHistorySearchBox.Text = string.Empty;
            await LoadChatAsync(result.ChatId, result.ChatName);
            if (!result.MessageId.HasValue)
                return;

            ChatMessage? matched = _chatMessages.FirstOrDefault(message => message.Id == result.MessageId.Value);
            if (matched is null)
                return;
            foreach (ChatMessage message in _chatMessages)
                message.IsSearchMatch = ReferenceEquals(message, matched);
            await Dispatcher.InvokeAsync(() => ChatDisplay.ScrollIntoView(matched), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void ClearChatHistorySearch_Click(object sender, RoutedEventArgs e)
        {
            ChatHistorySearchBox.Text = string.Empty;
            ChatHistorySearchBox.Focus();
        }

        private string GetActiveModelDisplayName()
        {
            if (_cloudModeActive)
            {
                // Use the user's selected model label, not the internally detected one,
                // so the header always reflects the model the user actually chose.
                string selectedLabel = _openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId);
                return string.IsNullOrWhiteSpace(selectedLabel)
                    ? (string.IsNullOrWhiteSpace(_selectedOpenRouterModelId) ? OpenRouterChatService.DefaultModelLabel : _selectedOpenRouterModelId)
                    : selectedLabel;
            }

            return string.IsNullOrWhiteSpace(_modelName) ? "No Model Loaded" : _modelName;
        }

        private void AppendSystemMessage(string message)
        {
            ShowTransientStatus(message);
        }

        private void NotifyNormalChatFailure(string message, bool includeTranscript = false)
        {
            string normalized = string.IsNullOrWhiteSpace(message) ? "An unexpected error occurred." : message.Trim();
            _ = ShowNonIntrusiveErrorAsync(normalized);
            if (includeTranscript)
                AddChatMessage("system", "Error: " + normalized);
        }

        private static bool IsPersistentCloudFailure(Exception exception)
        {
            string message = exception.Message ?? string.Empty;
            return message.Contains("valid OpenRouter API key", StringComparison.OrdinalIgnoreCase)
                || message.Contains("status 401", StringComparison.OrdinalIgnoreCase)
                || message.Contains("status 402", StringComparison.OrdinalIgnoreCase)
                || message.Contains("insufficient credits", StringComparison.OrdinalIgnoreCase)
                || message.Contains("credits exhausted", StringComparison.OrdinalIgnoreCase)
                || message.Contains("quota exhausted", StringComparison.OrdinalIgnoreCase);
        }

        private void ShowTransientStatus(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            _ = ShowNonIntrusiveErrorAsync(message);
        }

        private static bool IsNormalChatNotificationRole(string? role)
        {
            return role is not null
                && (role.Equals("system", StringComparison.OrdinalIgnoreCase)
                    || role.Equals("warning", StringComparison.OrdinalIgnoreCase)
                    || role.Equals("error", StringComparison.OrdinalIgnoreCase)
                    || role.Equals("memory", StringComparison.OrdinalIgnoreCase));
        }

        private sealed class PendingChatPersistencePayload
        {
            public int ChatId { get; init; }
            public string ConversationTranscript { get; init; } = string.Empty;
        }

        private sealed class CoordinatedChatPersistenceSnapshot
        {
            public PendingChatPersistencePayload? PendingPayload { get; init; }
            public ChatSession? ChatSession { get; init; }
            public ChatWorkspaceSnapshot? WorkspaceSnapshot { get; init; }
            public ChatAdvancedStateSnapshot? AdvancedSnapshot { get; init; }
            public Guid ActiveBranchId { get; init; }
            public bool CanSaveKvState { get; init; }
        }

        private void ChatMessages_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            RefreshCloudModeToggleUi();
        }

        private async Task InitializePersistedNormalChatsAsync()
        {
            try
            {
                var index = _jsonPersistence?.GetChatIndex() ?? new List<ChatIndexEntry>();
                if (index.Count == 0)
                {
                    await LoadWorkspaceStateAsync();
                    if (_currentChatId < 0)
                    {
                        NewChat_Click(this, new RoutedEventArgs());
                    }
                    return;
                }

                _chatContent.Clear();
                _pinnedChatIds.Clear();

                foreach (var entry in index)
                {
                    _chatCounter = Math.Max(_chatCounter, entry.Id);
                    _chatContent[entry.Id] = string.Empty;
                    if (entry.IsPinned)
                        _pinnedChatIds.Add(entry.Id);
                }

                RenderChatHistoryList(index);

                int idToLoad = _currentChatId > 0 && index.Any(i => i.Id == _currentChatId)
                    ? _currentChatId
                    : index.OrderByDescending(i => i.UpdatedAt).First().Id;
                string nameToLoad = index.FirstOrDefault(i => i.Id == idToLoad)?.Name ?? $"Chat{idToLoad}";
                await LoadChatAsync(idToLoad, nameToLoad);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"InitializePersistedNormalChatsAsync error: {ex.Message}");
                if (_currentChatId < 0)
                {
                    NewChat_Click(this, new RoutedEventArgs());
                }
            }
        }

        private void PurgeKvStateFromPreviousRun()
        {
            try
            {
                if (!Directory.Exists(KvStateFolder))
                    return;

                foreach (var file in Directory.EnumerateFiles(KvStateFolder, "*.kvstate"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PurgeKvStateFromPreviousRun warning: {ex.Message}");
            }
        }

        private static string GetMostRelevantError(Exception ex)
        {
            Exception current = ex;
            while (current.InnerException != null)
            {
                current = current.InnerException;
            }

            return current.Message;
        }

        private static bool ShouldUseDocumentContext(string query, IReadOnlyCollection<ChatDocumentAttachment> chatDocuments)
        {
            // Any non-empty query with documents attached should be able to see them.
            return chatDocuments is { Count: > 0 } && !string.IsNullOrWhiteSpace(query);
        }

        private void InitializePromptAndPresetDefaults()
        {
            if (_promptTemplates.Count == 0)
                _promptTemplates.AddRange(ChatAdvancedStatePersistence.GetDefaultPromptTemplates());

            if (_systemPromptPresets.Count == 0)
                _systemPromptPresets.AddRange(ChatAdvancedStatePersistence.GetBuiltInSystemPromptPresets());
        }

        private void InitializeBranchingIfEmpty()
        {
            if (_branches.Count > 0)
                return;

            var main = new ChatBranch { Name = "Main", ForkMessageIndex = 0 };
            _branches.Add(main);
            _activeBranchId = main.Id;
            RefreshBranchNavigator();
        }

        private void RefreshBranchNavigator()
        {
            if (_branches.Count <= 1)
            {
                BranchNavigatorBorder.Visibility = Visibility.Collapsed;
                return;
            }

            BranchNavigatorBorder.Visibility = Visibility.Visible;
            BranchNavigatorCombo.ItemsSource = null;
            BranchNavigatorCombo.ItemsSource = _branches;
            BranchNavigatorCombo.DisplayMemberPath = "Name";
            BranchNavigatorCombo.SelectedItem = _branches.FirstOrDefault(b => b.Id == _activeBranchId);
        }

        private void PopulateNextMessageModelSelector()
        {
            // Next-model selector removed from UI.
            _nextMessageModelOverride = "Default";
        }

        private (int Tokens, bool HasProviderBaseline) GetCloudContextTokenCount()
        {
            List<ChatMessage> conversationMessages = _chatMessages
                .Where(message => string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                .ToList();

            int lastExactIndex = conversationMessages.FindLastIndex(message => message.CloudTotalTokens > 0);
            if (lastExactIndex < 0)
            {
                int estimate = _openRouterChatService.EstimateConversationTokensForBudget(
                    conversationMessages.Select(message => new OpenRouterMessage(
                        message.Role,
                        CleanAssistantContentForOpenRouterHistory(message.Content))));
                return (estimate, false);
            }

            int providerCountedTokens = conversationMessages[lastExactIndex].CloudTotalTokens;
            int appendedEstimate = _openRouterChatService.EstimateConversationTokensForBudget(
                conversationMessages
                    .Skip(lastExactIndex + 1)
                    .Select(message => new OpenRouterMessage(
                        message.Role,
                        CleanAssistantContentForOpenRouterHistory(message.Content))));

            return (Math.Max(0, providerCountedTokens + appendedEstimate), true);
        }

        private void UpdateTokenUsageIndicator()
        {
            (int cloudTokens, bool hasProviderBaseline) = _cloudModeActive
                ? GetCloudContextTokenCount()
                : (0, false);
            int used = _cloudModeActive
                ? cloudTokens
                : _chatMessages.Sum(m => Math.Max(0, m.Content?.Length ?? 0)) / 4;
            Border? cloudContextNoticeBorder = FindName("CloudContextNoticeBorder") as Border;
            TextBlock? cloudContextNoticeText = FindName("CloudContextNoticeText") as TextBlock;

            TokenUsagePanel.Visibility = Visibility.Visible;
            int context = _cloudModeActive
                ? Math.Max(512, _openRouterChatService.GetApproximateContextWindowTokens(_selectedOpenRouterModelId))
                : (int)Math.Max(512, CtxSlider?.Value ?? 2048);
            double pct = context <= 0 ? 0 : Math.Clamp(used * 100d / context, 0, 100);
            TokenUsageProgressBar.Value = pct;
            TokenUsageLabel.Text = $"{pct:F0}% context";
            TokenUsagePanel.ToolTip = _cloudModeActive
                ? hasProviderBaseline
                    ? $"{used:N0} of {context:N0} cloud context tokens used, based on the provider's last exact count plus any newer local estimate."
                    : $"Estimated {used:N0} of {context:N0} cloud context tokens used; this will correct after the next response."
                : $"Approximately {used:N0} of {context:N0} context tokens used.";

            if (pct >= 90)
            {
                TokenUsageProgressBar.Foreground = AppTheme.Brush(p => p.Danger);
                TokenUsageProgressBar.ToolTip = "Warning: model may begin losing earlier context.";
                TokenUsageLabel.Foreground = AppTheme.Brush(p => p.Danger);
            }
            else if (pct >= 75)
            {
                TokenUsageProgressBar.Foreground = AppTheme.Brush(p => p.Accent);
                TokenUsageProgressBar.ToolTip = "High context usage.";
                TokenUsageLabel.Foreground = AppTheme.Brush(p => p.Accent);
            }
            else
            {
                TokenUsageProgressBar.Foreground = AppTheme.Brush(p => p.Success);
                TokenUsageProgressBar.ToolTip = null;
                TokenUsageLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
            }

            if (_cloudModeActive)
            {
                CompactionHealthGrid.Visibility = Visibility.Collapsed;
                CompactionStatusLabel.Visibility = Visibility.Collapsed;
                UpdateCloudContextNotice(used);
                return;
            }

            if (cloudContextNoticeBorder != null)
                cloudContextNoticeBorder.Visibility = Visibility.Collapsed;
            if (cloudContextNoticeText != null)
                cloudContextNoticeText.Text = string.Empty;

            // Update compaction health display
            if (_compactionEngine.IsEnabled)
            {
                var (_, effectiveLimit, thresholdPoint, healthLabel) = _compactionEngine.ComputeContextHealth(used, context, _modelName);
                double usagePctOfEffective = effectiveLimit <= 0 ? 0 : Math.Clamp(used * 100.0 / effectiveLimit, 0, 100);
                // A second meter reading "Healthy - 1%" on every chat was noise. It appears once
                // compaction is getting close, which is when it tells you something.
                CompactionHealthGrid.Visibility = _compactionEngine.CompactionPending || usagePctOfEffective >= 50
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                double thresholdPct = effectiveLimit <= 0 ? 80 : Math.Clamp(thresholdPoint * 100.0 / effectiveLimit, 0, 100);
                CompactionThresholdBar.Value = usagePctOfEffective;

                if (_compactionEngine.CompactionPending)
                {
                    CompactionThresholdBar.Foreground = AppTheme.Brush(p => p.Danger);
                    CompactionHealthLabel.Text = $"Pending - {usagePctOfEffective:F0}%";
                    CompactionHealthLabel.Foreground = AppTheme.Brush(p => p.Danger);
                }
                else if (usagePctOfEffective >= 60)
                {
                    CompactionThresholdBar.Foreground = AppTheme.Brush(p => p.Accent);
                    CompactionHealthLabel.Text = $"{healthLabel} - {usagePctOfEffective:F0}%";
                    CompactionHealthLabel.Foreground = AppTheme.Brush(p => p.Accent);
                }
                else
                {
                    CompactionThresholdBar.Foreground = AppTheme.Brush(p => p.Success);
                    CompactionHealthLabel.Text = $"{healthLabel} - {usagePctOfEffective:F0}%";
                    CompactionHealthLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
                }

                CompactionHealthGrid.ToolTip = $"Using {used:N0} of {effectiveLimit:N0} effective tokens. Compaction triggers at {thresholdPct:F0}%.";
            }
            else
            {
                CompactionHealthGrid.Visibility = Visibility.Collapsed;
            }
            CompactionStatusLabel.Visibility = Visibility.Collapsed;
        }

        private void SaveChatAdvancedState()
        {
            _ = QueueAdvancedStateSaveAsync();
        }

        private async Task AddChatMessageAsync(string role, string content)
        {
            if (Dispatcher.CheckAccess())
            {
                AddChatMessage(role, content);
                return;
            }

            await Dispatcher.InvokeAsync(() => AddChatMessage(role, content), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void LoadChatAdvancedState()
        {
            try
            {
                var state = _chatAdvancedStatePersistence.Load();
                if (!string.IsNullOrWhiteSpace(_chatAdvancedStatePersistence.LastLoadStatusMessage))
                    ShowTransientStatus(_chatAdvancedStatePersistence.LastLoadStatusMessage);
                if (state == null)
                    return;

                _branches.Clear();
                _branches.AddRange(state.Branches.Select(CloneChatBranch));
                _activeBranchId = state.ActiveBranchId;

                _pinnedMessages.Clear();
                foreach (var p in state.PinnedMessages)
                {
                    if (IsNormalChatNotificationRole(p.Role))
                        continue;

                    _pinnedMessages.Add(p);
                }

                _promptTemplates.Clear();
                _promptTemplates.AddRange(state.PromptTemplates);

                _systemPromptPresets.Clear();
                _systemPromptPresets.AddRange(state.SystemPromptPresets);

                if (!string.IsNullOrWhiteSpace(state.ActiveSystemPrompt))
                    SystemPromptBox.Text = state.ActiveSystemPrompt;

                _workplaceChats.Clear();
                _workplaceChatNames.Clear();
                _workplaceProjectFolders.Clear();
                _workplaceUpdatedAt.Clear();
                _pinnedProjectFolders.Clear();
                foreach (string pinnedFolder in state.PinnedProjectFolders ?? [])
                    AddPinnedProjectFolder(pinnedFolder);

                foreach (var w in state.WorkplaceChats)
                {
                    if (w.Id <= 0 || w.Snapshot == null)
                        continue;

                    _workplaceChats[w.Id] = w.Snapshot;
                    string folder = !string.IsNullOrWhiteSpace(w.ProjectFolderPath)
                        ? w.ProjectFolderPath
                        : (w.Snapshot.ProjectFolderPath ?? string.Empty);
                    _workplaceProjectFolders[w.Id] = folder;
                    AddPinnedProjectFolder(folder);

                    DateTime updated = w.UpdatedAt != default
                        ? w.UpdatedAt
                        : (w.Snapshot.UpdatedAt != default ? w.Snapshot.UpdatedAt : w.Snapshot.SavedAt);
                    _workplaceUpdatedAt[w.Id] = updated == default ? DateTime.Now : updated;

                    string rawName = !string.IsNullOrWhiteSpace(w.Snapshot.SessionTitle) ? w.Snapshot.SessionTitle : w.Name;
                    if (WorkplaceSessionTitleGenerator.IsPlaceholderName(rawName))
                    {
                        string? firstPrompt = w.Snapshot.ChatCards?.FirstOrDefault(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content
                            ?? w.Snapshot.ObjectiveText;
                        rawName = WorkplaceSessionTitleGenerator.GenerateTitle(firstPrompt, folder);
                    }
                    _workplaceChatNames[w.Id] = string.IsNullOrWhiteSpace(rawName) ? "New session" : rawName;
                }

                _currentWorkplaceChatId = state.CurrentWorkplaceChatId;
                _workplaceChatCounter = Math.Max(state.WorkplaceChatCounter, _workplaceChats.Keys.DefaultIfEmpty(0).Max());
                _loadedPersistedWorkplaceChats = _workplaceChats.Count > 0;

                LoadOpenRouterSettings();
                RefreshCloudModeToggleUi();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Advanced chat state load error: {ex.Message}");
            }
        }

        private string? PromptForText(string title, string prompt, string defaultValue = "")
        {
            var bg = new SolidColorBrush(Color.FromRgb(0x17, 0x16, 0x15));
            var surface = new SolidColorBrush(Color.FromRgb(0x21, 0x1F, 0x1D));
            var border = new SolidColorBrush(Color.FromRgb(0x30, 0x2D, 0x2A));
            var fg = new SolidColorBrush(Color.FromRgb(0xED, 0xE8, 0xE3));
            var secondary = new SolidColorBrush(Color.FromRgb(0x8A, 0x82, 0x79));
            SolidColorBrush accent = AppTheme.Brush(p => p.Accent);

            var window = new Window
            {
                Title = title,
                Width = 580,
                Height = 380,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Background = Brushes.Transparent,
                Foreground = fg,
                Owner = this
            };
            WindowTitleBarTheme.Apply(window);

            var chrome = new DockPanel();
            var titleBar = new Grid { Height = 34, Background = Brushes.Transparent };
            titleBar.MouseLeftButtonDown += (_, args) =>
            {
                if (args.LeftButton == MouseButtonState.Pressed)
                    window.DragMove();
            };
            titleBar.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = secondary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 40, 0)
            });
            var closeX = new Button
            {
                Content = "×",
                Width = 30,
                Height = 28,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                FontSize = 14,
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                Foreground = secondary,
                Cursor = Cursors.Hand,
                IsCancel = true,
                ToolTip = "Close"
            };
            titleBar.Children.Add(closeX);
            DockPanel.SetDock(titleBar, Dock.Top);
            chrome.Children.Add(titleBar);

            var root = new DockPanel { Margin = new Thickness(16, 4, 16, 16) };

            var label = new TextBlock
            {
                Text = prompt,
                Foreground = secondary,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            };
            DockPanel.SetDock(label, Dock.Top);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };

            var ok = new Button
            {
                Content = "OK",
                Width = 90,
                Height = 32,
                Margin = new Thickness(0, 0, 8, 0),
                Background = accent,
                Foreground = fg,
                BorderThickness = new Thickness(0),
                FontWeight = FontWeights.SemiBold
            };
            var cancel = new Button
            {
                Content = "Cancel",
                Width = 90,
                Height = 32,
                Background = surface,
                Foreground = fg,
                BorderBrush = border,
                BorderThickness = new Thickness(1)
            };

            ok.Click += (_, _) => window.DialogResult = true;
            cancel.Click += (_, _) => window.DialogResult = false;
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Bottom);

            var text = new TextBox
            {
                Text = defaultValue,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = surface,
                Foreground = fg,
                CaretBrush = fg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10),
                FontFamily = AppFonts.Ui,
                FontSize = 12
            };

            root.Children.Add(label);
            root.Children.Add(buttons);
            root.Children.Add(text);
            chrome.Children.Add(root);
            window.Content = new Border
            {
                Background = bg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Child = chrome
            };
            bool? result = window.ShowDialog();
            return result == true ? text.Text : null;
        }

        private void SaveCurrentChat()
        {
            _ = SaveCurrentChatAsync();
        }

        private async Task SaveCurrentChatAsync()
        {
            if (_currentChatId < 0)
                return;

            PendingChatPersistencePayload? payload = await Dispatcher.InvokeAsync(() =>
            {
                if (_currentChatId < 0)
                    return null;

                return new PendingChatPersistencePayload
                {
                    ChatId = _currentChatId,
                    ConversationTranscript = string.Join(Environment.NewLine, _chatMessages.Select(msg => $"[{msg.Role}] {msg.Content}"))
                };
            }, System.Windows.Threading.DispatcherPriority.Background);

            if (payload == null)
                return;

            _chatContent[payload.ChatId] = payload.ConversationTranscript;
            await PersistCurrentChatSessionAsync().ConfigureAwait(false);
        }

        private static List<CompactionSummaryEntry>? CloneCompactionSummaries(List<CompactionSummaryEntry>? source)
        {
            return source?.Select(entry => new CompactionSummaryEntry
            {
                TopicLabel = entry.TopicLabel,
                OriginalMessageCount = entry.OriginalMessageCount,
                Summary = entry.Summary
            }).ToList();
        }

        private static ChatMessageState CloneChatMessageState(ChatMessageState message)
        {
            return new ChatMessageState
            {
                Id = message.Id,
                Role = message.Role,
                Content = message.Content,
                ThinkingContent = message.ThinkingContent,
                ThinkingHeaderText = message.ThinkingHeaderText,
                ModelLabel = message.ModelLabel,
                Timestamp = message.Timestamp,
                Importance = message.Importance,
                IsCompactionProtected = message.IsCompactionProtected,
                IsCompactionMarker = message.IsCompactionMarker,
                CompactionSummaries = message.CompactionSummaries,
                CloudPromptTokens = message.CloudPromptTokens,
                CloudCompletionTokens = message.CloudCompletionTokens,
                CloudTotalTokens = message.CloudTotalTokens
            };
        }

        private static ChatBranch CloneChatBranch(ChatBranch branch)
        {
            return new ChatBranch
            {
                Id = branch.Id,
                Name = branch.Name,
                ForkMessageIndex = branch.ForkMessageIndex,
                Messages = branch.Messages
                    .Where(message => !IsNormalChatNotificationRole(message.Role))
                    .Select(CloneChatMessageState)
                    .ToList()
            };
        }

        private static WorkplaceSessionSnapshot CloneWorkplaceSessionSnapshot(WorkplaceSessionSnapshot snapshot)
        {
            return new WorkplaceSessionSnapshot
            {
                SessionTitle = snapshot.SessionTitle,
                ProjectFolderPath = snapshot.ProjectFolderPath,
                UpdatedAt = snapshot.UpdatedAt,
                CommandReviewMode = snapshot.CommandReviewMode,
                ObjectiveText = snapshot.ObjectiveText,
                ProjectCanvasText = snapshot.ProjectCanvasText,
                CloudModeEnabled = snapshot.CloudModeEnabled,
                GlobalContextSize = snapshot.GlobalContextSize,
                ArchitectContextSize = snapshot.ArchitectContextSize,
                BuilderContextSize = snapshot.BuilderContextSize,
                CriticContextSize = snapshot.CriticContextSize,
                AutoOptimizeRoleContexts = snapshot.AutoOptimizeRoleContexts,
                ChatCards = (snapshot.ChatCards ?? []).Select(card => new WorkplaceChatMessageDto
                {
                    Role = card.Role,
                    Content = card.Content,
                    Timestamp = card.Timestamp,
                    ModelLabel = card.ModelLabel,
                    CheckpointRoot = card.CheckpointRoot
                }).ToList(),
                Goal = snapshot.Goal,
                SystemNotifications = (snapshot.SystemNotifications ?? []).Select(notification => new WorkplaceChatMessageDto
                {
                    Role = notification.Role,
                    Content = notification.Content,
                    Timestamp = notification.Timestamp
                }).ToList(),
                ProjectKnowledgeBaseId = snapshot.ProjectKnowledgeBaseId,
                Documents = (snapshot.Documents ?? []).Select(document => new WorkplaceDocumentDto
                {
                    Id = document.Id,
                    Name = document.Name,
                    FilePath = document.FilePath,
                    OriginalPath = document.OriginalPath,
                    RelativePath = document.RelativePath,
                    RetrievalKey = document.RetrievalKey,
                    Type = document.Type,
                    Info = document.Info,
                    ChunkCount = document.ChunkCount,
                    MimeType = document.MimeType,
                    Base64Data = document.Base64Data,
                    IsImage = document.IsImage,
                    FileSizeBytes = document.FileSizeBytes,
                    IndexStatus = document.IndexStatus
                }).ToList(),
                TaskHistory = (snapshot.TaskHistory ?? []).ToList(),
                PerformanceLog = (snapshot.PerformanceLog ?? []).ToList(),
                IsRunStateIsolated = snapshot.IsRunStateIsolated,
                CouncilModels = (snapshot.CouncilModels ?? new Dictionary<string, WorkplaceCouncilModelDto>(StringComparer.OrdinalIgnoreCase)).ToDictionary(
                    kvp => kvp.Key,
                    kvp => new WorkplaceCouncilModelDto
                    {
                        ModelPath = kvp.Value.ModelPath,
                        DisplayName = kvp.Value.DisplayName,
                        Format = kvp.Value.Format,
                        UseCloud = kvp.Value.UseCloud,
                        CloudModelId = kvp.Value.CloudModelId
                    },
                    StringComparer.OrdinalIgnoreCase),
                CompletedCouncilRunCount = snapshot.CompletedCouncilRunCount,
                LastSandboxOutput = snapshot.LastSandboxOutput,
                LastFinalOutput = snapshot.LastFinalOutput,
                LastConfidenceLabel = snapshot.LastConfidenceLabel,
                CanvasDiffBaseSource = snapshot.CanvasDiffBaseSource,
                CanvasDiffCurrentSource = snapshot.CanvasDiffCurrentSource,
                CanvasDiffAdditionCount = snapshot.CanvasDiffAdditionCount,
                CanvasDiffRemovalCount = snapshot.CanvasDiffRemovalCount,
                ConnectedWorkspace = snapshot.ConnectedWorkspace == null
                    ? new ConnectedWorkspaceState()
                    : new ConnectedWorkspaceState
                    {
                        CodebaseEditAccessEnabled = snapshot.ConnectedWorkspace.CodebaseEditAccessEnabled,
                        LockedMode = snapshot.ConnectedWorkspace.LockedMode,
                        ConnectionKind = snapshot.ConnectedWorkspace.ConnectionKind,
                        RootPath = snapshot.ConnectedWorkspace.RootPath,
                        RepositoryUrl = snapshot.ConnectedWorkspace.RepositoryUrl,
                        DisplayName = snapshot.ConnectedWorkspace.DisplayName,
                        IndexedFileCount = snapshot.ConnectedWorkspace.IndexedFileCount,
                        IndexedByteCount = snapshot.ConnectedWorkspace.IndexedByteCount,
                        EnabledAt = snapshot.ConnectedWorkspace.EnabledAt,
                        IndexedAt = snapshot.ConnectedWorkspace.IndexedAt,
                        StatusMessage = snapshot.ConnectedWorkspace.StatusMessage,
                        ConnectedFiles = (snapshot.ConnectedWorkspace.ConnectedFiles ?? []).ToList()
                    },
                SavedAt = snapshot.SavedAt
            };
        }

        private ChatSession? CaptureCurrentChatSessionSnapshot()
        {
            if (_currentChatId < 0)
                return null;

            var session = new ChatSession($"Chat{_currentChatId}")
            {
                Id = _currentChatId,
                Name = _chatNames.TryGetValue(_currentChatId, out string savedName) ? savedName : $"Chat{_currentChatId}",
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            };

            session.AttachedDocuments = _chatDocuments
                .Select(d => new ChatDocumentAttachment
                {
                    Name = d.Name,
                    Content = d.Content,
                    Kind = d.Kind,
                    MimeType = d.MimeType,
                    Base64Data = d.Base64Data,
                    FileSizeBytes = d.FileSizeBytes,
                    ImportedAt = DateTime.Now
                })
                .ToList();

            foreach (var msg in _chatMessages)
            {
                if (IsNormalChatNotificationRole(msg.Role))
                    continue;

                session.Messages.Add(new ChatMessage(msg.Role, msg.Content)
                {
                    Id = msg.Id,
                    Timestamp = msg.Timestamp,
                    ModelLabel = msg.ModelLabel,
                    ThinkingContent = msg.ThinkingContent,
                    IsPinned = msg.IsPinned,
                    Importance = msg.Importance,
                    IsCompactionProtected = msg.IsCompactionProtected,
                    IsCompactionMarker = msg.IsCompactionMarker,
                    CompactionSummaries = CloneCompactionSummaries(msg.CompactionSummaries),
                    CloudPromptTokens = msg.CloudPromptTokens,
                    CloudCompletionTokens = msg.CloudCompletionTokens,
                    CloudTotalTokens = msg.CloudTotalTokens,
                    CanvasReplyText = msg.CanvasReplyText
                });
            }

            return session;
        }

        private ChatWorkspaceSnapshot CaptureChatWorkspaceSnapshot()
        {
            var snapshot = new ChatWorkspaceSnapshot
            {
                ModelName = _modelName,
                CurrentChatId = _currentChatId,
                AttachedDocuments = _chatDocuments.Select(d => new ChatDocumentAttachment
                {
                    Name = d.Name,
                    Content = d.Content,
                    Kind = d.Kind,
                    MimeType = d.MimeType,
                    Base64Data = d.Base64Data,
                    FileSizeBytes = d.FileSizeBytes,
                    ImportedAt = DateTime.Now
                }).ToList(),
                SavedAt = DateTime.Now
            };

            foreach (var msg in _chatMessages)
            {
                if (IsNormalChatNotificationRole(msg.Role))
                    continue;

                snapshot.Messages.Add(new ChatMessageState
                {
                    Id = msg.Id,
                    Role = msg.Role,
                    Content = msg.Content,
                    ThinkingContent = msg.ThinkingContent,
                    ThinkingHeaderText = msg.ThinkingHeaderText,
                    ModelLabel = msg.ModelLabel,
                    Timestamp = msg.Timestamp,
                    Importance = msg.Importance.ToString(),
                    IsCompactionProtected = msg.IsCompactionProtected,
                    IsCompactionMarker = msg.IsCompactionMarker,
                    CompactionSummaries = msg.CompactionSummaries,
                    CloudPromptTokens = msg.CloudPromptTokens,
                    CloudCompletionTokens = msg.CloudCompletionTokens,
                    CloudTotalTokens = msg.CloudTotalTokens,
                    CanvasReplyText = msg.CanvasReplyText
                });
            }

            return snapshot;
        }

        private static bool ShouldInjectPersistentDocumentContext(string currentUserMessage, IReadOnlyCollection<ChatDocumentAttachment> chatDocuments, IReadOnlyList<ChatMessage> chatMessages)
        {
            if (chatDocuments == null || chatDocuments.Count == 0)
                return false;

            // When documents are attached, ANY real user message should be answered with the
            // document in context — the user attached the file precisely to discuss it. The old
            // gate required >=2 words or an explicit doc cue, which silently dropped the document
            // for short prompts like "summarize", "explain", or "review"; the model then truthfully
            // replied that it could not read the attached file (the core "can't read the file"
            // complaint). The per-turn document budget already bounds how much is injected, so
            // injecting whenever the turn has any content is safe and correct.
            if (!string.IsNullOrWhiteSpace(currentUserMessage))
                return true;

            if (ShouldUseDocumentContext(currentUserMessage, chatDocuments)
                || MentionsAttachedDocumentName(currentUserMessage, chatDocuments)
                || ContainsDocumentFollowUpCue(currentUserMessage))
            {
                return true;
            }

            return chatMessages
                .TakeLast(8)
                .Any(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                    && (ShouldUseDocumentContext(m.Content, chatDocuments)
                        || MentionsAttachedDocumentName(m.Content, chatDocuments)
                        || ContainsDocumentFollowUpCue(m.Content)));
        }

        private static string BuildDocumentRetrievalQuery(string currentUserMessage, IReadOnlyList<ChatMessage> chatMessages, IReadOnlyCollection<ChatDocumentAttachment> chatDocuments)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(currentUserMessage))
                parts.Add(currentUserMessage.Trim());

            // Include recent user messages regardless of doc-cue for richer retrieval context
            foreach (string prior in chatMessages
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Content))
                .Select(m => m.Content.Trim())
                .Reverse()
                .Where(text => !string.Equals(text, currentUserMessage?.Trim(), StringComparison.Ordinal))
                .Take(3))
            {
                parts.Add(prior);
            }

            // Add document name stems as additional keyword hints
            foreach (var doc in (chatDocuments ?? []).Take(4))
            {
                string stem = Path.GetFileNameWithoutExtension(doc.Name);
                if (!string.IsNullOrWhiteSpace(stem) && stem.Length >= 3)
                    parts.Add(stem);
            }

            return string.Join("\n", parts.Distinct(StringComparer.Ordinal));
        }

        private string BuildPersistentDocumentContextBlock(string currentUserMessage, bool isCloudMode, IReadOnlyList<ChatDocumentAttachment> chatDocuments, IReadOnlyList<ChatMessage> chatMessages, int contextSize)
        {
            int attachedCount = chatDocuments?.Count ?? 0;
            bool hasTextDocs = chatDocuments?.Any(doc => doc.HasTextContent && !doc.IsImage) ?? false;
            if (!hasTextDocs || !ShouldInjectPersistentDocumentContext(currentUserMessage, chatDocuments, chatMessages))
            {
                if (attachedCount > 0)
                {
                    // Documents are attached but nothing will be injected — log why, because
                    // the model will answer "please provide the document" and the cause
                    // (failed text extraction vs. injection gate) is invisible otherwise.
                    _ = BackendLogService.LogEventAsync(
                        "DocumentContextInjection",
                        $"Injected:false\nAttachedDocs:{attachedCount}\nDocsWithText:{chatDocuments?.Count(d => d.HasTextContent && !d.IsImage) ?? 0}\nReason:{(hasTextDocs ? "GateRejected" : "NoExtractedText")}\nPrompt:{currentUserMessage}");
                }

                return string.Empty;
            }

            // Cloud: routed models expose ~131k-token windows, so documents get a generous
            // fixed budget (~15k tokens) — most attachments inject whole instead of chunked.
            // Local: the budget must leave room for generation and system/history, but the old
            // flat 2,048-token reserve starved documents on small context windows (a 3k-ctx
            // model floored at 1,500 chars — barely a paragraph). The reserve now scales with
            // the window (ComputeLocalMaxGenerationTokens), and the inference MaxTokens uses the
            // SAME value, so the budget and the actual decode stay consistent and never overflow.
            int generationReserve = ComputeLocalMaxGenerationTokens(contextSize, documentAttached: true);
            int sysHistReserve = Math.Clamp(contextSize / 8, 256, 1100);
            int localUsableTokens = Math.Max(700, contextSize - generationReserve - sysHistReserve);
            // The cap scales with the window: the old flat 16,000-char ceiling wasted most
            // of an 8k+ context, forcing chunk retrieval where the whole file would fit.
            int maxChars = isCloudMode
                ? 60000
                : Math.Clamp(localUsableTokens * 3, 1800, 48000);

            var textDocuments = chatDocuments.Where(doc => doc.HasTextContent && !doc.IsImage).ToList();

            // When every attached document fits in the budget, inject them whole — retrieval
            // can only lose information, and "read/analyze this file" needs the full text.
            int fullInjectionSize = textDocuments.Sum(doc => doc.Content.Length + doc.Name.Length + 32);
            if (fullInjectionSize <= maxChars)
            {
                var fullBuilder = new StringBuilder();
                fullBuilder.AppendLine();
                fullBuilder.AppendLine("[[DOCUMENT CONTEXT]]");
                foreach (ChatDocumentAttachment doc in textDocuments)
                {
                    fullBuilder.AppendLine($"=== {doc.Name} (complete) ===");
                    fullBuilder.AppendLine(doc.Content.Trim());
                }
                fullBuilder.AppendLine("[[END DOCUMENT CONTEXT]]");
                string fullBlock = fullBuilder.ToString();
                _ = BackendLogService.LogEventAsync(
                    "DocumentContextInjection",
                    $"Injected:true\nMode:FullDocuments\nDocs:{textDocuments.Count}\nChars:{fullBlock.Length}\nBudgetChars:{maxChars}\nCtx:{contextSize}\nCloud:{isCloudMode}");
                return fullBlock;
            }

            string query = BuildDocumentRetrievalQuery(currentUserMessage, chatMessages, chatDocuments);
            DocumentRetriever turnRetriever = BuildChatDocumentRetriever(textDocuments);
            // The char budget above is the hard limit; the chunk cap just bounds retrieval
            // work, so let larger windows pull more chunks instead of clipping at 10.
            int maxChunks = isCloudMode
                ? 24
                : Math.Clamp(turnRetriever.CalculateMaxChunksForContext(contextSize), 2, 16);
            // allowFallback: documents are attached and the turn warrants document context, so
            // always provide at least representative chunks — an empty result makes the model
            // claim the file is unreadable.
            List<DocumentChunk> relevantChunks = turnRetriever.RetrieveRelevantChunks(query, maxChunks, allowFallback: true)
                .GroupBy(chunk => $"{chunk.FileName}:{chunk.ChunkId}")
                .Select(group => group.First())
                .ToList();

            if (relevantChunks.Count == 0)
            {
                _ = BackendLogService.LogEventAsync(
                    "DocumentContextInjection",
                    $"Injected:false\nAttachedDocs:{attachedCount}\nReason:RetrievalReturnedNoChunks\nPrompt:{currentUserMessage}");
                return string.Empty;
            }

            var builder = new StringBuilder();
            builder.AppendLine();
            builder.AppendLine("[[DOCUMENT CONTEXT]]");

            int charsUsed = 0;
            foreach (DocumentChunk chunk in relevantChunks)
            {
                string entry = $"=== {chunk.FileName} | chunk {chunk.ChunkId + 1} ===\n{chunk.Content.Trim()}\n";
                if (charsUsed + entry.Length > maxChars)
                {
                    int remaining = maxChars - charsUsed;
                    if (remaining > 160)
                    {
                        string truncated = entry[..Math.Min(entry.Length, remaining)].TrimEnd();
                        builder.AppendLine(truncated);
                        builder.AppendLine("[...truncated to preserve context budget]");
                    }
                    break;
                }

                builder.Append(entry);
                charsUsed += entry.Length;
            }

            builder.AppendLine("[[END DOCUMENT CONTEXT]]");
            string chunkBlock = builder.ToString();
            _ = BackendLogService.LogEventAsync(
                "DocumentContextInjection",
                $"Injected:true\nMode:RetrievedChunks\nChunks:{relevantChunks.Count}\nChars:{chunkBlock.Length}\nBudgetChars:{maxChars}\nCtx:{contextSize}\nCloud:{isCloudMode}");
            return chunkBlock;
        }

        private static bool MentionsAttachedDocumentName(string? message, IReadOnlyCollection<ChatDocumentAttachment> chatDocuments)
        {
            if (string.IsNullOrWhiteSpace(message) || chatDocuments == null || chatDocuments.Count == 0)
                return false;

            string normalized = message.Trim();
            return chatDocuments.Any(doc =>
            {
                if (string.IsNullOrWhiteSpace(doc?.Name))
                    return false;

                string fileName = Path.GetFileNameWithoutExtension(doc.Name)?.Trim() ?? string.Empty;
                if (fileName.Length >= 3 && normalized.Contains(fileName, StringComparison.OrdinalIgnoreCase))
                    return true;

                return normalized.Contains(doc.Name.Trim(), StringComparison.OrdinalIgnoreCase);
            });
        }

        private static string AppendAttachedDocumentContextToSystemPrompt(string systemPrompt, string documentContext)
        {
            if (string.IsNullOrWhiteSpace(documentContext))
                return systemPrompt;

            return AppendSystemInstruction(
                systemPrompt,
                AttachedDocumentRequiredReferenceInstruction + "\n\n" + documentContext);
        }

        private ChatAdvancedStateSnapshot CaptureChatAdvancedStateSnapshot()
        {
            return new ChatAdvancedStateSnapshot
            {
                Branches = _branches.Select(CloneChatBranch).ToList(),
                ActiveBranchId = _activeBranchId,
                PinnedMessages = _pinnedMessages
                    .Where(p => !IsNormalChatNotificationRole(p.Role))
                    .Select(p => new PinnedMessageEntry
                    {
                        Id = p.Id,
                        Role = p.Role,
                        Content = p.Content,
                        Timestamp = p.Timestamp
                    }).ToList(),
                PromptTemplates = _promptTemplates.Select(t => new PromptTemplateEntry
                {
                    Category = t.Category,
                    Text = t.Text,
                    IsCustom = t.IsCustom
                }).ToList(),
                SystemPromptPresets = _systemPromptPresets.Select(p => new SystemPromptPresetEntry
                {
                    Name = p.Name,
                    Prompt = p.Prompt,
                    IsBuiltIn = p.IsBuiltIn
                }).ToList(),
                ActiveSystemPrompt = SystemPromptBox?.Text ?? "",
                WorkplaceChats = _workplaceChats
                    .OrderBy(k => k.Key)
                    .Select(kvp => new WorkplaceChatStateEntry
                    {
                        Id = kvp.Key,
                        Name = _workplaceChatNames.TryGetValue(kvp.Key, out var name) ? name : "New session",
                        ProjectFolderPath = _workplaceProjectFolders.TryGetValue(kvp.Key, out var pf) ? pf : (kvp.Value.ProjectFolderPath ?? string.Empty),
                        UpdatedAt = _workplaceUpdatedAt.TryGetValue(kvp.Key, out var dt) ? dt : kvp.Value.UpdatedAt,
                        Snapshot = CloneWorkplaceSessionSnapshot(kvp.Value)
                    })
                    .ToList(),
                PinnedProjectFolders = _pinnedProjectFolders.ToList(),
                CurrentWorkplaceChatId = _currentWorkplaceChatId,
                WorkplaceChatCounter = _workplaceChatCounter
            };
        }

        private async Task PersistCurrentChatSessionAsync()
        {
            await QueueCoordinatedChatPersistenceAsync(includeChatSession: true, includeWorkspaceState: false, includeAdvancedState: false, includeKvState: true).ConfigureAwait(false);
        }

        private async Task QueueCoordinatedChatPersistenceAsync(bool includeChatSession, bool includeWorkspaceState, bool includeAdvancedState, bool includeKvState, bool waitForGateWhenBusy = true)
        {
            int requestedVersion = Interlocked.Increment(ref _coordinatedPersistenceVersion);

            if (waitForGateWhenBusy)
            {
                await _coordinatedPersistenceGate.WaitAsync().ConfigureAwait(false);
            }
            else if (!await _coordinatedPersistenceGate.WaitAsync(0).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                while (true)
                {
                    CoordinatedChatPersistenceSnapshot snapshot = Dispatcher.CheckAccess()
                        ? CaptureCoordinatedChatPersistenceSnapshot(includeChatSession, includeWorkspaceState, includeAdvancedState, includeKvState)
                        : await Dispatcher.InvokeAsync(
                            () => CaptureCoordinatedChatPersistenceSnapshot(includeChatSession, includeWorkspaceState, includeAdvancedState, includeKvState),
                            System.Windows.Threading.DispatcherPriority.Background);

                    if (snapshot.PendingPayload != null)
                        _chatContent[snapshot.PendingPayload.ChatId] = snapshot.PendingPayload.ConversationTranscript;

                    if (includeChatSession && snapshot.ChatSession != null && _jsonPersistence != null)
                        await Task.Run(() => _jsonPersistence.SaveChat(snapshot.ChatSession)).ConfigureAwait(false);

                    if (includeWorkspaceState && snapshot.WorkspaceSnapshot != null)
                        await Task.Run(() => _chatWorkspaceStatePersistence.Save(snapshot.WorkspaceSnapshot)).ConfigureAwait(false);

                    if (includeAdvancedState && snapshot.AdvancedSnapshot != null)
                        await Task.Run(() => _chatAdvancedStatePersistence.Save(snapshot.AdvancedSnapshot)).ConfigureAwait(false);

                    if (includeKvState && snapshot.CanSaveKvState)
                    {
                        await TrySaveKvStateForCurrentChatAsync(CancellationToken.None).ConfigureAwait(false);

                        if (snapshot.ActiveBranchId != Guid.Empty)
                            await TrySaveKvStateAsync(GetBranchKvStatePath(snapshot.ActiveBranchId), CancellationToken.None).ConfigureAwait(false);
                    }

                    int latestVersion = Volatile.Read(ref _coordinatedPersistenceVersion);
                    if (requestedVersion >= latestVersion)
                        break;

                    requestedVersion = latestVersion;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Coordinated persistence error: {ex.Message}");
            }
            finally
            {
                _coordinatedPersistenceGate.Release();
            }
        }

        private CoordinatedChatPersistenceSnapshot CaptureCoordinatedChatPersistenceSnapshot(bool includeChatSession, bool includeWorkspaceState, bool includeAdvancedState, bool includeKvState)
        {
            if (_currentChatId < 0)
                return new CoordinatedChatPersistenceSnapshot
                {
                    AdvancedSnapshot = includeAdvancedState ? CaptureChatAdvancedStateSnapshot() : null,
                    WorkspaceSnapshot = includeWorkspaceState ? CaptureChatWorkspaceSnapshot() : null,
                    ActiveBranchId = _activeBranchId,
                    CanSaveKvState = includeKvState && !_isProcessing
                };

            return new CoordinatedChatPersistenceSnapshot
            {
                PendingPayload = new PendingChatPersistencePayload
                {
                    ChatId = _currentChatId,
                    ConversationTranscript = string.Join(Environment.NewLine, _chatMessages.Select(msg => $"[{msg.Role}] {msg.Content}"))
                },
                ChatSession = includeChatSession ? CaptureCurrentChatSessionSnapshot() : null,
                WorkspaceSnapshot = includeWorkspaceState ? CaptureChatWorkspaceSnapshot() : null,
                AdvancedSnapshot = includeAdvancedState ? CaptureChatAdvancedStateSnapshot() : null,
                ActiveBranchId = _activeBranchId,
                CanSaveKvState = includeKvState && !_isProcessing
            };
        }

        private string GetChatKvStatePath(int chatId)
        {
            return Path.Combine(KvStateFolder, $"chat_{chatId}.kvstate");
        }

        private string GetBranchKvStatePath(Guid branchId)
        {
            return Path.Combine(KvStateFolder, $"branch_{branchId:N}.kvstate");
        }

        private async Task CloneKvStateForBranchAsync(Guid branchId)
        {
            try
            {
                string sourcePath = GetChatKvStatePath(_currentChatId);
                string targetPath = GetBranchKvStatePath(branchId);

                if (!File.Exists(sourcePath))
                {
                    await TrySaveKvStateForCurrentChatAsync(CancellationToken.None);
                }

                if (File.Exists(sourcePath))
                {
                    await Task.Run(() => File.Copy(sourcePath, targetPath, true));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CloneKvStateForBranchAsync fallback: {ex.Message}");
            }
        }

        private async Task<bool> TrySaveKvStateAsync(string statePath, CancellationToken token)
        {
            try
            {
                if (_executor == null || _useGemma4LocalCliMode)
                    return false;

                Directory.CreateDirectory(KvStateFolder);

                // SaveState reads the live native KV cache. It MUST run under the
                // native-decode gate: this persistence is fired (fire-and-forget) at the
                // end of a turn, but the next turn's ResetExecutorContextAsync /
                // RebuildChatSessionWithPromptAsync DISPOSES this same context (and then
                // decodes into its replacement). A background SaveState overlapping that
                // dispose/decode is concurrent access to one llama.cpp context, which
                // aborts the whole process natively (ucrtbase 0xc0000409) — the
                // "freezes then crashes after 1-2 turns" race. Acquiring the gate
                // serializes the save behind any reset/decode, and snapshotting _executor
                // inside the gate guarantees it is not torn down mid-save.
                return await InferenceBackendService.RunScopedExclusiveAsync(InferenceBackendService.NormalChatScope, async () =>
                {
                    var executor = _executor;
                    if (executor == null)
                        return false;

                    await executor.SaveState(statePath, token).ConfigureAwait(false);
                    return true;
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"KV SaveState failed for '{statePath}': {ex.Message}");
                return false;
            }
        }

        private async Task<bool> TrySaveKvStateForCurrentChatAsync(CancellationToken token)
        {
            if (_currentChatId < 0)
                return false;

            return await TrySaveKvStateAsync(GetChatKvStatePath(_currentChatId), token);
        }

        private async Task TryLoadKvStateForCurrentChatAsync(CancellationToken token)
        {
            if (_currentChatId < 0)
                return;

            string statePath = GetChatKvStatePath(_currentChatId);
            bool loaded = await TryLoadKvStateAsync(statePath, token);
            if (!loaded)
            {
                await RebuildChatSessionFromMessagesAsync(token);
            }
        }

        private async Task TryLoadKvStateForBranchAsync(Guid branchId, CancellationToken token)
        {
            string statePath = GetBranchKvStatePath(branchId);
            bool loaded = await TryLoadKvStateAsync(statePath, token);
            if (!loaded)
            {
                await RebuildChatSessionFromMessagesAsync(token);
            }
        }

        private async Task<bool> TryLoadKvStateAsync(string statePath, CancellationToken token)
        {
            if (_executor == null || _model == null || _activeModelParams == null || _useGemma4LocalCliMode)
                return false;

            if (!File.Exists(statePath))
                return false;

            // Disposing the old context, creating a new one, and decoding the saved state
            // into it are all native-context mutations — serialize them on the same
            // native-decode gate every decode/reset uses so a concurrent stream (or a
            // background KV save) can never touch a context mid-teardown and abort the
            // process natively.
            return await InferenceBackendService.RunScopedExclusiveAsync(InferenceBackendService.NormalChatScope, async () =>
            {
                // Free the old KV cache BEFORE allocating the new one. Keeping both alive
                // doubles peak VRAM and aborts the process on CUDA OOM. Allocation happens
                // off the UI thread — it can take seconds for large contexts.
                var oldExecutor = _executor;
                _executor = null;
                _chatSession = null;
                try { oldExecutor?.Context?.Dispose(); } catch { }

                try
                {
                    var newContext = await Task.Run(() => LlamaContextFactory.CreateContext(_model, _activeModelParams), token).ConfigureAwait(false);
                    // CreateLocalExecutor (not a bare InteractiveExecutor) re-attaches the mmproj
                    // vision projector when one is loaded, so image analysis survives a KV reload.
                    var newExecutor = CreateLocalExecutor(newContext);

                    await newExecutor.LoadState(statePath, token).ConfigureAwait(false);

                    _executor = newExecutor;
                    await Dispatcher.InvokeAsync(RebuildChatSession);
                    return true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"KV LoadState failed for '{statePath}': {ex.Message}");

                    // The old context is already gone — recreate a fresh executor so the
                    // caller's history-replay fallback has a live session to rebuild into.
                    try
                    {
                        var recoveryContext = await Task.Run(() => LlamaContextFactory.CreateContext(_model, _activeModelParams), token).ConfigureAwait(false);
                        _executor = CreateLocalExecutor(recoveryContext);
                        await Dispatcher.InvokeAsync(RebuildChatSession);
                    }
                    catch (Exception recoveryEx)
                    {
                        Debug.WriteLine($"KV state recovery context creation failed: {recoveryEx.Message}");
                    }

                    return false;
                }
            }).ConfigureAwait(false);
        }

        private async Task RebuildChatSessionFromMessagesAsync(CancellationToken token)
        {
            try
            {
                if (_executor == null || _chatSession == null || _useGemma4LocalCliMode)
                    return;

                RebuildChatSession();

                // Snapshot the UI-bound messages on the current thread, then replay them
                // under the native-decode gate: AddAndProcess* decode into the live
                // context, so they must never overlap another decode or a context
                // teardown (concurrent native access aborts the process).
                var replayMessages = _chatMessages.Select(CloneMessageForInferenceContext).ToList();

                await InferenceBackendService.RunScopedExclusiveAsync(InferenceBackendService.NormalChatScope, async () =>
                {
                    var session = _chatSession;
                    if (session == null)
                        return;

                    bool lastAcceptedWasUser = false;
                    foreach (var msg in replayMessages)
                    {
                        if (string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrWhiteSpace(msg.Content))
                            {
                                await session.AddAndProcessUserMessage(msg.Content ?? string.Empty, token).ConfigureAwait(false);
                                lastAcceptedWasUser = true;
                            }
                        }
                        else if (string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                        {
                            if (lastAcceptedWasUser && !string.IsNullOrWhiteSpace(msg.Content))
                            {
                                await session.AddAndProcessAssistantMessage(msg.Content ?? string.Empty, token).ConfigureAwait(false);
                                lastAcceptedWasUser = false;
                            }
                        }
                    }
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"RebuildChatSessionFromMessagesAsync fallback failed: {ex.Message}");
            }
        }

        private void AddChatMessage(string role, string content, IReadOnlyList<string>? attachedImageSources = null)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(() => AddChatMessage(role, content, attachedImageSources));
                return;
            }

            if (IsNormalChatNotificationRole(role))
            {
                ShowTransientStatus(content);
                return;
            }

            var msg = new ChatMessage(role, content)
            {
                AttachedImageSources = attachedImageSources?.ToList() ?? new List<string>()
            };
            msg.Importance = SmartContextCompactionEngine.ClassifyImportance(role, content, false);
            _chatMessages.Add(msg);

            if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                UpdateCurrentChatTitle(content);

            var activeBranch = _branches.FirstOrDefault(b => b.Id == _activeBranchId);
            if (activeBranch != null)
            {
                activeBranch.Messages.Add(new ChatMessageState
                {
                    Id = msg.Id,
                    Role = msg.Role,
                    Content = msg.Content,
                    ThinkingContent = msg.ThinkingContent,
                    ThinkingHeaderText = msg.ThinkingHeaderText,
                    ModelLabel = msg.ModelLabel,
                    Timestamp = msg.Timestamp,
                    Importance = msg.Importance.ToString(),
                    IsCompactionProtected = msg.IsCompactionProtected,
                    IsCompactionMarker = msg.IsCompactionMarker,
                    CompactionSummaries = msg.CompactionSummaries,
                    CloudPromptTokens = msg.CloudPromptTokens,
                    CloudCompletionTokens = msg.CloudCompletionTokens,
                    CloudTotalTokens = msg.CloudTotalTokens,
                    CanvasReplyText = msg.CanvasReplyText,
                    AttachedImageSources = msg.AttachedImageSources.ToList()
                });
            }

            ScrollChatToEnd(resume: string.Equals(role, "user", StringComparison.OrdinalIgnoreCase));
            UpdateTokenUsageIndicator();
            UpdateNormalChatChrome();
            if (!_isProcessing)
            {
                SaveChatAdvancedState();
                _ = QueueWorkspaceStateSaveAsync();
            }
        }

        /// <summary>
        /// Keeps the newest text in view while the reader is at the bottom. <paramref name="resume"/>
        /// (a message sent, a chat opened) jumps to the end and follows again even if they had scrolled up.
        /// </summary>
        private void ScrollChatToEnd(bool resume = false)
        {
            if (ChatDisplay == null || _chatMessages.Count == 0)
                return;

            if (resume)
                _chatFollowResumePending = true;

            if (_chatScrollPending)
                return;

            _chatScrollPending = true;
            _ = Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    EnsureChatDisplayScrollViewer();
                    if (_chatFollowResumePending)
                    {
                        _chatFollowResumePending = false;
                        _chatScrollFollower?.Resume();
                    }
                    else
                    {
                        _chatScrollFollower?.FollowIfFollowing();
                    }
                }
                finally
                {
                    _chatScrollPending = false;
                }
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        private void ChatDisplay_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            EnsureChatDisplayScrollViewer();
            if (_chatDisplayScrollViewer == null)
                return;

            _chatScrollFollower?.NoteWheel(e.Delta);
            double nextOffset = _chatDisplayScrollViewer.VerticalOffset - e.Delta;
            nextOffset = Math.Max(0, Math.Min(nextOffset, _chatDisplayScrollViewer.ScrollableHeight));
            _chatDisplayScrollViewer.ScrollToVerticalOffset(nextOffset);
            e.Handled = true;
        }

        private void EnsureChatDisplayScrollViewer()
        {
            if (_chatDisplayScrollViewer != null)
                return;

            _chatDisplayScrollViewer = FindDescendant<ScrollViewer>(ChatDisplay);
            if (_chatDisplayScrollViewer != null)
                _chatScrollFollower = new ChatScrollFollower(_chatDisplayScrollViewer);
        }

        private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
        {
            if (root == null)
                return null;

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is T match)
                    return match;

                T? nested = FindDescendant<T>(child);
                if (nested != null)
                    return nested;
            }

            return null;
        }

        private async Task QueueWorkspaceStateSaveAsync()
        {
            await QueueCoordinatedChatPersistenceAsync(includeChatSession: false, includeWorkspaceState: true, includeAdvancedState: false, includeKvState: false).ConfigureAwait(false);
        }

        private async Task QueueAdvancedStateSaveAsync()
        {
            await QueueCoordinatedChatPersistenceAsync(includeChatSession: false, includeWorkspaceState: false, includeAdvancedState: true, includeKvState: false).ConfigureAwait(false);
        }

        private async Task LoadWorkspaceStateAsync()
        {
            try
            {
                var snapshot = await _chatWorkspaceStatePersistence.LoadAsync();
                if (!string.IsNullOrWhiteSpace(_chatWorkspaceStatePersistence.LastLoadStatusMessage))
                    ShowTransientStatus(_chatWorkspaceStatePersistence.LastLoadStatusMessage);
                if (snapshot == null || snapshot.Messages.Count == 0)
                    return;

                Dispatcher.Invoke(() =>
                {
                    _modelName = string.IsNullOrWhiteSpace(snapshot.ModelName) ? _modelName : snapshot.ModelName;
                    _currentChatId = snapshot.CurrentChatId;
                    RefreshTitleBarChatTitle();
                    _chatMessages.Clear();
                    _chatDocuments.Clear();
                    foreach (var msg in snapshot.Messages)
                    {
                        if (IsNormalChatNotificationRole(msg.Role))
                            continue;

                        _chatMessages.Add(new ChatMessage(msg.Role, msg.Content)
                        {
                            Id = msg.Id,
                            ThinkingContent = msg.ThinkingContent,
                            ModelLabel = msg.ModelLabel,
                            Timestamp = msg.Timestamp,
                            CloudPromptTokens = msg.CloudPromptTokens,
                            CloudCompletionTokens = msg.CloudCompletionTokens,
                            CloudTotalTokens = msg.CloudTotalTokens,
                            CanvasReplyText = msg.CanvasReplyText,
                            Importance = Enum.TryParse<MessageImportance>(msg.Importance, out var restoredImportance) ? restoredImportance : MessageImportance.Low,
                            IsCompactionProtected = msg.IsCompactionProtected,
                            IsCompactionMarker = msg.IsCompactionMarker,
                            CompactionSummaries = msg.CompactionSummaries
                        });
                    }
                    foreach (var doc in snapshot.AttachedDocuments ?? [])
                    {
                        if (!string.IsNullOrWhiteSpace(doc?.Name) && (!string.IsNullOrWhiteSpace(doc.Content) || !string.IsNullOrWhiteSpace(doc.Base64Data)))
                        {
                            doc.IsPending = false; // restored from a saved workspace — already sent
                            _chatDocuments.Add(doc);
                        }
                    }
                    RebuildChatDocumentIndex();
                    RefreshAttachmentTray();
                    UpdateHeaderDisplay();
                    ScrollChatToEnd(resume: true);
                    UpdateTokenUsageIndicator();
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Workspace state load error: {ex.Message}");
            }
        }

        private async Task ShowNonIntrusiveErrorAsync(string message)
        {
            await _notificationGate.WaitAsync();
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    ErrorNotificationText.Text = message;
                    ErrorNotificationBar.Visibility = Visibility.Visible;
                });

                await Task.Delay(3200);

                await Dispatcher.InvokeAsync(() =>
                {
                    ErrorNotificationBar.Visibility = Visibility.Collapsed;
                    ErrorNotificationText.Text = string.Empty;
                });
            }
            finally
            {
                _notificationGate.Release();
            }
        }

        private void UpdateUIState(bool isReady)
        {
            bool canSend = _cloudModeActive
                ? _openRouterChatService.HasAnyValidCloudCredential
                : (_chatSession != null || _useGemma4LocalCliMode);
            bool hasInput = !string.IsNullOrWhiteSpace(InputBox?.Text);
            SendButton.IsEnabled = isReady && canSend && hasInput;
            StopButton.IsEnabled = !isReady && _isProcessing;
            InputBox.IsEnabled = isReady;
        }

        private void WorkplaceCouncilPetToggleRequested(bool enabled)
        {
            SetCouncilPetEnabled(enabled);
        }

        private void WorkplaceCouncilPetStatusChanged(string role, string message)
        {
            _councilPetWindow?.UpdateStatus(role, message);
        }

        private void SetCouncilPetEnabled(bool enabled)
        {
            if (!enabled)
            {
                if (_councilPetWindow != null)
                {
                    _councilPetWindow.DisableRequested -= CouncilPetWindow_DisableRequested;
                    _councilPetWindow.Close();
                    _councilPetWindow = null;
                }

                WorkplaceViewControl?.SetCouncilPetEnabled(false);
                return;
            }

            if (_councilPetWindow == null)
            {
                _councilPetWindow = new CouncilPetWindow();
                _councilPetWindow.DisableRequested += CouncilPetWindow_DisableRequested;
                _councilPetWindow.UpdateStatus("Council Bit", "Watching the council.");
                _councilPetWindow.Show();
            }
            else
            {
                if (!_councilPetWindow.IsVisible)
                    _councilPetWindow.Show();
            }

            WorkplaceViewControl?.SetCouncilPetEnabled(true);
        }

        private void CouncilPetWindow_DisableRequested(object? sender, EventArgs e)
        {
            SetCouncilPetEnabled(false);
        }

        private void SwitchToChat_Click(object sender, RoutedEventArgs e)
        {
            if (_isViewTransitionAnimating)
            {
                _pendingViewSwitch = () => SwitchToChat_Click(sender, e);
                return;
            }
            if (ChatView.Visibility == Visibility.Visible)
                return;

            SaveCurrentWorkplaceChat();

            var active = GetActiveContentView();
            AnimateViewSwitch(active, ChatView);

            ChatTabButton.Style = (Style)this.Resources["ActiveNavigationTabButtonStyle"];
            WorkplaceTabButton.Style = (Style)this.Resources["InactiveNavigationTabButtonStyle"];
            PersonaTabButton.Style = (Style)this.Resources["InactiveNavigationTabButtonStyle"];
            SetNormalChatSidebarActionsVisible(true);
            SetProjectCanvasToggleTarget(ProjectCanvasToggleTarget.NormalChat);
            // Attachments are global, so a change made on the other tab has to show here.
            RefreshCapabilityUi();
            SetWorkplaceTabActive(false);
            ShowSidebarSection(workplace: false);

            // If a local council run freed the chat model to make room on the GPU, bring it back
            // now that the user is returning to chat.
            if (_chatModelReleasedForCouncil)
                _ = RestoreChatModelAfterCouncilAsync();
        }

        private void SwitchToWorkplace_Click(object sender, RoutedEventArgs e)
        {
            if (_isViewTransitionAnimating)
            {
                _pendingViewSwitch = () => SwitchToWorkplace_Click(sender, e);
                return;
            }
            if (WorkplaceViewControl.Visibility == Visibility.Visible)
                return;

            SaveCurrentChat();

            var active = GetActiveContentView();
            AnimateViewSwitch(active, WorkplaceViewControl);

            ChatTabButton.Style = (Style)this.Resources["InactiveNavigationTabButtonStyle"];
            WorkplaceTabButton.Style = (Style)this.Resources["ActiveNavigationTabButtonStyle"];
            PersonaTabButton.Style = (Style)this.Resources["InactiveNavigationTabButtonStyle"];
            SetNormalChatSidebarActionsVisible(false);
            SetProjectCanvasToggleTarget(ProjectCanvasToggleTarget.Workplace);
            WorkplaceViewControl.RefreshCapabilityCounts();
            SetWorkplaceTabActive(true);
            ShowSidebarSection(workplace: true);

            // Initialize Workplace with its own session via the executor
            if (_executor != null)
            {
                uint contextSize = (uint)CtxSlider.Value;
                WorkplaceViewControl.InitializeWithSession(_executor, contextSize);
            }
        }

        private void SwitchToPersona_Click(object sender, RoutedEventArgs e)
        {
            if (_isViewTransitionAnimating)
            {
                _pendingViewSwitch = () => SwitchToPersona_Click(sender, e);
                return;
            }
            if (PersonaMemoryView.Visibility == Visibility.Visible)
                return;

            SaveCurrentWorkplaceChat();

            var active = GetActiveContentView();
            AnimateViewSwitch(active, PersonaMemoryView);
            ChatTabButton.Style = (Style)this.Resources["InactiveNavigationTabButtonStyle"];
            WorkplaceTabButton.Style = (Style)this.Resources["InactiveNavigationTabButtonStyle"];
            PersonaTabButton.Style = (Style)this.Resources["ActiveNavigationTabButtonStyle"];
            SetNormalChatSidebarActionsVisible(false);
            SetProjectCanvasToggleTarget(ProjectCanvasToggleTarget.None);
            SetWorkplaceTabActive(false);
            ShowSidebarSection(workplace: false);
        }

        private void SetNormalChatSidebarActionsVisible(bool visible)
        {
            Visibility visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            NewChatButton.Visibility = visibility;
            ChatHistorySearchPanel.Visibility = visibility;
            ImportModelSidebarButton.Visibility = visibility;
        }

        private UIElement GetActiveContentView()
        {
            if (WorkplaceViewControl.Visibility == Visibility.Visible)
                return WorkplaceViewControl;
            if (PersonaMemoryView.Visibility == Visibility.Visible)
                return PersonaMemoryView;
            return ChatView;
        }

        private void AnimateViewSwitch(UIElement hideElement, UIElement showElement)
        {
            WorkplaceViewControl?.CloseAllPopups();
            CloseMcpMentionPopup();
            SkillsPopup.IsOpen = false;
            PluginsPopup.IsOpen = false;
            _isViewTransitionAnimating = true;
            showElement.Visibility = Visibility.Visible;

            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };

            var hideAnimation = new DoubleAnimation
            {
                Duration = TimeSpan.FromMilliseconds(160),
                From = 1,
                To = 0,
                EasingFunction = ease
            };

            hideAnimation.Completed += (_, _) =>
            {
                hideElement.Visibility = Visibility.Collapsed;
                hideElement.Opacity = 1;

                showElement.Opacity = 0;
                var showAnimation = new DoubleAnimation
                {
                    Duration = TimeSpan.FromMilliseconds(160),
                    From = 0,
                    To = 1,
                    EasingFunction = ease
                };

                showAnimation.Completed += (_, _) =>
                {
                    _isViewTransitionAnimating = false;
                    var pending = _pendingViewSwitch;
                    _pendingViewSwitch = null;
                    pending?.Invoke();
                };
                showElement.BeginAnimation(UIElement.OpacityProperty, showAnimation);
            };

            hideElement.BeginAnimation(UIElement.OpacityProperty, hideAnimation);
        }

        protected override void OnClosed(EventArgs e)
        {
            _pendingViewSwitch = null;
            DisposeSystemTray();
            _openRouterChatService.TokenUsageRecorded -= OpenRouterChatService_TokenUsageRecorded;
            StopOpenRouterUsageRefresh();
            if (_councilPetWindow != null)
            {
                _councilPetWindow.DisableRequested -= CouncilPetWindow_DisableRequested;
                _councilPetWindow.Close();
                _councilPetWindow = null;
            }

            if (!_isUpdateShutdownRequested)
            {
                SaveCurrentWorkplaceChat();
                SaveCurrentChat();
                try
                {
                    QueueCoordinatedChatPersistenceAsync(includeChatSession: true, includeWorkspaceState: true, includeAdvancedState: true, includeKvState: false, waitForGateWhenBusy: false).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Shutdown persistence error: {ex}");
                    try { BackendLogService.LogErrorAsync("MainWindow.ShutdownPersistence", ex).GetAwaiter().GetResult(); } catch { }
                }
            }
            base.OnClosed(e);

            // Reaching OnClosed means this really is a close: OnClosing already cancelled and
            // returned if Axiom was meant to hide in the tray instead. So from here the process
            // MUST end, and two things previously stopped that.
            ShutdownRemainingWindows();
            // Armed before the cleanup below, not after, so the deadline covers that cleanup too
            // rather than starting only once it finishes. The critical work writes its clean-exit
            // marker first and takes well under the deadline.
            StartExitWatchdog();
            // Done here rather than left to App.OnExit, which was measured entering and never
            // returning. With this complete, a forced exit skips nothing that matters.
            App.PerformCriticalShutdown();
        }

        /// <summary>
        /// Closes every window other than this one so WPF's OnLastWindowClose can fire.
        /// </summary>
        /// <remarks>
        /// A window that was only hidden still counts as open, and any secondary window left
        /// behind — the Computer Use HUD or pointer overlay, the council pet — keeps a windowless
        /// process running with nothing on screen to close.
        /// </remarks>
        private void ShutdownRemainingWindows()
        {
            try
            {
                foreach (Window window in Application.Current?.Windows.OfType<Window>().ToArray() ?? [])
                {
                    if (ReferenceEquals(window, this))
                        continue;
                    try { window.Close(); } catch { }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Window cleanup on shutdown failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Guarantees the process terminates after the window closes.
        /// </summary>
        /// <remarks>
        /// Graceful shutdown gets a full grace period first; this only fires if something still
        /// holds the process afterwards. An orphaned Axiom is not a cosmetic problem — it holds
        /// its own executable open, which blocks builds and is the documented cause of the update
        /// failures this app has already had to work around. The forced exit is logged so the
        /// underlying leak stays visible rather than being papered over.
        /// </remarks>
        private static void StartExitWatchdog()
        {
            var watchdog = new Thread(() =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(3));
                try
                {
                    BackendLogService.LogEventAsync("MainWindow.ExitWatchdog",
                        "The process was still alive 3s after the main window closed; forcing exit to avoid an orphaned instance.")
                        .GetAwaiter().GetResult();
                }
                catch
                {
                }

                // Environment.Exit runs finalizers and ProcessExit handlers, and was measured
                // hanging exactly like the shutdown it is meant to rescue. Arm the hard kill on a
                // SEPARATE thread first, so a hung Exit cannot take the rescue down with it.
                StartTerminationBackstop();
                Environment.Exit(0);
            })
            {
                // Background, so a normal exit simply takes this thread with it and the watchdog
                // never runs. It can only ever fire when the process was not going to exit.
                IsBackground = true,
                Name = "AxiomExitWatchdog",
                Priority = ThreadPriority.BelowNormal
            };
            watchdog.Start();
        }

        /// <summary>
        /// Terminates the process outright if the graceful exit above is still stuck.
        /// </summary>
        /// <remarks>
        /// Kill() runs no finalizers and no ProcessExit handlers, which is the point: everything
        /// gentler has already been tried and measured to hang. All shutdown persistence completed
        /// in OnClosed long before this can fire, so there is nothing left to flush.
        /// </remarks>
        private static void StartTerminationBackstop()
        {
            var backstop = new Thread(() =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(2));
                try { Process.GetCurrentProcess().Kill(); } catch { }
            })
            {
                IsBackground = true,
                Name = "AxiomTerminationBackstop",
                Priority = ThreadPriority.BelowNormal
            };
            backstop.Start();
        }
    }
}
