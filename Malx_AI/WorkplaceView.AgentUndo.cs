using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Malx_AI.Agent;

namespace Malx_AI
{
    /// <summary>
    /// "Undo these changes" for Agent Access runs: an action on each completed response that puts
    /// every file that run wrote back the way it was.
    /// </summary>
    /// <remarks>
    /// Any run can be undone, not only the latest, as long as no later run wrote the same files:
    /// putting those back would also throw away the later run's work, so a run loses its Undo as
    /// soon as a later one touches one of its files. Files changed after a run by anything else are
    /// left as they are (the journal checks each file before restoring it).
    /// </remarks>
    public partial class WorkplaceView
    {
        private readonly List<(AgentRunJournal Journal, WorkplaceChatMessage Message)> _undoableRuns = new();

        // Runs set aside because a later run wrote the same files, with the run that did. Undoing
        // that later run puts their files back to how this run left them, so its Undo returns.
        private readonly List<(AgentRunJournal Journal, WorkplaceChatMessage Message, AgentRunJournal Blocker)> _supersededRuns = new();

        /// <summary>The latest run that can still be undone (the bar's Undo button).</summary>
        private AgentRunJournal? _agentUndoJournal => _undoableRuns.Count == 0 ? null : _undoableRuns[^1].Journal;
        private WorkplaceChatMessage? _agentUndoMessage => _undoableRuns.Count == 0 ? null : _undoableRuns[^1].Message;

        /// <summary>A new undo record for the run about to start, attached to the task's backup.</summary>
        private AgentRunJournal BeginAgentRunJournal(AgentFileBackup fileBackup)
        {
            HideAgentUndoBar();
            var journal = new AgentRunJournal(Path.Combine(fileBackup.Root, "runs", DateTime.Now.ToString("HHmmss_fff")));
            fileBackup.Journal = journal;
            // The message that started this run becomes its checkpoint: rewinding to it undoes the run.
            Dispatcher.Invoke(() =>
            {
                WorkplaceChatMessage? starter = _chatCards.LastOrDefault(c => string.Equals(c.Role, "user", StringComparison.Ordinal));
                if (starter != null && starter.CheckpointRoot == null)
                    starter.CheckpointRoot = journal.Root;
                _journalsByRoot[journal.Root] = journal;
            });
            return journal;
        }

        private static void EndAgentRunJournal(AgentFileBackup fileBackup, AgentRunJournal journal)
        {
            if (ReferenceEquals(fileBackup.Journal, journal))
                fileBackup.Journal = null;
            journal.Seal();
        }

        /// <summary>Attaches the captured summary and latest-run Undo to the completed response.</summary>
        private async Task OfferAgentUndoAsync(AgentRunJournal journal, WorkplaceChatMessage message)
        {
            string? root = _agentScopeEntireComputer ? null : UsingDefaultAgentDrive ? DefaultAgentDrive : _agentScopeFolder;
            IReadOnlyList<WorkplaceFileChange> changes = await Task.Run(() => journal.CaptureFileChanges(root));
            message.FileChanges = WorkplaceFileChange.Merge(message.FileChanges.Concat(changes));
            IReadOnlyList<string> files = journal.ChangedFiles;
            if (changes.Count == 0)
                return;

            int created = journal.CreatedCount;
            int changed = files.Count - created;
            var parts = new List<string>();
            if (changed > 0)
                parts.Add($"changed {changed} file{(changed == 1 ? string.Empty : "s")}");
            if (created > 0)
                parts.Add($"created {created} file{(created == 1 ? string.Empty : "s")}");

            var tip = new StringBuilder();
            tip.AppendLine("Puts these back the way they were before this run:");
            foreach (string file in files.Take(12))
                tip.AppendLine("• " + file);
            if (files.Count > 12)
                tip.AppendLine($"• and {files.Count - 12} more");
            tip.AppendLine();
            tip.Append("Files the run created are moved aside, not deleted. Changes made by commands it ran (installs, files a command deleted) can't be undone here.");

            Dispatcher.Invoke(() =>
            {
                // Earlier runs whose files this one also wrote can no longer be undone on their own.
                for (int i = _undoableRuns.Count - 1; i >= 0; i--)
                {
                    (AgentRunJournal earlier, WorkplaceChatMessage earlierMessage) = _undoableRuns[i];
                    if (earlier.IsUndone || AgentRunJournal.TouchedSameFiles(earlier, journal))
                    {
                        earlierMessage.CanUndoFileChanges = false;
                        _undoableRuns.RemoveAt(i);
                        if (!earlier.IsUndone)
                            _supersededRuns.Add((earlier, earlierMessage, journal));
                    }
                }
                _undoableRuns.Add((journal, message));
                message.CanUndoFileChanges = true;
                AgentUndoText.Text = "The agent " + string.Join(" and ", parts) + ".";
                AgentUndoText.ToolTip = tip.ToString();
                AgentUndoButton.ToolTip = tip.ToString();
                AgentUndoButton.IsEnabled = true;
                // The action now lives with its completed response instead of above the composer.
                AgentUndoBar.Visibility = Visibility.Collapsed;
            });
            RequestWorkspaceStateSave();
        }

