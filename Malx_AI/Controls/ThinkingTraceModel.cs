using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Malx_AI.Controls
{
    /// <summary>The four shapes a <c>ThinkingTrace</c> body can take.</summary>
    public enum ThinkingTraceVariant
    {
        /// <summary>Checklist rows: a check when done, a spinner on the current row while working.</summary>
        Steps,

        /// <summary>The model's reasoning as wrapped paragraphs.</summary>
        Reasoning,

        /// <summary>An optional query row, clickable result rows and a "+N more" footer.</summary>
        Search,

        /// <summary>Tool rows such as "Read file.cs", "Edit file.cs +74 −41", "Run npm test".</summary>
        Coding
    }

    public enum ThinkingTraceRowKind
    {
        Step,
        Paragraph,
        SearchQuery,
        SearchResult,
        Read,
        Edit,
        Run,
        Note
    }

    /// <summary>One row of a trace. Immutable: a change (e.g. a step finishing) is a new row.</summary>
    public sealed record ThinkingTraceRow
    {
        public ThinkingTraceRowKind Kind { get; init; } = ThinkingTraceRowKind.Step;

        /// <summary>Step text, paragraph text, search query, result title, file path or command.</summary>
        public string Text { get; init; } = string.Empty;

        /// <summary>Secondary text, e.g. a search result's domain. Derived from <see cref="Url"/> when empty.</summary>
        public string Detail { get; init; } = string.Empty;

        public string Url { get; init; } = string.Empty;
        public int Additions { get; init; }
        public int Deletions { get; init; }
        public bool IsDone { get; init; }
    }

    /// <summary>
    /// Pure label, duration and row logic behind the <c>ThinkingTrace</c> control. No WPF here,
    /// so the test project can link it.
    /// </summary>
    public static class ThinkingTraceModel
    {
        public const string DefaultActiveLabel = "Thinking";

        /// <summary>Shown for a restored reply whose thinking time was never recorded.</summary>
        public const string UntimedReasoningLabel = "Thought process";

        /// <summary>Delay between consecutive rows fading in.</summary>
        public static readonly TimeSpan RowStagger = TimeSpan.FromMilliseconds(120);

        /// <summary>Rows past this index fade in together, so a long list never takes seconds to appear.</summary>
        public const int MaxStaggeredRows = 8;

        private static readonly Regex ParagraphBreakRegex = new(@"\n[ \t]*\n", RegexOptions.Compiled);

        /// <summary>"4 seconds", "1 second", "1 minute", "2 minutes 5 seconds". Never below 1 second.</summary>
        public static string FormatDuration(TimeSpan elapsed)
        {
            int totalSeconds = elapsed <= TimeSpan.Zero ? 1 : Math.Max(1, (int)Math.Round(elapsed.TotalSeconds, MidpointRounding.AwayFromZero));
            if (totalSeconds < 60)
                return Plural(totalSeconds, "second");

            int hours = totalSeconds / 3600;
            int minutes = totalSeconds % 3600 / 60;
            int seconds = totalSeconds % 60;
            if (hours > 0)
                return minutes == 0 ? Plural(hours, "hour") : $"{Plural(hours, "hour")} {Plural(minutes, "minute")}";
            return seconds == 0 ? Plural(minutes, "minute") : $"{Plural(minutes, "minute")} {Plural(seconds, "second")}";
        }

        public static string FormatThoughtFor(TimeSpan elapsed) => "Thought for " + FormatDuration(elapsed);

        /// <summary>
        /// The placeholder headers older builds stored for a reply's reasoning ("Thinking",
        /// "View reasoning"). They say nothing about the time taken, so a recorded time replaces them.
        /// </summary>
        public static bool IsGenericReasoningHeader(string? header)
        {
            if (string.IsNullOrWhiteSpace(header))
                return true;
            string trimmed = header.Trim();
            return string.Equals(trimmed, DefaultActiveLabel, StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "View reasoning", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The settled header for a reasoning trace: the real thinking time when it was measured,
        /// else a meaningful stored header (e.g. "Thought for 4 seconds" from history), else a neutral label.
        /// </summary>
        public static string SettledReasoningLabel(TimeSpan? elapsed, string? storedHeader)
        {
            if (elapsed.HasValue)
                return FormatThoughtFor(elapsed.Value);
            if (!IsGenericReasoningHeader(storedHeader))
                return storedHeader!.Trim();
            return UntimedReasoningLabel;
        }

        public static string SettledToolsLabel(int toolCount)
            => toolCount <= 0 ? "Ran no tools" : "Ran " + Plural(toolCount, "tool");

        public static string SettledStepsLabel(int stepCount)
            => stepCount <= 0 ? "Done" : "Completed " + Plural(stepCount, "step");

        public static string SettledSearchLabel() => "Searched the web";

        /// <summary>The label a trace settles on when the caller supplied none.</summary>
        public static string DefaultSettledLabel(ThinkingTraceVariant variant, TimeSpan? elapsed, IReadOnlyList<ThinkingTraceRow>? rows)
        {
            rows ??= Array.Empty<ThinkingTraceRow>();
            return variant switch
            {
                ThinkingTraceVariant.Reasoning => SettledReasoningLabel(elapsed, null),
                ThinkingTraceVariant.Search => SettledSearchLabel(),
                ThinkingTraceVariant.Coding => SettledToolsLabel(CountToolRows(rows)),
                _ => SettledStepsLabel(rows.Count)
            };
        }

        public static int CountToolRows(IReadOnlyList<ThinkingTraceRow> rows)
        {
            int count = 0;
            foreach (ThinkingTraceRow row in rows)
            {
                if (row.Kind is ThinkingTraceRowKind.Read or ThinkingTraceRowKind.Edit or ThinkingTraceRowKind.Run)
                    count++;
            }
            return count;
        }

        /// <summary>"+74"; empty for zero or less.</summary>
        public static string FormatAdditions(int additions) => additions > 0 ? "+" + additions : string.Empty;

        /// <summary>"−41" with a real minus sign (U+2212); empty for zero or less.</summary>
        public static string FormatDeletions(int deletions) => deletions > 0 ? "−" + deletions : string.Empty;

        /// <summary>"+3 more"; empty for zero or less.</summary>
        public static string FormatMoreCount(int more) => more > 0 ? $"+{more} more" : string.Empty;

        /// <summary>The verb a coding row starts with ("Read", "Edit", "Run"); empty for other kinds.</summary>
        public static string CodingVerb(ThinkingTraceRowKind kind) => kind switch
        {
            ThinkingTraceRowKind.Read => "Read",
            ThinkingTraceRowKind.Edit => "Edit",
            ThinkingTraceRowKind.Run => "Run",
            _ => string.Empty
        };

        /// <summary>A coding row as plain text, e.g. "Edit ChurnSchedule.tsx +74 −41".</summary>
        public static string DescribeRow(ThinkingTraceRow row)
        {
            ArgumentNullException.ThrowIfNull(row);
            string verb = CodingVerb(row.Kind);
            string text = verb.Length == 0 ? row.Text.Trim() : (verb + " " + row.Text.Trim()).Trim();
            if (row.Kind == ThinkingTraceRowKind.Edit)
            {
                string adds = FormatAdditions(row.Additions);
                string dels = FormatDeletions(row.Deletions);
                if (adds.Length > 0)
                    text += " " + adds;
                if (dels.Length > 0)
                    text += " " + dels;
            }
            return text;
        }

        /// <summary>
        /// Splits reasoning into paragraphs on blank lines. Single line breaks stay inside a
        /// paragraph; empty paragraphs are dropped.
        /// </summary>
        public static IReadOnlyList<string> SplitParagraphs(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return Array.Empty<string>();

            string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var paragraphs = new List<string>();
            foreach (string part in ParagraphBreakRegex.Split(normalized))
            {
                string trimmed = part.Trim();
                if (trimmed.Length > 0)
                    paragraphs.Add(trimmed);
            }
            return paragraphs;
        }

        /// <summary>Only absolute http and https links may be opened from a trace.</summary>
        public static bool IsOpenableUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;
            return Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                && !string.IsNullOrEmpty(uri.Host);
        }

        /// <summary>"example.com" for "https://www.example.com/a"; empty when the URL is not absolute.</summary>
        public static string DomainOf(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host))
                return string.Empty;
            string host = uri.Host;
            return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
        }

        /// <summary>The secondary text of a search result: its detail, else the URL's domain.</summary>
        public static string ResultDetail(ThinkingTraceRow row)
        {
            ArgumentNullException.ThrowIfNull(row);
            return string.IsNullOrWhiteSpace(row.Detail) ? DomainOf(row.Url) : row.Detail.Trim();
        }

        /// <summary>Which of the three globe dot colours (accent, orange, green) a result row uses.</summary>
        public static int GlobeColorIndex(int resultIndex) => ((resultIndex % 3) + 3) % 3;

        /// <summary>When the row at <paramref name="indexAmongNew"/> (0 = first new row) starts fading in.</summary>
        public static TimeSpan StaggerDelay(int indexAmongNew)
        {
            int clamped = Math.Clamp(indexAmongNew, 0, MaxStaggeredRows);
            return TimeSpan.FromTicks(RowStagger.Ticks * clamped);
        }

        /// <summary>
        /// The row that shows a spinner: the last unfinished step, only while the trace is working.
        /// -1 when none.
        /// </summary>
        public static int ActiveStepIndex(IReadOnlyList<ThinkingTraceRow> rows, bool isWorking)
        {
            ArgumentNullException.ThrowIfNull(rows);
            if (!isWorking)
                return -1;
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                if (rows[i].Kind is ThinkingTraceRowKind.SearchQuery or ThinkingTraceRowKind.SearchResult or ThinkingTraceRowKind.Paragraph)
                    continue;
                return rows[i].IsDone ? -1 : i;
            }
            return -1;
        }

        private static string Plural(int count, string unit) => count == 1 ? $"1 {unit}" : $"{count} {unit}s";
    }
}
