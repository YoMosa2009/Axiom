using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Malx_AI;

/// <summary>What kind of step a row of a run's activity list is, which picks its icon.</summary>
internal enum ActivityKind
{
    Thought,
    Command,
    Read,
    Write,
    Search,
    List,
    Web,
    Screenshot,
    Plan,
    Check,
    Folded,
    Other
}

/// <summary>One row of a run's activity list.</summary>
internal sealed record ActivityRow(ActivityKind Kind, string Text, bool Failed, string? Detail);

/// <summary>
/// The rows of an agent run's activity list and its one-line summary ("Thought 2 times, Ran 2
/// commands"). Steps are stored as plain one-line strings in the card's Markdown (so a restored
/// session and any other Markdown view still read them); this reads them back into kinds for the
/// icon list, and writes the "thinking process" rows that carry the model's reasoning for a step.
/// </summary>
/// <remarks>
/// Owner, 2026-12-17: the step list was a column of identical green check marks. It now follows
/// the owner's reference: a summary line that expands, one icon per kind of step, and thinking
/// rows that expand to the thinking itself.
/// </remarks>
internal static class AgentActivityRows
{
    /// <summary>Marks a thinking row. Its full text follows the label between the brackets, escaped onto one line.</summary>
    public const string ThoughtMark = "∴";
    private const string DetailOpen = " ⟪";
    private const string DetailClose = "⟫";

    /// <summary>The most thinking kept on one row; the end is kept, where the model decided what to do.</summary>
    public const int MaxThoughtChars = 6_000;

    /// <summary>A thinking row for one step's reasoning. Empty when there was none.</summary>
    public static string ThoughtLine(string? reasoning)
    {
        string text = (reasoning ?? string.Empty).Trim();
        if (text.Length == 0)
            return string.Empty;
        if (text.Length > MaxThoughtChars)
            text = "… " + text[^MaxThoughtChars..].TrimStart();
        return ThoughtMark + " Thinking process" + DetailOpen + Escape(text) + DetailClose;
    }

    /// <summary>A step row carrying hidden detail, such as the saved file of a screenshot row.</summary>
    public static string WithDetail(string line, string? detail)
        => string.IsNullOrWhiteSpace(detail) ? line : line + DetailOpen + Escape(detail) + DetailClose;

    public static ActivityRow Parse(string? line)
    {
        string text = (line ?? string.Empty).Trim();
        if (text.StartsWith(ThoughtMark, StringComparison.Ordinal))
        {
            string body = text[ThoughtMark.Length..].Trim();
            string? detail = null;
            int open = body.IndexOf(DetailOpen, StringComparison.Ordinal);
            if (open >= 0 && body.EndsWith(DetailClose, StringComparison.Ordinal))
            {
                detail = Unescape(body[(open + DetailOpen.Length)..^DetailClose.Length]);
                body = body[..open].Trim();
            }
            return new ActivityRow(ActivityKind.Thought, body.Length == 0 ? "Thinking process" : body, false, detail);
        }

        string? stepDetail = null;
        int detailStart = text.IndexOf(DetailOpen, StringComparison.Ordinal);
        if (detailStart >= 0 && text.EndsWith(DetailClose, StringComparison.Ordinal))
        {
            stepDetail = Unescape(text[(detailStart + DetailOpen.Length)..^DetailClose.Length]);
            text = text[..detailStart].TrimEnd();
        }

        bool failed = false;
        if (text.Length > 0 && text[0] is '✓' or '✗' or '⊘' or '⋯')
        {
            char glyph = text[0];
            text = text[1..].TrimStart();
            if (glyph == '⋯')
                return new ActivityRow(ActivityKind.Folded, text, false, null);
            failed = glyph is '✗' or '⊘';
        }
        return new ActivityRow(KindOf(text), text, failed, stepDetail);
    }