        private void ClearAgentUndo()
        {
            foreach ((_, WorkplaceChatMessage message) in _undoableRuns)
                message.CanUndoFileChanges = false;
            _undoableRuns.Clear();
            _supersededRuns.Clear();
            if (Dispatcher.CheckAccess())
                HideAgentUndoBar();
            else
                Dispatcher.Invoke(HideAgentUndoBar);
        }

        private void HideAgentUndoBar()
        {
            if (AgentUndoBar != null)
                AgentUndoBar.Visibility = Visibility.Collapsed;
        }

        private void AgentUndoDismiss_Click(object sender, RoutedEventArgs e) => ClearAgentUndo();

        private void AgentUndo_Click(object sender, RoutedEventArgs e)
        {
            if (_agentUndoMessage is { } latest)
                _ = UndoAgentRunAsync(latest);
        }

        /// <summary>Undoes the run that produced this response, if it can still be undone.</summary>
        private async Task UndoAgentRunAsync(WorkplaceChatMessage runMessage)
        {
            int index = _undoableRuns.FindIndex(run => ReferenceEquals(run.Message, runMessage));
            if (index < 0)
                return;
            AgentRunJournal journal = _undoableRuns[index].Journal;

            if (_isProcessing)
            {
                AppendVisibleNotice("Wait for the current run to finish, then undo.");
                return;
            }

            bool latest = index == _undoableRuns.Count - 1;
            AgentUndoButton.IsEnabled = false;
            runMessage.CanUndoFileChanges = false;
            _undoableRuns.RemoveAt(index);
            AgentUndoResult result = await Task.Run(journal.Undo);
            HideAgentUndoBar();

            ReviveRunsSupersededBy(journal, result);

            string message = DescribeAgentUndo(result, latest);
            AppendVisibleNotice(message);
            LogActivity($"Agent Access: undo restored {result.Restored.Count}, removed {result.Removed.Count}, skipped {result.Skipped.Count}.");

            // The conversation and a follow-up run must know the files went back, or the agent
            // would carry on as if its work were still there.
            _chatHistory.Add(("assistant", message));
            if (_activeAgentTaskState != null)
            {
                _activeAgentTaskState.LastStatusMessage +=
                    "\n\n(The user then undid this run: its file changes were reverted, so files it wrote are back to their earlier state or gone.)";
                foreach (string removed in result.Removed)
                    _activeAgentTaskState.TouchedFiles.Remove(removed);
            }

            RequestWorkspaceStateSave();
        }

        /// <summary>
        /// After a run is undone cleanly, the runs it had set aside (it wrote their files) can be
        /// undone again: their files are back to how they left them. Found testing cloud mode,
        /// 2026-12-20: undoing the second of two runs left the first with no Undo.
        /// </summary>
        private void ReviveRunsSupersededBy(AgentRunJournal undone, AgentUndoResult result)
        {
            List<(AgentRunJournal Journal, WorkplaceChatMessage Message, AgentRunJournal Blocker)> blocked =
                _supersededRuns.Where(run => ReferenceEquals(run.Blocker, undone)).ToList();
            foreach (var run in blocked)
                _supersededRuns.Remove(run);
            // Files the undo had to leave alone were changed since; undoing an earlier run over them
            // could overwrite someone's work, so those runs stay set aside.
            if (result.Skipped.Count > 0)
                return;
            foreach (var run in blocked.OrderBy(run => _chatCards.IndexOf(run.Message)))
            {
                if (run.Journal.IsUndone || _undoableRuns.Any(other => AgentRunJournal.TouchedSameFiles(other.Journal, run.Journal)))
                    continue;
                _undoableRuns.Add((run.Journal, run.Message));
                run.Message.CanUndoFileChanges = true;
            }
        }

        private static string DescribeAgentUndo(AgentUndoResult result, bool latestRun = true)
        {
            var done = new List<string>();
            if (result.Restored.Count > 0)
                done.Add($"put back {result.Restored.Count} file{(result.Restored.Count == 1 ? string.Empty : "s")}");
            if (result.Removed.Count > 0)
                done.Add($"removed {result.Removed.Count} file{(result.Removed.Count == 1 ? string.Empty : "s")} it created");

            var text = new StringBuilder();
            text.Append(done.Count == 0
                ? "Nothing was undone."
                : (latestRun ? "Undid the agent's last run: " : "Undid that earlier run: ") + string.Join(" and ", done) + ".");

            if (result.Skipped.Count > 0)
            {
                text.Append("\n\nLeft as they are:");
                foreach (string skipped in result.Skipped.Take(8))
                    text.Append("\n- ").Append(skipped);
                if (result.Skipped.Count > 8)
                    text.Append($"\n- and {result.Skipped.Count - 8} more");
            }

            if (result.Restored.Count + result.Removed.Count > 0)
                text.Append($"\n\nThe versions the run wrote are kept in `{result.UndoneFolder}` if you want them back.");
            return text.ToString();
        }
    }
}
