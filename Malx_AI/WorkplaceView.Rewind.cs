using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Malx_AI.Agent;

namespace Malx_AI
{
    /// <summary>
    /// "Rewind" on a Workplace message: go back to before it, restoring the agent's file changes,
    /// the conversation, or both (rules in <see cref="WorkplaceRewind"/>). Files are restored first
    /// and the conversation is cut only after that, so a failed restore never loses the chat.
    /// </summary>
    public partial class WorkplaceView
    {
        private readonly Dictionary<string, AgentRunJournal> _journalsByRoot = new(StringComparer.OrdinalIgnoreCase);

        private AgentRunJournal? LoadJournal(string root) =>
            _journalsByRoot.TryGetValue(root, out AgentRunJournal? live) ? live : AgentRunJournal.Load(root);

        private void RewindMessage_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: WorkplaceChatMessage message } button)
                return;

            var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
            menu.SetResourceReference(BackgroundProperty, "NotebookSurfaceBrush");
            menu.SetResourceReference(ForegroundProperty, "NotebookTextBrush");
            menu.SetResourceReference(BorderBrushProperty, "BorderStrongBrush");
            void Add(string header, string hint, RewindScope scope)
            {
                var item = new MenuItem { Header = header, ToolTip = hint };
                item.Click += async (_, _) => await RewindToMessageAsync(message, scope);
                menu.Items.Add(item);
            }
            Add("Restore files and conversation", "Undo the agent's file changes from this message on, and remove this message and everything after it.", RewindScope.FilesAndConversation);
            Add("Restore conversation only", "Remove this message and everything after it. Files stay as they are.", RewindScope.ConversationOnly);
            Add("Restore files only", "Undo the agent's file changes from this message on. The conversation stays.", RewindScope.FilesOnly);
            menu.IsOpen = true;
        }

        private async Task RewindToMessageAsync(WorkplaceChatMessage message, RewindScope scope)
        {
            if (_isProcessing)
            {
                AppendVisibleNotice("Stop the running task before rewinding.");
                return;
            }

            int index = _chatCards.IndexOf(message);
            if (index < 0)
                return;

            IReadOnlyList<string> roots = scope == RewindScope.ConversationOnly
                ? Array.Empty<string>()
                : WorkplaceRewind.JournalsToUndo(_chatCards.Select(c => c.CheckpointRoot).ToList(), index);
            List<AgentRunJournal> journals = roots.Select(LoadJournal).OfType<AgentRunJournal>()
                .Where(j => j.IsSealed && !j.IsUndone).ToList();
            List<string> files = journals.SelectMany(j => j.ChangedFiles).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            int laterMessages = _chatCards.Count - index;

            if (scope == RewindScope.FilesOnly && journals.Count == 0)
            {
                AppendVisibleNotice("No agent file changes after that message to put back.");
                return;
            }

            // What will happen, before anything does.
            var body = new List<string>();
            if (scope != RewindScope.ConversationOnly)
            {
                body.Add(journals.Count == 0
                    ? "No agent file changes after this message."
                    : $"Undo {journals.Count} agent run{(journals.Count == 1 ? "" : "s")}: {files.Count} file{(files.Count == 1 ? "" : "s")} go back to how they were. Files you edited since are left alone.");
            }
            if (scope != RewindScope.FilesOnly)
                body.Add($"Remove this message and the {laterMessages - 1} after it. Your message goes back in the box so you can edit and resend it.");
            if (scope == RewindScope.ConversationOnly)
                body.Add("Files stay as they are.");
            string confirmLabel = scope switch
            {
                RewindScope.FilesOnly => "Restore files",
                RewindScope.ConversationOnly => "Rewind conversation",
                _ => "Rewind"
            };
            if (!ShowThemedConfirm("Rewind to before this message?", string.Join("\n\n", body), files, confirmLabel))
                return;

            RewindFileResult? result = null;
            if (scope != RewindScope.ConversationOnly)
            {
                RelayStatusBlock.Text = "Restoring files…";
                try
                {
                    result = await Task.Run(() => WorkplaceRewind.UndoNewestFirst(roots, LoadJournal));
                }
                catch (Exception ex)
                {
                    // Files first: on failure the conversation is left whole.
                    AppendVisibleNotice("Could not restore the files: " + ex.Message + " The conversation was not changed.");
                    RelayStatusBlock.Text = "Ready";
                    _ = BackendLogService.LogErrorAsync("Workplace.Rewind", ex);
                    return;
                }
                finally
                {
                    RelayStatusBlock.Text = "Ready";
                }
                // Runs the rewind put back can no longer be undone.
                foreach (var run in _undoableRuns.Where(r => r.Journal.IsUndone).ToList())
                {
                    run.Message.CanUndoFileChanges = false;
                    _undoableRuns.Remove(run);
                }
                _supersededRuns.RemoveAll(r => r.Journal.IsUndone || r.Blocker.IsUndone);
            }

            string prompt = message.Content ?? string.Empty;
            string note = WorkplaceRewind.Describe(scope, result, prompt);
            if (scope != RewindScope.FilesOnly)
            {
                while (_chatCards.Count > index)
                    _chatCards.RemoveAt(_chatCards.Count - 1);
                _chatHistory.Clear();
                _chatHistory.AddRange(WorkplaceHistoryRestore.FromCards(_chatCards.Select(c => (c.Role, c.Content ?? string.Empty))));
                // The follow-up state belongs to the conversation that was cut.
                _activeAgentTaskState = null;
                if (string.IsNullOrWhiteSpace(QueryInput.Text))
                {
                    QueryInput.Text = prompt;
                    QueryInput.CaretOffset = QueryInput.Text.Length;
                }
                QueryInput.Focus();
            }
            else if (_activeAgentTaskState != null && result != null)
            {
                _activeAgentTaskState.LastStatusMessage += "\n\n(The user then restored the files to before a later message: the agent's changes since then were reverted.)";
                foreach (string removedFile in result.Removed)
                    _activeAgentTaskState.TouchedFiles.Remove(removedFile);
            }

            AppendChat("notice", note);
            if (scope != RewindScope.ConversationOnly)
                _chatHistory.Add(("assistant", note));
            LogActivity($"Workplace rewind ({scope}): {result?.RunsUndone ?? 0} runs undone, {result?.Restored.Count ?? 0} restored, {result?.Removed.Count ?? 0} removed, {result?.Skipped.Count ?? 0} skipped.");
            RequestWorkspaceStateSave();
        }

        /// <summary>A confirmation in the app's theme (MessageBox ignores it). True when confirmed.</summary>
        private bool ShowThemedConfirm(string title, string body, IReadOnlyList<string> files, string confirmLabel)
        {
            var window = new Window
            {
                Title = title,
                Width = 480,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                WindowStyle = WindowStyle.ToolWindow,
                ShowInTaskbar = false,
                Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                FontFamily = AppFonts.Ui
            };
            window.SetResourceReference(BackgroundProperty, "NotebookBackgroundBrush");
            window.SetResourceReference(ForegroundProperty, "NotebookTextBrush");

            var root = new StackPanel { Margin = new Thickness(20, 18, 20, 16) };
            var heading = new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
            heading.SetResourceReference(TextBlock.ForegroundProperty, "NotebookTextBrush");
            root.Children.Add(heading);
            var text = new TextBlock { Text = body, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, LineHeight = 18 };
            text.SetResourceReference(TextBlock.ForegroundProperty, "DarkSecondaryBrush");
            root.Children.Add(text);

            if (files.Count > 0)
            {
                var list = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 12, 0, 0) };
                list.SetResourceReference(Border.BackgroundProperty, "NotebookSurfaceBrush");
                list.SetResourceReference(Border.BorderBrushProperty, "NotebookBorderBrush");
                var names = new StackPanel();
                foreach (string file in files.Take(8))
                {
                    var line = new TextBlock { Text = Path.GetFileName(file), ToolTip = file, FontSize = 12, FontFamily = new FontFamily("Cascadia Mono, Consolas"), TextTrimming = TextTrimming.CharacterEllipsis };
                    line.SetResourceReference(TextBlock.ForegroundProperty, "NotebookTextBrush");
                    names.Children.Add(line);
                }
                if (files.Count > 8)
                {
                    var more = new TextBlock { Text = $"and {files.Count - 8} more", FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0) };
                    more.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
                    names.Children.Add(more);
                }
                list.Child = names;
                root.Children.Add(list);
            }

            bool confirmed = false;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var cancel = new Button { Content = "Cancel", Height = 30, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
            cancel.SetResourceReference(StyleProperty, "SubtleButtonStyle");
            var ok = new Button { Content = confirmLabel, Height = 30, Padding = new Thickness(14, 0, 14, 0), IsDefault = true };
            ok.SetResourceReference(StyleProperty, "PremiumButtonStyle");
            ok.Click += (_, _) => { confirmed = true; window.Close(); };
            AutomationProperties.SetName(ok, confirmLabel);
            AutomationProperties.SetName(cancel, "Cancel");
            buttons.Children.Add(cancel);
            buttons.Children.Add(ok);
            root.Children.Add(buttons);
            window.Content = root;
            window.Loaded += (_, _) => cancel.Focus();
            window.ShowDialog();
            return confirmed;
        }
    }
}
