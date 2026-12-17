using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Threading;
using System.Windows;
using System.Windows.Input;

namespace Malx_AI.ComputerUse
{
    public partial class ComputerUseSessionWindow : Window
    {
        private TaskCompletionSource<bool>? _permissionSource;
        private readonly ObservableCollection<ComputerUseLogEntry> _logEntries = new();
        // A model turn is the only part of a session with no visible progress of its own. Without
        // a ticking counter a slow local server and a hung one look identical -- a motionless
        // window with a single unchanging line -- and the run reads as broken either way.
        private readonly System.Windows.Threading.DispatcherTimer _waitTimer =
            new() { Interval = TimeSpan.FromSeconds(1) };
        private DateTime _waitStartedUtc;
        private string _waitLabel = "";
        private bool _waitHintShown;

        // Voice mode outlives one session: turned on once, the next session's panel listens too.
        private static bool s_voiceModeOn;
        private readonly DictationController _voice;

        public ComputerUseSessionWindow()
        {
            InitializeComponent();
            _voice = new DictationController(MicButton,
                () => MessageInput.Text,
                text => { MessageInput.Text = text; MessageInput.CaretIndex = text.Length; },
                problem => AppendLog("[VOICE] " + problem),
                endSilenceMs: 1100)
            {
                PhraseSubmitted = OnSpokenPhrase
            };
            MicButton.Checked += (_, _) => s_voiceModeOn = true;
            MicButton.Unchecked += (_, _) =>
            {
                s_voiceModeOn = false;
                SpokenReplies.Cancel();
            };
            Loaded += (_, _) =>
            {
                if (s_voiceModeOn)
                    MicButton.IsChecked = true;
            };
            Closing += (_, _) =>
            {
                bool keep = s_voiceModeOn;
                SpokenReplies.Cancel();
                _ = _voice.StopQuietlyAsync();
                s_voiceModeOn = keep;
            };
            LogEntries.ItemsSource = _logEntries;
            Loaded += ComputerUseSessionWindow_Loaded;
            _waitTimer.Tick += WaitTimer_Tick;
            Closed += (_, _) => _waitTimer.Stop();
            if (SystemParameters.ClientAreaAnimation
                && TryFindResource("LivePulse") is System.Windows.Media.Animation.Storyboard pulse)
                Loaded += (_, _) => pulse.Begin(this, true);
        }

        /// <summary>Raised when the user sends an instruction from the panel while the session runs.</summary>
        public event Action<string>? UserMessageSubmitted;

        /// <summary>True while voice mode is on in this panel.</summary>
        public bool VoiceMode => MicButton.IsChecked == true;

        /// <summary>The model speaking to the user: shown as its own bubble and read aloud in voice mode.</summary>
        public void AppendReply(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;
            AddEntry(ComputerUseLogEntry.Reply(text));
            Say(text);
        }

        /// <summary>Reads <paramref name="text"/> aloud when voice mode is on.</summary>
        public void Say(string text)
        {
            if (VoiceMode)
                SpokenReplies.Speak(text, muted => _voice.Muted = muted);
        }

        private void OnSpokenPhrase(string text)
        {
            AppendUserMessage(text);
            if (ComputerUseVoiceText.IsStopCommand(text))
            {
                _permissionSource?.TrySetResult(false);
                StopRequested?.Invoke();
                return;
            }
            UserMessageSubmitted?.Invoke(text);
        }

        /// <summary>The user's own message, shown as a chat bubble.</summary>
        public void AppendUserMessage(string text) => AddEntry(ComputerUseLogEntry.User(text));

        /// <summary>The model's reasoning for this step, shown as plain chat text.</summary>
        public void AppendThought(string text)
        {
            if (!string.IsNullOrWhiteSpace(text))
                AddEntry(ComputerUseLogEntry.Thought(text));
        }

        /// <summary>A tool/action row, e.g. "Click 'Save'" with its risk note.</summary>
        public void AppendAction(string label, string detail)
        {
            if (!string.IsNullOrWhiteSpace(label))
                AddEntry(ComputerUseLogEntry.Action(label, detail ?? ""));
        }

        private void AddEntry(ComputerUseLogEntry entry)
        {
            _logEntries.Add(entry);
            TrimAndScroll();
        }

        private void TrimAndScroll()
        {
            while (_logEntries.Count > MaxVisibleLogEntries)
                _logEntries.RemoveAt(0);
            EmptyLogHint.Visibility = _logEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            LogScroll.ScrollToEnd();
        }

        private void SubmitMessage()
        {
            string text = MessageInput.Text.Trim();
            if (text.Length == 0)
                return;
            MessageInput.Clear();
            AppendUserMessage(text);
            UserMessageSubmitted?.Invoke(text);
        }

        private void SendMessageButton_Click(object sender, RoutedEventArgs e) => SubmitMessage();