    private static ActivityKind KindOf(string text)
    {
        static bool Starts(string t, string prefix) => t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        // Agent steps are past tense ("Ran …"); Single Model tool rows are present ("Running …").
        if (Starts(text, "Searched the web") || Starts(text, "Searching the web") || Starts(text, "Browser")
            || Starts(text, "Fetched") || Starts(text, "Opened "))
            return ActivityKind.Web;
        if (Starts(text, "Build") || Starts(text, "Tests") || Starts(text, "Type check") || Starts(text, "Lint"))
            return ActivityKind.Check;
        if (Starts(text, "Ran ") || Starts(text, "Running ") || Starts(text, "Calculat") || Starts(text, "Stopping background")
            || Starts(text, "Waiting on background") || Starts(text, "Checking background"))
            return ActivityKind.Command;
        if (Starts(text, "Read ") || Starts(text, "Reading "))
            return ActivityKind.Read;
        if (Starts(text, "Wrote ") || Starts(text, "Writing ") || Starts(text, "Edited ") || Starts(text, "Editing ")
            || Starts(text, "Added to ") || Starts(text, "Saving "))
            return ActivityKind.Write;
        if (Starts(text, "Searched") || Starts(text, "Searching"))
            return ActivityKind.Search;
        if (Starts(text, "Listed ") || Starts(text, "Listing "))
            return ActivityKind.List;
        if (Starts(text, "Took a screenshot") || Starts(text, "Looked at the screen"))
            return ActivityKind.Screenshot;
        if (Starts(text, "Updated the plan"))
            return ActivityKind.Plan;
        return ActivityKind.Other;
    }

    /// <summary>The summary line, for example "Thought 2 times, Read 1 file, Ran 3 commands, 1 failed".</summary>
    public static string Summary(IEnumerable<string>? lines)
    {
        List<ActivityRow> rows = (lines ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).Select(Parse).ToList();
        int Count(ActivityKind kind) => rows.Count(r => r.Kind == kind);
        static string Plural(int n, string one, string many) => n == 1 ? one : many;

        var parts = new List<string>();
        void Add(int n, string verb, string one, string many)
        {
            if (n > 0)
                parts.Add($"{verb} {n} {Plural(n, one, many)}");
        }
        Add(Count(ActivityKind.Thought), "Thought", "time", "times");
        Add(Count(ActivityKind.Read), "Read", "file", "files");
        Add(Count(ActivityKind.List), "Listed", "folder", "folders");
        Add(Count(ActivityKind.Search), "Searched", "time", "times");
        Add(Count(ActivityKind.Write), "Edited", "file", "files");
        Add(Count(ActivityKind.Command), "Ran", "command", "commands");
        Add(Count(ActivityKind.Web), "Used the web", "time", "times");
        Add(Count(ActivityKind.Screenshot), "Took", "screenshot", "screenshots");
        Add(Count(ActivityKind.Check), "Ran", "check", "checks");
        Add(Count(ActivityKind.Plan), "Updated the plan", "time", "times");
        int other = Count(ActivityKind.Other);
        if (other > 0)
            parts.Add($"{other} other {Plural(other, "step", "steps")}");
        int failed = rows.Count(r => r.Failed);
        if (failed > 0)
            parts.Add($"{failed} failed");
        return parts.Count == 0 ? "No steps" : string.Join(", ", parts);
    }

