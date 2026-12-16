using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Malx_AI;

public partial class WorkplaceView
{
    private int _changeSummaryStartIndex;
    private string _changeSummaryCanvasBefore = "";
    private readonly List<WorkplaceFileChange> _runRecordedChanges = new();

    private void BeginRunChangeSummary()
    {
        _changeSummaryStartIndex = _chatCards.Count;
        _changeSummaryCanvasBefore = ProjectCanvasEditor?.Text ?? "";
        _runRecordedChanges.Clear();
    }

    private async void CompleteRunChangeSummary()
    {
        WorkplaceChatMessage? message = _chatCards.Skip(_changeSummaryStartIndex)
            .LastOrDefault(c => c.Role is "agent" or "builder" or "critic" or "critic-final");
        if (message == null) return;
        // Capture this run before yielding; a follow-up can start while diff work is in flight.
        var recorded = message.FileChanges.Concat(_runRecordedChanges).ToArray();
        string before = _changeSummaryCanvasBefore;
        string after = ProjectCanvasEditor?.Text ?? "";
        try
        {
            var changes = await Task.Run(() =>
            {
                var canvas = WorkplaceFileChange.FromText("axiom:canvas", before, after, canvas: true, displayPath: "Project Canvas");
                return WorkplaceFileChange.Merge(canvas == null ? recorded : recorded.Append(canvas));
            });
            message.FileChanges = changes;
            var fileLinks = new List<WorkplaceCanvasFileLink>();
            foreach (WorkplaceFileChange change in changes)
            {
                if (string.Equals(change.Kind, "Deleted", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(change.Kind, "Canvas", StringComparison.OrdinalIgnoreCase)
                    || CanvasFileArtifact.IsBinaryFormat(change.DisplayPath))
                {
                    continue;
                }

                WorkplaceCanvasFileLink link = BuildCanvasFileLink(change.DisplayPath, change.Path, change.AfterText);
                RegisterCanvasFile(link);
                fileLinks.Add(link);
            }

            if (fileLinks.Count > 0)
            {
                MergeCanvasFilesOntoMessage(message, fileLinks);
                WorkplaceCanvasFileLink latest = fileLinks[^1];
                OpenFileInProjectCanvas(latest.FilePath, latest.InlineContent, showSidebar: false);
            }
            RequestWorkspaceStateSave();
            ChatScrollViewer?.ScrollToEnd();
        }
        catch (Exception ex) { await BackendLogService.LogErrorAsync("Workplace.ChangeSummary", ex); }
    }

    private void RecordAppliedPatchChanges(CodebaseUndoSnapshot before, WorkspacePatchApplyResult result)
    {
        var changed = new HashSet<string>(result.ChangedFiles, StringComparer.OrdinalIgnoreCase);
        var changes = new List<WorkplaceFileChange>();
        foreach (var file in before.Files.Where(f => changed.Contains(f.RelativePath)))
        {
            // The undo snapshot is the actual before-state; the file is read only after apply.
            try
            {
                bool exists = System.IO.File.Exists(file.TargetPath);
                WorkplaceFileChange? change;
                if (exists && new System.IO.FileInfo(file.TargetPath).Length > 512 * 1024)
                    change = new WorkplaceFileChange { Path = file.TargetPath, DisplayPath = file.RelativePath,
                        UnavailableReason = "Text diff unavailable for files larger than 512 KB." };
                else
                    change = WorkplaceFileChange.FromText(file.TargetPath, file.PreviousContent,
                        exists ? System.IO.File.ReadAllText(file.TargetPath) : "", file.Existed, exists, file.RelativePath);
                if (change != null) changes.Add(change);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                changes.Add(new WorkplaceFileChange { Path = file.TargetPath, DisplayPath = file.RelativePath, UnavailableReason = ex.Message });
            }
        }
        if (_isProcessing) _runRecordedChanges.AddRange(changes);
        else
        {
            var message = _chatCards.LastOrDefault(c => c.Role is "agent" or "builder");
            if (message != null) message.FileChanges = WorkplaceFileChange.Merge(message.FileChanges.Concat(changes));
        }
    }

    private void CompletedChanges_Review(object? sender, WorkplaceChatMessage message) => ShowCapturedChanges(message.FileChanges);
    private void CompletedChanges_ReviewFile(object? sender, WorkplaceFileChange change)
    {
        if (!string.Equals(change.Kind, "Deleted", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(change.Kind, "Canvas", StringComparison.OrdinalIgnoreCase)
            && OpenFileInProjectCanvas(change.Path, change.AfterText, showSidebar: true))
        {
            return;
        }

        ShowCapturedChanges(new[] { change });
    }
    private void CompletedChanges_Undo(object? sender, WorkplaceChatMessage message)
    {
        if (ReferenceEquals(message, _agentUndoMessage) && message.CanUndoFileChanges)
            AgentUndo_Click(sender ?? this, new RoutedEventArgs());
    }

    private void ShowCapturedChanges(IReadOnlyList<WorkplaceFileChange> changes)
    {
        if (changes.Count == 0) return;
        var review = new DiffReviewWindow(changes, comments => _ = SendReviewCommentsAsync(comments)) { Owner = Window.GetWindow(this) };
        review.Show();
    }

    /// <summary>
    /// Line comments from the review window: to the running agent at its next step, or as a new
    /// turn. The chat shows the comments; the model also gets the quoted lines and IDs.
    /// </summary>
    private async Task SendReviewCommentsAsync(IReadOnlyList<DiffLineComment> comments)
    {
        string display = DiffReview.BuildDisplay(comments);
        string prompt = DiffReview.BuildPrompt(comments);
        _ = BackendLogService.LogEventAsync("Workplace.ReviewComments", $"comments:{comments.Count} running:{_isProcessing}");
        if (_isProcessing)
        {
            if (_agentInbox != null)
            {
                PostToRunningAgent(display, prompt);
                return;
            }
            AppendVisibleNotice("Axiom is still working, so your review comments wait in the message box. Send them when it finishes.");
            if (string.IsNullOrWhiteSpace(QueryInput.Text))
                QueryInput.Text = prompt;
            return;
        }
        _scriptedTurnPrompt = prompt;
        _scriptedTurnDisplay = display;
        _scriptedTurnTitle = "Review comments";
        try
        {
            HideRunFailureCard();
            await SendQueryAsync();
        }
        finally
        {
            _scriptedTurnPrompt = null;
            _scriptedTurnDisplay = null;
            _scriptedTurnTitle = null;
        }
    }
}
