using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;

namespace Malx_AI.ComputerUse
{
    /// <summary>
    /// One line of session activity, as a short status badge plus its sentence.
    /// </summary>
    /// <remarks>
    /// Presentation only. <see cref="ComputerUseLogFormatting"/> decides what a line means; this
    /// only decides what that looks like, so the meaning stays testable without a display. Colours
    /// come from the theme (the panel maps <see cref="Tone"/> to SuccessBrush, WarningBrush and so
    /// on), so a badge never shows Axiom Dark's browns under another theme.
    /// </remarks>
    public enum ComputerUseTranscriptKind
    {
        Status,
        User,
        Thought,
        Action,
        /// <summary>The model speaking to the user: an answer or something they need to know.</summary>
        Reply,
        /// <summary>A run of consecutive status lines folded into one drop-down row.</summary>
        StatusGroup
    }

    public class ComputerUseLogEntry : INotifyPropertyChanged
    {
        public ComputerUseTranscriptKind Kind { get; init; } = ComputerUseTranscriptKind.Status;
        public string Badge { get; init; } = "";
        public string Body { get; init; } = "";
        public bool HasBadge => Badge.Length > 0;
        public bool HasBody => Body.Length > 0;

        /// <summary>Good, Warn, Bad, Info or Quiet: which theme colour the badge takes.</summary>
        public string Tone { get; init; } = "Quiet";

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        public static ComputerUseLogEntry Create(string line)
        {
            (string badge, ComputerUseLogSeverity severity, string body) = ComputerUseLogFormatting.Classify(line);
            return new ComputerUseLogEntry { Badge = badge, Body = body, Tone = ToneOf(severity) };
        }

        public static ComputerUseLogEntry User(string text)
            => new() { Kind = ComputerUseTranscriptKind.User, Body = text.Trim() };

        public static ComputerUseLogEntry Thought(string text)
            => new() { Kind = ComputerUseTranscriptKind.Thought, Body = text.Trim() };

        public static ComputerUseLogEntry Reply(string text)
            => new() { Kind = ComputerUseTranscriptKind.Reply, Body = text.Trim() };

        /// <summary>An action row: <paramref name="label"/> is the action ("Click 'Save'"), detail the reason or risk.</summary>
        public static ComputerUseLogEntry Action(string label, string detail)
            => new() { Kind = ComputerUseTranscriptKind.Action, Badge = label.Trim(), Body = detail.Trim() };

        internal static string ToneOf(ComputerUseLogSeverity severity)
            => severity switch
            {
                ComputerUseLogSeverity.Verified => "Good",
                ComputerUseLogSeverity.Blocked => "Bad",
                ComputerUseLogSeverity.Waiting or ComputerUseLogSeverity.Attention => "Warn",
                ComputerUseLogSeverity.Observed => "Info",
                _ => "Quiet"
            };
    }

    /// <summary>
    /// Consecutive checks and status notes as one row: "4 checks · Verified: the house is drawn".
    /// Collapsed by default, so a long run does not fill the panel with badges; open it to see them all.
    /// </summary>
    public sealed class ComputerUseStatusGroup : ComputerUseLogEntry
    {
        private bool _isExpanded;

        public ComputerUseStatusGroup() => Kind = ComputerUseTranscriptKind.StatusGroup;

        public ObservableCollection<ComputerUseLogEntry> Items { get; } = new();

        public bool IsExpanded
        {
            get => _isExpanded;
            set { if (_isExpanded != value) { _isExpanded = value; Raise(nameof(IsExpanded)); } }
        }

        public ComputerUseLogEntry? Latest => Items.LastOrDefault();

        public string Summary
        {
            get
            {
                ComputerUseLogEntry? latest = Latest;
                if (latest == null)
                    return string.Empty;
                string count = Items.Count == 1 ? "1 check" : $"{Items.Count} checks";
                string head = latest.HasBadge ? $"{latest.Badge}: {latest.Body}" : latest.Body;
                return $"{count} · {head}";
            }
        }

        public string LatestTone => Latest?.Tone ?? "Quiet";

        public void Add(ComputerUseLogEntry entry)
        {
            Items.Add(entry);
            Raise(nameof(Summary));
            Raise(nameof(LatestTone));
        }
    }
}