        private void MessageInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                SubmitMessage();
            }
        }

        private void MessageInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
            => MessagePlaceholder.Visibility = MessageInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>Shows <paramref name="label"/> with a live elapsed time until <see cref="EndWait"/>.</summary>
        public void BeginWait(string label)
        {
            _waitLabel = string.IsNullOrWhiteSpace(label) ? "Working" : label.Trim();
            _waitStartedUtc = DateTime.UtcNow;
            _waitHintShown = false;
            SetStatus(_waitLabel);
            _waitTimer.Start();
        }

        public void EndWait() => _waitTimer.Stop();

        private void WaitTimer_Tick(object? sender, EventArgs e)
        {
            int seconds = (int)(DateTime.UtcNow - _waitStartedUtc).TotalSeconds;
            StatusText.Text = $"{_waitLabel} · {seconds}s";
            // Said once, not every tick. A local server's first request can genuinely take minutes
            // while it loads the model, and the user needs to know waiting is expected.
            if (!_waitHintShown && seconds >= 45)
            {
                _waitHintShown = true;
                AppendLog($"Still waiting for the model to respond ({seconds}s). A local server can take a "
                    + "while on its first request; press Stop to cancel.");
            }
        }

        public ComputerUseMode Mode => AutopilotModeRadio.IsChecked == true
            ? ComputerUseMode.Autopilot
            : ComputerUseMode.Ask;

        public event Action? StopRequested;
        public event Action<ComputerUseMode>? ModeChanged;

        public void SetStatus(string status)
        {
            StatusText.Text = string.IsNullOrWhiteSpace(status) ? "Idle" : status.Trim();
        }

        // Bounded so a long session cannot grow the panel without limit; the oldest entries fall
        // off the top exactly as the old character cap did.
        private const int MaxVisibleLogEntries = 120;

        public void AppendLog(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;

            // A controller observation can carry several tagged lines at once. Each becomes its own
            // entry so every status word gets its own badge, rather than one badge for a paragraph.
            // Consecutive status lines fold into one drop-down row, so checks do not pile up
            // as a growing stack of badges between the model's actions.
            foreach (string part in line.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string text = part.Trim();
                if (text.Length == 0)
                    continue;
                if (_logEntries.Count == 0 || _logEntries[^1] is not ComputerUseStatusGroup group)
                {
                    group = new ComputerUseStatusGroup();
                    _logEntries.Add(group);
                }
                group.Add(ComputerUseLogEntry.Create(text));
            }

            TrimAndScroll();
        }

        public void ClearPermission()
        {
            PermissionPanel.Visibility = Visibility.Collapsed;
            PendingActionText.Text = string.Empty;
            _permissionSource?.TrySetResult(false);
            _permissionSource = null;
        }

        public Task<bool> RequestPermissionAsync(string explanation)
        {
            _permissionSource?.TrySetResult(false);
            _permissionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            PendingActionText.Text = explanation;
            PermissionPanel.Visibility = Visibility.Visible;
            Activate();
            return _permissionSource.Task;
        }

        public async Task<bool> RequestRecoveryAsync(string reason, CancellationToken token)
        {
            SetStatus("Paused — model unavailable; progress retained");
            Task<bool> choice = RequestPermissionAsync(reason + "\nNo action will be repeated. Retry resumes from a fresh screenshot.");
            PermissionHeading.Text = "Model response interrupted";
            AllowActionButton.Content = "Retry";
            DenyActionButton.Content = "Stop";
            try { return await choice.WaitAsync(token); }
            finally
            {
                ClearPermission();
                PermissionHeading.Text = "Permission needed";
                AllowActionButton.Content = "Allow";
                DenyActionButton.Content = "Deny";
            }
        }

        private void ComputerUseSessionWindow_Loaded(object sender, RoutedEventArgs e)
        {
            Rect area = SystemParameters.WorkArea;
            Left = Math.Max(area.Left + 16, area.Right - Width - 20);
            Top = Math.Max(area.Top + 16, area.Top + 28);
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed)
                return;
            try { DragMove(); } catch { }
        }

        private void StopButton_Click(object sender, RoutedEventArgs e)
        {
            _permissionSource?.TrySetResult(false);
            StopRequested?.Invoke();
        }

        private void AllowButton_Click(object sender, RoutedEventArgs e)
        {
            PermissionPanel.Visibility = Visibility.Collapsed;
            _permissionSource?.TrySetResult(true);
            _permissionSource = null;
        }

        private void DenyButton_Click(object sender, RoutedEventArgs e)
        {
            PermissionPanel.Visibility = Visibility.Collapsed;
            _permissionSource?.TrySetResult(false);
            _permissionSource = null;
        }

        private void ModeRadio_Checked(object sender, RoutedEventArgs e)
        {
            ModeChanged?.Invoke(Mode);
        }
    }
}