    /// <summary>A 16×16 stroked outline for each kind of row (WPF path markup).</summary>
    public static string IconPath(ActivityKind kind) => kind switch
    {
        // Two lobes and a centre line: a brain, as in the owner's reference.
        ActivityKind.Thought => "M8,3 C6.6,1.6 4.3,2.3 4.2,4.2 C2.7,4.4 2,5.9 2.7,7.1 C1.7,8 1.9,9.8 3.2,10.3 C3.1,12 4.7,13.2 6.3,12.5 C6.8,13.5 7.5,13.8 8,13.8 C8.5,13.8 9.2,13.5 9.7,12.5 C11.3,13.2 12.9,12 12.8,10.3 C14.1,9.8 14.3,8 13.3,7.1 C14,5.9 13.3,4.4 11.8,4.2 C11.7,2.3 9.4,1.6 8,3 Z M8,3 L8,13.8 M5.2,6.6 C6.2,6.6 6.8,7.3 6.8,8.2 M10.8,6.6 C9.8,6.6 9.2,7.3 9.2,8.2",
        // A terminal window with a prompt.
        ActivityKind.Command => "M2.5,3 L13.5,3 C14.05,3 14.5,3.45 14.5,4 L14.5,12 C14.5,12.55 14.05,13 13.5,13 L2.5,13 C1.95,13 1.5,12.55 1.5,12 L1.5,4 C1.5,3.45 1.95,3 2.5,3 Z M4.5,6.5 L6.5,8.25 L4.5,10 M8,10 L11,10",
        ActivityKind.Read => "M4,1.75 L9.75,1.75 L12.75,4.75 L12.75,14.25 L4,14.25 Z M9.75,1.75 L9.75,4.75 L12.75,4.75 M6,8 L10.75,8 M6,10.5 L10.75,10.5",
        ActivityKind.Write => "M2.75,13.25 L3.4,10.3 L10.6,3.1 C11.1,2.6 11.9,2.6 12.4,3.1 L12.9,3.6 C13.4,4.1 13.4,4.9 12.9,5.4 L5.7,12.6 Z M9.6,4.1 L11.9,6.4",
        ActivityKind.Search => "M11,6.75 C11,9.1 9.1,11 6.75,11 C4.4,11 2.5,9.1 2.5,6.75 C2.5,4.4 4.4,2.5 6.75,2.5 C9.1,2.5 11,4.4 11,6.75 Z M9.9,9.9 L13.75,13.75",
        ActivityKind.List => "M1.75,4.25 C1.75,3.7 2.2,3.25 2.75,3.25 L6,3.25 L7.5,4.75 L13.25,4.75 C13.8,4.75 14.25,5.2 14.25,5.75 L14.25,12 C14.25,12.55 13.8,13 13.25,13 L2.75,13 C2.2,13 1.75,12.55 1.75,12 Z",
        ActivityKind.Web => "M14.25,8 C14.25,11.45 11.45,14.25 8,14.25 C4.55,14.25 1.75,11.45 1.75,8 C1.75,4.55 4.55,1.75 8,1.75 C11.45,1.75 14.25,4.55 14.25,8 Z M1.75,8 L14.25,8 M8,1.75 C6.1,3.6 5.6,5.8 5.6,8 C5.6,10.2 6.1,12.4 8,14.25 C9.9,12.4 10.4,10.2 10.4,8 C10.4,5.8 9.9,3.6 8,1.75",
        ActivityKind.Screenshot => "M2,5.5 L2,3 C2,2.45 2.45,2 3,2 L5.5,2 M10.5,2 L13,2 C13.55,2 14,2.45 14,3 L14,5.5 M14,10.5 L14,13 C14,13.55 13.55,14 13,14 L10.5,14 M5.5,14 L3,14 C2.45,14 2,13.55 2,13 L2,10.5 M10,8 C10,9.1 9.1,10 8,10 C6.9,10 6,9.1 6,8 C6,6.9 6.9,6 8,6 C9.1,6 10,6.9 10,8 Z",
        ActivityKind.Plan => "M6,4.25 L13.5,4.25 M6,8 L13.5,8 M6,11.75 L13.5,11.75 M2.5,4.25 L3.25,4.25 M2.5,8 L3.25,8 M2.5,11.75 L3.25,11.75",
        // A gauge needle: a build or test check, not a generic tick.
        ActivityKind.Check => "M2.25,11.5 C2.25,7.8 4.85,4.75 8,4.75 C11.15,4.75 13.75,7.8 13.75,11.5 M8,11.5 L10.5,7.5 M2.25,11.5 L13.75,11.5",
        ActivityKind.Folded => "M3.5,8 L3.6,8 M8,8 L8.1,8 M12.4,8 L12.5,8",
        _ => "M8,3.5 L8,12.5 M3.5,8 L12.5,8",
    };

    private static string Escape(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        foreach (char c in text.Replace("\r\n", "\n"))
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': break;
                case '⟫': sb.Append('>'); break;
                case '`': sb.Append('\''); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static string Unescape(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                char next = text[++i];
                sb.Append(next == 'n' ? '\n' : next);
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }
}
