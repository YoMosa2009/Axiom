using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Malx_AI
{
    /// <summary>A comment shown in the diff under the lines it is about.</summary>
    public sealed record DiffCommentBubble(DiffLineComment Comment, int Number)
    {
        public string Tag => $"C{Number}";
    }

    /// <summary>
    /// Reviews a run's recorded changes with line comments (Claude Code desktop's diff view):
    /// click a line, or Shift+click a range, write a comment, and send them all to Axiom in one
    /// message it answers per comment.
    /// </summary>
    public partial class DiffReviewWindow : Window
    {
        public sealed record FileEntry(WorkplaceFileChange Change)
        {
            public string Summary => Change.UnavailableReason != null
                ? Change.Kind + " · diff not available"
                : $"{Change.Kind} · {Change.CountsDescription}";
        }

        private readonly List<FileEntry> _files;
        private readonly Dictionary<WorkplaceFileChange, IReadOnlyList<DiffReviewRow>> _rows = new(ReferenceEqualityComparer.Instance);
        private readonly List<DiffLineComment> _comments = new();
        private readonly ObservableCollection<object> _items = new();
        private readonly Action<IReadOnlyList<DiffLineComment>> _send;
        private WorkplaceFileChange? _current;
        private int _loadVersion;
        private (int First, int Last)? _pick;

        public DiffReviewWindow(IReadOnlyList<WorkplaceFileChange> changes, Action<IReadOnlyList<DiffLineComment>> send)
        {
            InitializeComponent();
            _send = send;
            _files = changes.Select(c => new FileEntry(c)).ToList();
            FileList.ItemsSource = _files;
            DiffList.ItemsSource = _items;
            PreviewKeyDown += Window_PreviewKeyDown;
            Closing += Window_Closing;
            Loaded += (_, _) => FileList.SelectedIndex = _files.Count > 0 ? 0 : -1;
            RefreshCommentCount();
        }

        private async void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (FileList.SelectedItem is not FileEntry entry)
                return;
            HideComposer();
            WorkplaceFileChange change = entry.Change;
            _current = change;
            int version = ++_loadVersion;
            _items.Clear();
            if (change.UnavailableReason != null || (change.BeforeText == null && change.AfterText == null))
            {
                ShowStatus(change.UnavailableReason ?? "This change was recorded without its text, so there is no diff to review.");
                return;
            }
            ShowStatus("Preparing the diff…");
            if (!_rows.TryGetValue(change, out IReadOnlyList<DiffReviewRow>? rows))
            {
                rows = await Task.Run(() => DiffReview.BuildRows(change.BeforeText, change.AfterText));
                _rows[change] = rows;
            }
            if (version != _loadVersion)
                return;
            if (rows.Count == 0)
            {
                ShowStatus("No line changes in this file.");
                return;
            }
            ShowStatus(null);
            RebuildItems();
            DiffList.ScrollIntoView(_items.FirstOrDefault(i => i is DiffReviewRow { Kind: not DiffReviewRowKind.Context }) ?? _items[0]);
        }

        private void ShowStatus(string? text)
        {
            DiffStatusText.Text = text ?? string.Empty;
            DiffStatusText.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>The rows of the current file with each comment placed under its last line.</summary>
        private void RebuildItems()
        {
            if (_current == null || !_rows.TryGetValue(_current, out IReadOnlyList<DiffReviewRow>? rows))
                return;
            _items.Clear();
            var bubbles = _comments.Select((c, i) => (Comment: c, Number: i + 1))
                .Where(x => string.Equals(x.Comment.Path, _current.Path, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (DiffReviewRow row in rows)
            {
                _items.Add(row);
                foreach (var bubble in bubbles.Where(b => (b.Comment.OldSide ? row.Kind == DiffReviewRowKind.Removed && row.OldLine == b.Comment.EndLine
                                                                              : row.Kind != DiffReviewRowKind.Removed && row.NewLine == b.Comment.EndLine)))
                    _items.Add(new DiffCommentBubble(bubble.Comment, bubble.Number));
            }
        }

        private void DiffList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_current == null)
                return;
            // Clicking a comment selects nothing to comment on.
            foreach (object item in DiffList.SelectedItems.Cast<object>().Where(i => i is not DiffReviewRow).ToList())
                DiffList.SelectedItems.Remove(item);
            List<int> picked = DiffList.SelectedItems.OfType<DiffReviewRow>()
                .Select(r => IndexInRows(r)).Where(i => i >= 0).OrderBy(i => i).ToList();
            if (picked.Count == 0)
            {
                if (string.IsNullOrWhiteSpace(ComposerBox.Text))
                    HideComposer();
                return;
            }
            IReadOnlyList<DiffReviewRow> rows = _rows[_current];
            int first = picked[0], last = picked[^1];
            if (rows.Skip(first).Take(last - first + 1).Any(r => r.Kind == DiffReviewRowKind.Gap))
            {
                ShowComposer(null, "Pick lines inside one block of changes. The folded lines between blocks can't be commented on.");
                return;
            }
            DiffLineComment? probe = DiffReview.CreateComment(_current.Path, _current.DisplayPath, rows, first, last, "x");
            if (probe == null)
            {
                ShowComposer(null, "Pick a line to comment on.");
                return;
            }
            _pick = (first, last);
            ShowComposer(probe, null);
        }

        private int IndexInRows(DiffReviewRow row)
        {
            if (_current == null || !_rows.TryGetValue(_current, out IReadOnlyList<DiffReviewRow>? rows))
                return -1;
            return row.Index >= 0 && row.Index < rows.Count && ReferenceEquals(rows[row.Index], row) ? row.Index : -1;
        }

        private void ShowComposer(DiffLineComment? target, string? problem)
        {
            ComposerPanel.Visibility = Visibility.Visible;
            if (target == null)
            {
                _pick = null;
                ComposerTarget.Text = problem ?? string.Empty;
                ComposerBox.IsEnabled = false;
                AddCommentButton.IsEnabled = false;
                return;
            }
            ComposerTarget.Text = $"Comment on {target.Label}";
            ComposerBox.IsEnabled = true;
            AddCommentButton.IsEnabled = true;
            Dispatcher.BeginInvoke(new Action(() => ComposerBox.Focus()), System.Windows.Threading.DispatcherPriority.Input);
        }

        private void HideComposer()
        {
            _pick = null;
            ComposerPanel.Visibility = Visibility.Collapsed;
            ComposerBox.Text = string.Empty;
        }

        private void AddComment_Click(object sender, RoutedEventArgs e) => AddComment();

        private void AddComment()
        {
            if (_current == null || _pick is not { } pick || string.IsNullOrWhiteSpace(ComposerBox.Text))
            {
                ComposerBox.Focus();
                return;
            }
            DiffLineComment? comment = DiffReview.CreateComment(_current.Path, _current.DisplayPath, _rows[_current], pick.First, pick.Last, ComposerBox.Text);
            if (comment == null)
                return;
            _comments.Add(comment);
            object? anchor = DiffList.SelectedItems.OfType<DiffReviewRow>().LastOrDefault();
            HideComposer();
            DiffList.UnselectAll();
            RebuildItems();
            RefreshCommentCount();
            if (anchor != null)
                DiffList.ScrollIntoView(anchor);
        }

        private void CancelComment_Click(object sender, RoutedEventArgs e)
        {
            HideComposer();
            DiffList.UnselectAll();
        }

        private void RemoveComment_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not DiffCommentBubble bubble)
                return;
            _comments.Remove(bubble.Comment);
            RebuildItems();
            RefreshCommentCount();
        }

        private void RefreshCommentCount()
        {
            int files = _comments.Select(c => c.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            CommentCountText.Text = _comments.Count == 0
                ? "No comments yet"
                : $"{_comments.Count} comment{(_comments.Count == 1 ? "" : "s")} on {files} file{(files == 1 ? "" : "s")}";
            SendButton.IsEnabled = _comments.Count > 0;
            SendButton.Content = _comments.Count == 0 ? "Send comments to Axiom" : $"Send {_comments.Count} comment{(_comments.Count == 1 ? "" : "s")} to Axiom";
        }

        private void ComposerBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                AddComment();
            }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Shift)
            {
                e.Handled = true;
                int caret = ComposerBox.CaretIndex;
                ComposerBox.Text = ComposerBox.Text.Insert(caret, Environment.NewLine);
                ComposerBox.CaretIndex = caret + Environment.NewLine.Length;
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                HideComposer();
                DiffList.UnselectAll();
                DiffList.Focus();
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                // A comment still being written goes with the others.
                if (_pick != null && !string.IsNullOrWhiteSpace(ComposerBox.Text))
                    AddComment();
                if (_comments.Count > 0)
                    Send();
            }
        }

        private void Send_Click(object sender, RoutedEventArgs e) => Send();

        private bool _sent;

        private void Send()
        {
            if (_comments.Count == 0)
                return;
            _sent = true;
            _send(_comments.ToList());
            Close();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_sent || _comments.Count == 0)
                return;
            MessageBoxResult answer = AxiomDialog.Show(this,
                $"You have {_comments.Count} unsent comment{(_comments.Count == 1 ? "" : "s")}. Close and discard {(_comments.Count == 1 ? "it" : "them")}?",
                "Discard comments?", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
                e.Cancel = true;
        }
    }
}
