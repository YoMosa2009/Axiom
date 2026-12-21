using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using Malx_AI.Mcp;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Malx_AI
{
    public partial class MainWindow
    {
        internal const string ProjectCanvasMentionHandle = "ProjectCanvas";
        private const string ProjectCanvasMentionId = "axiom-project-canvas";
        private const string NormalProjectCanvasVirtualHostName = "normal-canvas.local";
        private static readonly string NormalProjectCanvasVirtualRoot =
            Path.Combine(Path.GetTempPath(), "Axiom", "NormalProjectCanvas");

        private ArtifactRenderInfo _normalProjectCanvasArtifact = ArtifactRenderInfo.None(string.Empty);
        private bool _normalProjectCanvasExpanded;
        private bool _normalProjectCanvasPreviewMode = true;
        private bool _normalProjectCanvasWebViewReady;
        private bool _normalProjectCanvasWebViewInitializing;
        private bool _normalProjectCanvasPaneAnimating;
        private string _normalProjectCanvasNavigationSource = string.Empty;

        private static McpConnectorInfo CreateProjectCanvasMentionOption() => new()
        {
            Id = ProjectCanvasMentionId,
            Handle = ProjectCanvasMentionHandle,
            DisplayName = "Project Canvas",
            Description = "Render the completed response as an artifact in Normal Chat.",
            Kind = McpConnectorKind.GitHub,
            LogoGlyph = "\u25C7",
            IsConnected = true,
            AccountLabel = "Artifact rendering \u00B7 all models"
        };

        private static bool ProjectCanvasMentionMatches(string? query)
        {
            string normalized = (query ?? string.Empty).Trim();
            return normalized.Length == 0
                || ProjectCanvasMentionHandle.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                || "Project Canvas".Contains(normalized, StringComparison.OrdinalIgnoreCase)
                || "artifact".Contains(normalized, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsProjectCanvasRequested(string? userMessage)
        {
            if (string.IsNullOrWhiteSpace(userMessage))
                return false;

            return McpMentionHelper.GetCompleteMentionHandles(
                    userMessage,
                    new[] { ProjectCanvasMentionHandle })
                .Count > 0
                // "create a SVG bar graph", "make a PDF report": the user should not have to know
                // the @ProjectCanvas handle (owner logs, 2026-12-08: two such turns never rendered).
                || NormalChatToolHarness.LooksLikeCanvasRequest(userMessage);
        }

        /// <summary>A follow-up that edits the artifact already open in the canvas ("fix the Next button").</summary>
        private bool IsCanvasFollowUpTurn(string? userMessage)
            => _normalProjectCanvasArtifact.SupportsPreview
               && !string.IsNullOrWhiteSpace(_normalProjectCanvasArtifact.RawSource)
               && NormalChatToolHarness.LooksLikeCanvasFollowUp(userMessage);

        private bool IsGenericCanvasTurn(string? userMessage)
            => IsProjectCanvasRequested(userMessage) || IsCanvasFollowUpTurn(userMessage);

        private const int CanvasFollowUpSourceCharacterLimit = 80_000;

        /// <summary>
        /// The canvas size and, on a follow-up, the current artifact source, so the model edits
        /// the real thing instead of saying "I can't see the code".
        /// </summary>
        private string BuildNormalChatCanvasContextBlock(string userMessage)
        {
            var block = new System.Text.StringBuilder();
            double paneWidth = _normalProjectCanvasExpanded && NormalProjectCanvasPane.ActualWidth > 1
                ? NormalProjectCanvasPane.ActualWidth
                : GetNormalProjectCanvasTargetWidth();
            double paneHeight = NormalProjectCanvasPane.ActualHeight > 1
                ? NormalProjectCanvasPane.ActualHeight
                : Math.Max(400, (ChatView?.ActualHeight ?? ActualHeight) - 120);
            string sizeHint = NormalChatToolHarness.BuildCanvasSizeHint(paneWidth - 24, paneHeight - 64,
                GetNormalProjectCanvasExpandedWidth() - 24);
            if (sizeHint.Length > 0)
                block.AppendLine(sizeHint);

            if (IsCanvasFollowUpTurn(userMessage))
            {
                string source = _normalProjectCanvasArtifact.RawSource ?? string.Empty;
                if (source.Length > CanvasFollowUpSourceCharacterLimit)
                    source = source[..CanvasFollowUpSourceCharacterLimit] + "\n<!-- [Axiom] source truncated -->";
                block.AppendLine("[CURRENT PROJECT CANVAS ARTIFACT]");
                block.AppendLine("This is the artifact currently open in Project Canvas, which you made earlier. The user's message refers to it. "
                    + "Fix or change it as asked, check the script for errors (for example a variable declared twice), and return the COMPLETE updated artifact, not a diff.");
                block.AppendLine(source);
                block.AppendLine("[/CURRENT PROJECT CANVAS ARTIFACT]");
            }

            return block.ToString().Trim();
        }

        /// <summary>
        /// The attached Skill, if any, that turns this turn into a rendered artifact. An explicit
        /// @ProjectCanvas mention still works on its own; a Skill simply means the user does not
        /// have to type it for work the Skill exists to render.
        /// </summary>
        private SkillCanvasDirective? ResolveNormalChatCanvasDirective(string userMessage)
            => _capabilityRegistry.ResolveCanvasDirective(userMessage);

        /// <summary>
        /// The composer directive a small local model's turn was prepared with (see
        /// SmallModelCanvasPlanner); consumed by the next artifact routing.
        /// </summary>
        private SkillCanvasDirective? _activeSmallModelCanvasDirective;

        private bool ShouldRouteNormalChatToCanvas(string userMessage)
            => IsGenericCanvasTurn(userMessage) || ResolveNormalChatCanvasDirective(userMessage) != null;

        private string BuildNormalChatProjectCanvasInstruction(string userMessage, LocalModelCapabilityProfile? capability = null)
        {
            SkillCanvasDirective? directive = ResolveNormalChatCanvasDirective(userMessage);
            string canvasContext = BuildNormalChatCanvasContextBlock(userMessage);
            if (directive != null)
            {
                // A Skill's own contract is more specific than the generic canvas prompt, and the
                // two stacked would contradict each other for small models.
                string skillInstruction = directive.BuildSystemInstruction(
                    "Normal Chat",
                    LocalModelCapabilityProfile.ResolveCanvasTier(capability));
                return string.IsNullOrEmpty(canvasContext) ? skillInstruction : skillInstruction + "\n" + canvasContext;
            }

            if (!IsGenericCanvasTurn(userMessage))
                return string.Empty;

            return """
[PROJECT CANVAS MODE]
This turn asks for a visual or document deliverable that Axiom shows in Project Canvas. Produce a concrete renderable artifact, not only an explanation. Return the complete artifact source in the final answer so Axiom can route it to Project Canvas. Prefer one self-contained HTML document with inline CSS and JavaScript for interactive, animated, calculated, or stateful work; standalone SVG is suitable for static vector work; Markdown is suitable for a formatted document. Do not use external URLs, CDNs, fonts, scripts, stylesheets, images, or libraries because the canvas is offline. Make the artifact responsive to its container and avoid fixed viewport or page widths. Before the artifact, write one or two short, natural sentences to the user saying what you made; Axiom shows them in the chat while the artifact opens in Project Canvas, so do not describe it at length or repeat it. Calculator, Python, and Java sandbox tools are optional accuracy aids: use them only when they materially help with math, data, validation, or code execution. Do not claim a tool was used unless its result is present. Skip extended step-by-step deliberation before answering: do not silently draft or rewrite the artifact in a hidden reasoning pass first. Go straight to writing the complete artifact as your visible answer.
""" + "\n" + ArtifactLibraries.PromptNote + """

[/PROJECT CANVAS MODE]
""" + (string.IsNullOrEmpty(canvasContext) ? string.Empty : "\n" + canvasContext);
        }

        /// <summary>
        /// Routes a finished Normal Chat reply's artifact into Project Canvas and, when it lands
        /// there, swaps the bubble to the conversational reply so the artifact is not rendered a
        /// second time inside the chat. Same behaviour for local, Hybrid Local, and cloud models.
        /// </summary>
        private void ApplyNormalChatCanvasRouting(ChatMessage? message, string userMessage, string responseText)
        {
            ArtifactRenderInfo? artifact = TryRouteNormalChatArtifact(userMessage, responseText, out bool composedFromOutline);
            if (artifact == null && message?.HasCanvasArtifact == true)
            {
                // No Skill or @ProjectCanvas asked for it, but the model answered with a whole
                // HTML document anyway; the bubble already shows a reply, so show the page too.
                ArtifactRenderInfo raw = ArtifactRenderService.DetectForNormalChat(responseText);
                if (raw.SupportsPreview)
                    ShowNormalProjectCanvasArtifact(raw);
                return;
            }

            if (message == null || artifact == null)
                return;

            // A deck Axiom composed from a small model's outline has no lead-in of its own: the whole
            // response IS the outline, which would otherwise be echoed back as the "reply".
            string reply = ArtifactRenderService.BuildCanvasChatReply(composedFromOutline ? null : responseText, artifact);
            message.CanvasReplyText = reply;

            foreach (var branch in _branches)
            {
                ChatMessageState? state = branch.Messages.FirstOrDefault(m => m.Id == message.Id);
                if (state != null)
                    state.CanvasReplyText = reply;
            }
        }

        private void OpenMessageInProjectCanvas_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not ChatMessage message || string.IsNullOrWhiteSpace(message.Content))
                return;

            ArtifactRenderInfo artifact = ArtifactRenderService.DetectForNormalChat(message.Content);
            if (CanvasFileArtifact.TryParse(message.Content, null, out CanvasFile? namedFile) && namedFile != null)
            {
                artifact = CanvasFileArtifact.ToArtifact(namedFile);
            }
            else if (!artifact.SupportsPreview || artifact.Kind == ArtifactKind.Document)
            {
                // Small-model replies are structured text Axiom composed the artifact from.
                foreach (string format in new[] { SkillSmallModelFormats.Outline, SkillSmallModelFormats.Chart, SkillSmallModelFormats.Markdown })
                {
                    if (SkillArtifactComposer.TryCompose(format, message.Content, out string composedHtml))
                    {
                        ArtifactRenderInfo composed = ArtifactRenderService.DetectForNormalChat(composedHtml);
                        if (composed.SupportsPreview)
                        {
                            artifact = composed;
                            break;
                        }
                    }
                }
            }

            if (artifact.SupportsPreview)
                ShowNormalProjectCanvasArtifact(artifact);
            else
                ShowTransientStatus("This reply's artifact could not be reopened.");
        }

        private ArtifactRenderInfo? TryRouteNormalChatArtifact(string userMessage, string responseText, out bool composedFromOutline)
        {
            composedFromOutline = false;
            // A small local model's plan applies to the one turn it was made for.
            SkillCanvasDirective? smallModelDirective = _activeSmallModelCanvasDirective;
            _activeSmallModelCanvasDirective = null;

            if (string.IsNullOrWhiteSpace(responseText))
                return null;

            SkillCanvasDirective? directive = smallModelDirective ?? ResolveNormalChatCanvasDirective(userMessage);
            if (directive == null && !IsGenericCanvasTurn(userMessage))
                return null;

            ArtifactRenderInfo artifact = ArtifactRenderService.DetectForNormalChat(responseText);
            if (CanvasFileArtifact.TryParse(responseText, null, out CanvasFile? namedFile) && namedFile != null)
            {
                artifact = CanvasFileArtifact.ToArtifact(namedFile);
            }
            else if (directive != null && (!artifact.SupportsPreview || artifact.Kind == ArtifactKind.Document)
                && SkillArtifactComposer.TryCompose(directive.SmallModelFormat, responseText, out string composedHtml))
            {
                artifact = ArtifactRenderService.DetectForNormalChat(composedHtml);
                composedFromOutline = true;
            }

            if (!artifact.SupportsPreview)
            {
                NormalProjectCanvasStatusText.Text = "The response did not contain a renderable artifact.";
                return null;
            }

            if (directive != null)
                ShowTransientStatus($"{directive.SkillName} rendered the result in Project Canvas.");

            ShowNormalProjectCanvasArtifact(artifact);
            return artifact;
        }

        private void ShowNormalProjectCanvasArtifact(ArtifactRenderInfo artifact)
        {
            _normalProjectCanvasArtifact = artifact;
            _normalProjectCanvasPreviewMode = true;
            _normalProjectCanvasNavigationSource = string.Empty;
            NormalProjectCanvasSourceView.Text = artifact.RawSource ?? string.Empty;
            string artifactTitle = ArtifactRenderService.ExtractArtifactTitle(artifact);
            NormalProjectCanvasStatusText.Text = string.IsNullOrWhiteSpace(artifactTitle) ? artifact.DisplayTitle : artifactTitle;
            NormalProjectCanvasPreviewButton.IsEnabled = true;
            NormalProjectCanvasSourceButton.IsEnabled = true;
            NormalProjectCanvasCopyButton.IsEnabled = true;
            NormalProjectCanvasSaveButton.IsEnabled = true;
            NormalProjectCanvasEmptyState.Visibility = Visibility.Collapsed;
            RefreshNormalProjectCanvasMode();
            SetNormalProjectCanvasExpanded(true, animated: true);
            _ = RenderNormalProjectCanvasAsync();
        }

        private enum ProjectCanvasToggleTarget
        {
            None,
            NormalChat,
            Workplace
        }

        private ProjectCanvasToggleTarget _projectCanvasToggleTarget = ProjectCanvasToggleTarget.NormalChat;
        private bool _isSyncingProjectCanvasToggle;

        // Called on every tab switch: the tab-bar toggle belongs to whichever tab has a canvas.
        private void SetProjectCanvasToggleTarget(ProjectCanvasToggleTarget target)
        {
            _projectCanvasToggleTarget = target;
            ProjectCanvasToggleButton.Visibility = target == ProjectCanvasToggleTarget.None
                ? Visibility.Collapsed
                : Visibility.Visible;
            SyncProjectCanvasToggle();
        }

        // Mirrors the active tab's canvas state onto the toggle without re-triggering it.
        private void SyncProjectCanvasToggle()
        {
            bool isOpen = _projectCanvasToggleTarget switch
            {
                ProjectCanvasToggleTarget.NormalChat => _normalProjectCanvasExpanded,
                ProjectCanvasToggleTarget.Workplace => WorkplaceViewControl.IsProjectCanvasShown,
                _ => false
            };

            _isSyncingProjectCanvasToggle = true;
            try
            {
                ProjectCanvasToggleButton.IsChecked = isOpen;
                ProjectCanvasToggleButton.ToolTip = isOpen ? "Hide Project Canvas" : "Show Project Canvas";
            }
            finally
            {
                _isSyncingProjectCanvasToggle = false;
            }
        }

        private void WorkplaceView_ProjectCanvasShownChanged(object? sender, EventArgs e)
        {
            if (_projectCanvasToggleTarget == ProjectCanvasToggleTarget.Workplace)
                SyncProjectCanvasToggle();
        }

        // Driven by Checked/Unchecked rather than Click so mouse, keyboard and UI Automation
        // toggles all behave the same.
        private void ProjectCanvasToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_isSyncingProjectCanvasToggle)
                return;

            bool open = ProjectCanvasToggleButton.IsChecked == true;
            switch (_projectCanvasToggleTarget)
            {
                case ProjectCanvasToggleTarget.NormalChat when open != _normalProjectCanvasExpanded:
                    SetNormalProjectCanvasExpanded(open, animated: true);
                    if (open)
                        _ = RenderNormalProjectCanvasAsync();
                    break;
                case ProjectCanvasToggleTarget.Workplace:
                    WorkplaceViewControl.SetProjectCanvasShown(open);
                    break;
            }

            SyncProjectCanvasToggle();
        }

        private void NormalProjectCanvasClose_Click(object sender, RoutedEventArgs e)
            => SetNormalProjectCanvasExpanded(false, animated: true);

        private void NormalProjectCanvasPreview_Click(object sender, RoutedEventArgs e)
        {
            if (!_normalProjectCanvasArtifact.SupportsPreview)
                return;

            _normalProjectCanvasPreviewMode = true;
            RefreshNormalProjectCanvasMode();
            _ = RenderNormalProjectCanvasAsync();
        }

        private void NormalProjectCanvasSource_Click(object sender, RoutedEventArgs e)
        {
            if (!_normalProjectCanvasArtifact.SupportsPreview)
                return;

            _normalProjectCanvasPreviewMode = false;
            RefreshNormalProjectCanvasMode();
        }

        private void RefreshNormalProjectCanvasMode()
        {
            bool hasArtifact = _normalProjectCanvasArtifact.SupportsPreview;
            NormalProjectCanvasEmptyState.Visibility = hasArtifact ? Visibility.Collapsed : Visibility.Visible;
            NormalProjectCanvasWebView.Visibility = hasArtifact && _normalProjectCanvasPreviewMode
                ? Visibility.Visible
                : Visibility.Collapsed;
            NormalProjectCanvasSourceView.Visibility = hasArtifact && !_normalProjectCanvasPreviewMode
                ? Visibility.Visible
                : Visibility.Collapsed;
            NormalProjectCanvasPreviewButton.Opacity = _normalProjectCanvasPreviewMode ? 1 : 0.62;
            NormalProjectCanvasSourceButton.Opacity = _normalProjectCanvasPreviewMode ? 0.62 : 1;
        }

        private double GetNormalProjectCanvasTargetWidth()
        {
            // The pane is docked beside the whole chat view, so size it from that view: the
            // workspace grid is what remains AFTER the pane and would shrink as it opens.
            double available = ChatView?.ActualWidth ?? ActualWidth;
            if (double.IsNaN(available) || available <= 0)
                available = 1100;

            if (_normalProjectCanvasWide)
                return GetNormalProjectCanvasExpandedWidth();

            // Owner, 2026-12-20: the side canvas was too wide (40% of the chat, up to 640 px). It is
            // a preview beside the chat; Expand gives it the room for real work.
            double proportional = Math.Clamp(available * 0.30, 300, NormalProjectCanvasSideMaxWidth);
            return Math.Max(280, Math.Min(proportional, Math.Max(280, available - 520)));
        }

        // Expanded: the canvas takes most of the chat view, leaving a narrow chat column.
        private bool _normalProjectCanvasWide;

        /// <summary>Widest the side canvas gets when not expanded.</summary>
        private const double NormalProjectCanvasSideMaxWidth = 460;

        private double GetNormalProjectCanvasExpandedWidth()
        {
            double available = ChatView?.ActualWidth ?? ActualWidth;
            if (double.IsNaN(available) || available <= 0)
                available = 1100;
            return Math.Max(320, available - 340);
        }

        private void NormalProjectCanvasExpand_Click(object sender, RoutedEventArgs e)
        {
            _normalProjectCanvasWide = !_normalProjectCanvasWide;
            NormalProjectCanvasPane.MaxWidth = _normalProjectCanvasWide ? double.PositiveInfinity : NormalProjectCanvasSideMaxWidth;
            RefreshNormalProjectCanvasExpandButton();
            SetNormalProjectCanvasExpanded(true, animated: true);
            if (_normalProjectCanvasArtifact.SupportsPreview)
                _ = RenderNormalProjectCanvasAsync();
        }

        private void RefreshNormalProjectCanvasExpandButton()
        {
            if (FindName("NormalProjectCanvasExpandButton") is not Button button)
                return;
            button.ToolTip = _normalProjectCanvasWide ? "Restore canvas size" : "Expand canvas";
            if (button.Content is System.Windows.Shapes.Path icon)
                icon.Data = System.Windows.Media.Geometry.Parse(_normalProjectCanvasWide
                    ? "M4,9 L9,9 L9,4 M15,4 L15,9 L20,9 M20,15 L15,15 L15,20 M9,20 L9,15 L4,15"
                    : "M4,9 L4,4 L9,4 M15,4 L20,4 L20,9 M20,15 L20,20 L15,20 M9,20 L4,20 L4,15");
        }

        private void SetNormalProjectCanvasExpanded(bool expanded, bool animated)
        {
            _normalProjectCanvasExpanded = expanded;
            if (_projectCanvasToggleTarget == ProjectCanvasToggleTarget.NormalChat)
                SyncProjectCanvasToggle();
            NormalProjectCanvasPane.BeginAnimation(WidthProperty, null);
            _normalProjectCanvasPaneAnimating = false;

            if (expanded)
            {
                NormalProjectCanvasPane.Visibility = Visibility.Visible;
                double targetWidth = GetNormalProjectCanvasTargetWidth();
                if (!animated)
                {
                    NormalProjectCanvasPane.Width = targetWidth;
                    return;
                }

                double from = NormalProjectCanvasPane.ActualWidth > 1 ? NormalProjectCanvasPane.ActualWidth : 0;
                var animation = new DoubleAnimation(from, targetWidth, TimeSpan.FromMilliseconds(240))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                _normalProjectCanvasPaneAnimating = true;
                animation.Completed += (_, _) =>
                {
                    _normalProjectCanvasPaneAnimating = false;
                    NormalProjectCanvasPane.BeginAnimation(WidthProperty, null);
                    NormalProjectCanvasPane.Width = GetNormalProjectCanvasTargetWidth();
                };
                NormalProjectCanvasPane.BeginAnimation(WidthProperty, animation);
                return;
            }

            if (!animated || NormalProjectCanvasPane.Visibility != Visibility.Visible)
            {
                NormalProjectCanvasPane.Width = 0;
                NormalProjectCanvasPane.Visibility = Visibility.Collapsed;
                return;
            }

            var closeAnimation = new DoubleAnimation(
                Math.Max(0, NormalProjectCanvasPane.ActualWidth),
                0,
                TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            };
            _normalProjectCanvasPaneAnimating = true;
            closeAnimation.Completed += (_, _) =>
            {
                _normalProjectCanvasPaneAnimating = false;
                NormalProjectCanvasPane.BeginAnimation(WidthProperty, null);
                NormalProjectCanvasPane.Width = 0;
                NormalProjectCanvasPane.Visibility = Visibility.Collapsed;
            };
            NormalProjectCanvasPane.BeginAnimation(WidthProperty, closeAnimation);
        }

        private void NormalChatWorkspaceGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!_normalProjectCanvasExpanded
                || _normalProjectCanvasPaneAnimating
                || NormalProjectCanvasPane.Visibility != Visibility.Visible)
                return;

            double targetWidth = GetNormalProjectCanvasTargetWidth();
            if (Math.Abs(NormalProjectCanvasPane.Width - targetWidth) > 1)
                NormalProjectCanvasPane.Width = targetWidth;
        }

        private void ResetNormalProjectCanvas()
        {
            _normalProjectCanvasArtifact = ArtifactRenderInfo.None(string.Empty);
            _normalProjectCanvasPreviewMode = true;
            _normalProjectCanvasNavigationSource = string.Empty;
            NormalProjectCanvasSourceView.Text = string.Empty;
            NormalProjectCanvasStatusText.Text = "Use @ProjectCanvas to render an artifact.";
            NormalProjectCanvasPreviewButton.IsEnabled = false;
            NormalProjectCanvasSourceButton.IsEnabled = false;
            NormalProjectCanvasCopyButton.IsEnabled = false;
            NormalProjectCanvasSaveButton.IsEnabled = false;
            RefreshNormalProjectCanvasMode();
            SetNormalProjectCanvasExpanded(false, animated: false);
        }

        private async Task EnsureNormalProjectCanvasWebViewInitializedAsync()
        {
            if (_normalProjectCanvasWebViewReady || _normalProjectCanvasWebViewInitializing)
                return;

            _normalProjectCanvasWebViewInitializing = true;
            try
            {
                var environment = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: AppDataPaths.WebView2UserData,
                    options: WebView2GpuPolicy.CreateEnvironmentOptions());
                await NormalProjectCanvasWebView.EnsureCoreWebView2Async(environment);
                Directory.CreateDirectory(NormalProjectCanvasVirtualRoot);
                NormalProjectCanvasWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    NormalProjectCanvasVirtualHostName,
                    NormalProjectCanvasVirtualRoot,
                    CoreWebView2HostResourceAccessKind.Allow);
                await WebView2OfflinePolicy.ConfigureAsync(
                    NormalProjectCanvasWebView.CoreWebView2,
                    NormalProjectCanvasVirtualHostName);
                _normalProjectCanvasWebViewReady = true;
            }
            catch (Exception ex)
            {
                NormalProjectCanvasStatusText.Text = "Preview unavailable \u00B7 " + ex.Message;
                _normalProjectCanvasPreviewMode = false;
                RefreshNormalProjectCanvasMode();
                await BackendLogService.LogErrorAsync("NormalProjectCanvas.Initialize", ex);
            }
            finally
            {
                _normalProjectCanvasWebViewInitializing = false;
            }
        }

        /// <summary>
        /// The cloud canvas turn whose artifact may still be repaired once if it breaks when it
        /// runs (script errors, sideways scrolling, nothing visible).
        /// </summary>
        private sealed class CanvasRepairContext
        {
            public required string UserRequest { get; init; }
            public required string RawSource { get; set; }
            public ChatMessage? Message { get; init; }
            public bool Attempted { get; set; }
        }

        private CanvasRepairContext? _canvasRepairContext;

        private static bool IsCheckableArtifact(ArtifactRenderInfo artifact) =>
            artifact.Kind is ArtifactKind.Html or ArtifactKind.Svg or ArtifactKind.InteractiveJavaScript;

        /// <summary>
        /// Checks a cloud canvas reply's page or SVG before it is shown, and asks the same model
        /// once to fix what the check found. Returns the reply to show: the original when it was
        /// fine, or when the fix was not better (a failed fix never replaces a working page).
        /// </summary>
        private async Task<string> PreflightCloudCanvasResponseAsync(string userMsg, string responseText, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(responseText))
                return responseText;
            bool canvasTurn = await Dispatcher.InvokeAsync(() => ShouldRouteNormalChatToCanvas(userMsg));
            if (!canvasTurn)
                return responseText;

            ArtifactRenderInfo artifact = ArtifactRenderService.DetectForNormalChat(responseText);
            if (!IsCheckableArtifact(artifact))
                return responseText;

            bool isSvg = artifact.Kind == ArtifactKind.Svg;
            List<string> problems = ArtifactPreflight.Check(artifact.RawSource, isSvg);
            if (problems.Count == 0)
                return responseText;

            await BackendLogService.LogEventAsync("CanvasPreflight.Problems", string.Join("\n", problems));
            await Dispatcher.InvokeAsync(() => ShowTransientStatus(
                problems.Count == 1 ? "Checking the result: fixing one problem before showing it" : $"Checking the result: fixing {problems.Count} problems before showing it"));

            string? repaired = await RequestCanvasRepairAsync(userMsg, artifact.RawSource, problems, isSvg, token);
            if (!ArtifactPreflight.IsImprovement(problems, artifact.RawSource, repaired, isSvg, out List<string> remaining))
            {
                await BackendLogService.LogEventAsync("CanvasPreflight.RepairRejected", $"Before:{problems.Count}\nAfter:{remaining.Count}\nReturned:{repaired?.Length ?? 0} chars");
                return responseText;
            }

            await BackendLogService.LogEventAsync("CanvasPreflight.Repaired", $"Before:{problems.Count}\nAfter:{remaining.Count}");
            return ReplaceArtifactSource(responseText, artifact, repaired!);
        }

        private async Task<string?> RequestCanvasRepairAsync(string userRequest, string source, IReadOnlyList<string> problems, bool isSvg, CancellationToken token)
        {
            try
            {
                string reply = await GenerateSingleTurnCloudResponseAsync(
                    ArtifactPreflight.RepairSystemPrompt,
                    ArtifactPreflight.BuildRepairPrompt(userRequest, source, problems, isSvg),
                    token);
                ArtifactRenderInfo fixedArtifact = ArtifactRenderService.DetectForNormalChat(reply ?? string.Empty);
                bool sameKind = isSvg
                    ? fixedArtifact.Kind == ArtifactKind.Svg
                    : fixedArtifact.Kind is ArtifactKind.Html or ArtifactKind.InteractiveJavaScript;
                return sameKind ? fixedArtifact.RawSource : null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                await BackendLogService.LogErrorAsync("CanvasPreflight.Repair", ex);
                return null;
            }
        }

        /// <summary>The reply with its artifact swapped for the repaired one, lead-in kept.</summary>
        private static string ReplaceArtifactSource(string responseText, ArtifactRenderInfo original, string repairedSource)
        {
            if (!string.IsNullOrEmpty(original.RawSource) && responseText.Contains(original.RawSource, StringComparison.Ordinal))
                return responseText.Replace(original.RawSource, repairedSource, StringComparison.Ordinal);

            string lead = ArtifactRenderService.ExtractCanvasConversationalText(responseText, original.Kind).Trim();
            string fence = original.Kind == ArtifactKind.Svg ? "svg" : "html";
            return (lead.Length > 0 ? lead + "\n\n" : string.Empty) + "```" + fence + "\n" + repairedSource + "\n```";
        }

        /// <summary>Lets a page rendered from this cloud turn be repaired once if it fails when it runs.</summary>
        private void ArmCanvasRuntimeRepair(string userMsg, ChatMessage? message, string responseText)
        {
            ArtifactRenderInfo artifact = ArtifactRenderService.DetectForNormalChat(responseText);
            _canvasRepairContext = IsCheckableArtifact(artifact) && ShouldRouteNormalChatToCanvas(userMsg)
                ? new CanvasRepairContext { UserRequest = userMsg, RawSource = artifact.RawSource, Message = message }
                : null;
        }

        /// <summary>
        /// After a page loads, asks it what went wrong (the probe script recorded errors from the
        /// start). Problems show in the canvas status; a cloud canvas page gets one repair.
        /// </summary>
        private async Task ProbeRenderedCanvasAsync(ArtifactRenderInfo artifact, string navigatedHtml, Task<bool> navigationDone)
        {
            try
            {
                if (await Task.WhenAny(navigationDone, Task.Delay(10_000)) != navigationDone || !navigationDone.Result)
                    return;
                await Task.Delay(1200);
                if (!string.Equals(_normalProjectCanvasNavigationSource, navigatedHtml, StringComparison.Ordinal)
                    || NormalProjectCanvasWebView.CoreWebView2 == null)
                    return;

                string json = await NormalProjectCanvasWebView.CoreWebView2.ExecuteScriptAsync(ArtifactPreflight.ProbeReadScript);
                List<string> problems = ArtifactPreflight.ParseProbe(json);
                if (problems.Count == 0)
                    return;

                await BackendLogService.LogEventAsync("CanvasProbe.Problems", string.Join("\n", problems));
                string title = ArtifactRenderService.ExtractArtifactTitle(artifact);
                CanvasRepairContext? context = _canvasRepairContext;
                bool canRepair = context != null && !context.Attempted && _cloudModeActive
                    && string.Equals(context.RawSource, artifact.RawSource, StringComparison.Ordinal);
                if (!canRepair)
                {
                    NormalProjectCanvasStatusText.Text = $"{title} \u00B7 {problems[0]}";
                    return;
                }

                context!.Attempted = true;
                NormalProjectCanvasStatusText.Text = "Fixing a problem found when the page ran\u2026";
                bool isSvg = artifact.Kind == ArtifactKind.Svg;
                List<string> sourceProblems = ArtifactPreflight.Check(artifact.RawSource, isSvg);
                string? repaired = await RequestCanvasRepairAsync(context.UserRequest, artifact.RawSource, problems, isSvg, CancellationToken.None);
                if (string.IsNullOrWhiteSpace(repaired)
                    || repaired.Length < artifact.RawSource.Length * 0.5
                    || ArtifactPreflight.Check(repaired, isSvg).Count > sourceProblems.Count)
                {
                    await BackendLogService.LogEventAsync("CanvasProbe.RepairRejected", $"Returned:{repaired?.Length ?? 0} chars");
                    NormalProjectCanvasStatusText.Text = $"{title} \u00B7 {problems[0]}";
                    return;
                }

                if (context.Message != null && context.Message.Content.Contains(artifact.RawSource, StringComparison.Ordinal))
                {
                    string updated = context.Message.Content.Replace(artifact.RawSource, repaired, StringComparison.Ordinal);
                    context.Message.Content = updated;
                    foreach (var branch in _branches)
                    {
                        ChatMessageState? state = branch.Messages.FirstOrDefault(m => m.Id == context.Message.Id);
                        if (state != null)
                            state.Content = updated;
                    }
                }

                context.RawSource = repaired;
                ArtifactRenderInfo fixedArtifact = ArtifactRenderService.DetectForNormalChat(
                    "```" + (isSvg ? "svg" : "html") + "\n" + repaired + "\n```");
                await BackendLogService.LogEventAsync("CanvasProbe.Repaired", $"Problems:{problems.Count}");
                if (fixedArtifact.SupportsPreview)
                    ShowNormalProjectCanvasArtifact(fixedArtifact);
            }
            catch (Exception ex)
            {
                await BackendLogService.LogErrorAsync("CanvasProbe", ex);
            }
        }

        private async Task RenderNormalProjectCanvasAsync()
        {
            if (!_normalProjectCanvasArtifact.SupportsPreview || !_normalProjectCanvasPreviewMode)
                return;

            await EnsureNormalProjectCanvasWebViewInitializedAsync();
            if (!_normalProjectCanvasWebViewReady || NormalProjectCanvasWebView.CoreWebView2 == null)
                return;

            string html = _normalProjectCanvasArtifact.RenderSource ?? string.Empty;
            if (string.Equals(_normalProjectCanvasNavigationSource, html, StringComparison.Ordinal))
                return;

            ArtifactRenderInfo rendered = _normalProjectCanvasArtifact;
            // three.js pages get an import map when they need one; the files come from Axiom's bundled copy.
            html = ArtifactLibraries.PrepareHtml(html);
            bool probe = IsCheckableArtifact(rendered);
            if (probe)
                html = ArtifactPreflight.InjectProbe(html);
            _normalProjectCanvasNavigationSource = _normalProjectCanvasArtifact.RenderSource ?? string.Empty;
            string navigatedSource = _normalProjectCanvasNavigationSource;
            var navigationDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
            {
                NormalProjectCanvasWebView.CoreWebView2.NavigationCompleted -= OnNavigationCompleted;
                navigationDone.TrySetResult(e.IsSuccess);
            }
            if (probe)
            {
                NormalProjectCanvasWebView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
                _ = ProbeRenderedCanvasAsync(rendered, navigatedSource, navigationDone.Task);
            }
            try
            {
                if (System.Text.Encoding.UTF8.GetByteCount(html) > 1_400_000)
                {
                    string path = Path.Combine(NormalProjectCanvasVirtualRoot, "artifact.html");
                    await File.WriteAllTextAsync(path, html);
                    NormalProjectCanvasWebView.CoreWebView2.Navigate(
                        $"https://{NormalProjectCanvasVirtualHostName}/artifact.html");
                }
                else
                {
                    NormalProjectCanvasWebView.NavigateToString(html);
                }
            }
            catch (Exception ex)
            {
                _normalProjectCanvasNavigationSource = string.Empty;
                NormalProjectCanvasStatusText.Text = "Could not render artifact \u00B7 " + ex.Message;
                await BackendLogService.LogErrorAsync("NormalProjectCanvas.Render", ex);
            }
        }

        /// <summary>
        /// Prints the rendered artifact to a real PDF file through WebView2, so "make me a PDF"
        /// ends in an actual .pdf rather than an HTML page.
        /// </summary>
        private async Task ExportNormalProjectCanvasPdfAsync(string path)
        {
            try
            {
                _normalProjectCanvasPreviewMode = true;
                RefreshNormalProjectCanvasMode();
                await RenderNormalProjectCanvasAsync();
                if (NormalProjectCanvasWebView.CoreWebView2 is not { } core)
                {
                    ShowTransientStatus("Open the preview before exporting a PDF");
                    return;
                }

                CoreWebView2PrintSettings settings = core.Environment.CreatePrintSettings();
                settings.ShouldPrintBackgrounds = true;
                settings.ShouldPrintHeaderAndFooter = false;
                bool ok = await core.PrintToPdfAsync(path, settings);
                ShowTransientStatus(ok ? "PDF saved" : "Could not save the PDF");
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogErrorAsync("NormalProjectCanvas.ExportPdf", ex);
                ShowTransientStatus("Could not save the PDF");
            }
        }

        private void NormalProjectCanvasCopy_Click(object sender, RoutedEventArgs e)
        {
            if (!_normalProjectCanvasArtifact.SupportsPreview)
                return;

            try
            {
                Clipboard.SetText(_normalProjectCanvasArtifact.RawSource ?? string.Empty);
                ShowTransientStatus("Project Canvas source copied");
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogErrorAsync("NormalProjectCanvas.Copy", ex);
            }
        }

        private async void NormalProjectCanvasSave_Click(object sender, RoutedEventArgs e)
        {
            if (!_normalProjectCanvasArtifact.SupportsPreview)
                return;

            var dialog = new SaveFileDialog
            {
                FileName = "axiom-project-canvas" + _normalProjectCanvasArtifact.SuggestedFileExtension,
                DefaultExt = _normalProjectCanvasArtifact.SuggestedFileExtension,
                Filter = _normalProjectCanvasArtifact.Kind switch
                {
                    ArtifactKind.Html => "HTML files (*.html)|*.html|PDF document (*.pdf)|*.pdf|All files (*.*)|*.*",
                    ArtifactKind.Svg => "SVG files (*.svg)|*.svg|PDF document (*.pdf)|*.pdf|All files (*.*)|*.*",
                    ArtifactKind.Chart => "PNG files (*.png)|*.png|All files (*.*)|*.*",
                    ArtifactKind.Document => "Markdown files (*.md)|*.md|PDF document (*.pdf)|*.pdf|All files (*.*)|*.*",
                    ArtifactKind.InteractiveJavaScript => "JavaScript files (*.js)|*.js|All files (*.*)|*.*",
                    _ => "All files (*.*)|*.*"
                }
            };

            if (dialog.ShowDialog() != true)
                return;

            if (string.Equals(Path.GetExtension(dialog.FileName), ".pdf", StringComparison.OrdinalIgnoreCase))
            {
                await ExportNormalProjectCanvasPdfAsync(dialog.FileName);
                return;
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(_normalProjectCanvasArtifact.BinaryBase64))
                    File.WriteAllBytes(dialog.FileName, Convert.FromBase64String(_normalProjectCanvasArtifact.BinaryBase64));
                else
                    File.WriteAllText(dialog.FileName, _normalProjectCanvasArtifact.SaveContent);
                ShowTransientStatus("Project Canvas artifact saved");
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogErrorAsync("NormalProjectCanvas.Save", ex);
                ShowTransientStatus("Could not save Project Canvas artifact");
            }
        }
    }
}
