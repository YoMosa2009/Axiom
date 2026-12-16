using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Malx_AI
{
    public enum DiffReviewRowKind
    {
        Context,
        Added,
        Removed,
        Gap
    }

    /// <summary>One row of the review view: a line of the diff, or "N unchanged lines" between hunks.</summary>
    /// <remarks><see cref="Index"/> keeps rows distinct: a list box treats equal records as one item.</remarks>
    public sealed record DiffReviewRow(DiffReviewRowKind Kind, string Text, int? OldLine, int? NewLine, int HiddenLines = 0, int Index = 0)
    {
        public string OldNumber => OldLine?.ToString() ?? "";
        public string NewNumber => NewLine?.ToString() ?? "";
        public string Marker => Kind switch { DiffReviewRowKind.Added => "+", DiffReviewRowKind.Removed => "−", _ => "" };
        public bool CanComment => Kind != DiffReviewRowKind.Gap;
        /// <summary>A removed line is commented on in the old version; anything else in the new one.</summary>
        public bool IsOldSide => Kind == DiffReviewRowKind.Removed;
        public int? AnchorLine => IsOldSide ? OldLine : NewLine;
    }

    /// <summary>
    /// A comment on lines of a change, anchored the way review tools anchor them (Claude Code
    /// desktop, GitHub): file, side, line range and the quoted lines, so it still makes sense to
    /// the model after the file moves on.
    /// </summary>
    public sealed record DiffLineComment(string Path, string DisplayPath, bool OldSide, int StartLine, int EndLine, string QuotedLines, string Comment)
    {
        public string Where => StartLine == EndLine ? $"line {StartLine}" : $"lines {StartLine}-{EndLine}";
        public string Label => $"{DisplayPath} {Where}{(OldSide ? " (removed)" : "")}";
    }

    /// <summary>Builds the review rows of a change and the prompt that sends line comments to the agent. Pure.</summary>
    public static class DiffReview
    {
        public const int ContextLines = 3;
        public const int MaxQuotedLines = 12;

        /// <summary>The rows of a diff with unchanged stretches folded to <see cref="ContextLines"/> around each change.</summary>
        public static IReadOnlyList<DiffReviewRow> BuildRows(string? before, string? after)
        {
            IReadOnlyList<LineDiffEntry> entries = LineDiff.Build(before, after);
            var keep = new bool[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Kind == LineDiffKind.Unchanged)
                    continue;
                for (int j = Math.Max(0, i - ContextLines); j <= Math.Min(entries.Count - 1, i + ContextLines); j++)
                    keep[j] = true;
            }

            var rows = new List<DiffReviewRow>();
            int hidden = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                if (!keep[i])
                {
                    hidden++;
                    continue;
                }
                if (hidden > 0)
                {
                    rows.Add(new DiffReviewRow(DiffReviewRowKind.Gap, $"{hidden} unchanged line{(hidden == 1 ? "" : "s")}", null, null, hidden, rows.Count));
                    hidden = 0;
                }
                LineDiffEntry e = entries[i];
                DiffReviewRowKind kind = e.Kind switch
                {
                    LineDiffKind.Added => DiffReviewRowKind.Added,
                    LineDiffKind.Removed => DiffReviewRowKind.Removed,
                    _ => DiffReviewRowKind.Context
                };
                rows.Add(new DiffReviewRow(kind, e.Text.TrimEnd('\r'), e.OldLineNumber, e.NewLineNumber, 0, rows.Count));
            }
            if (hidden > 0 && rows.Count > 0)
                rows.Add(new DiffReviewRow(DiffReviewRowKind.Gap, $"{hidden} unchanged line{(hidden == 1 ? "" : "s")}", null, null, hidden, rows.Count));
            return rows;
        }

        /// <summary>
        /// A comment on rows <paramref name="first"/>..<paramref name="last"/> (any order) of one
        /// file. Null when the range crosses a gap or has no line on one side to anchor to.
        /// </summary>
        public static DiffLineComment? CreateComment(string path, string displayPath, IReadOnlyList<DiffReviewRow> rows, int first, int last, string comment)
        {
            if (rows.Count == 0 || string.IsNullOrWhiteSpace(comment))
                return null;
            int from = Math.Clamp(Math.Min(first, last), 0, rows.Count - 1);
            int to = Math.Clamp(Math.Max(first, last), 0, rows.Count - 1);
            List<DiffReviewRow> range = rows.Skip(from).Take(to - from + 1).ToList();
            if (range.Any(r => r.Kind == DiffReviewRowKind.Gap))
                return null;
            // A range of only removed lines is anchored in the old file; otherwise in the new one,
            // with removed lines quoted for context.
            bool oldSide = range.All(r => r.Kind == DiffReviewRowKind.Removed);
            List<int> anchors = range.Select(r => oldSide ? r.OldLine : r.NewLine).Where(n => n.HasValue).Select(n => n!.Value).ToList();
            if (anchors.Count == 0)
                return null;
            var quoted = new StringBuilder();
            foreach (DiffReviewRow row in range.Take(MaxQuotedLines))
                quoted.Append(row.Kind == DiffReviewRowKind.Removed && !oldSide ? "- " : row.Kind == DiffReviewRowKind.Added ? "+ " : "  ").AppendLine(row.Text);
            if (range.Count > MaxQuotedLines)
                quoted.AppendLine($"  … ({range.Count - MaxQuotedLines} more lines)");
            return new DiffLineComment(path, displayPath, oldSide, anchors.Min(), anchors.Max(), quoted.ToString().TrimEnd(), comment.Trim());
        }

        /// <summary>What the chat shows: the comments, without the quoted code.</summary>
        public static string BuildDisplay(IReadOnlyList<DiffLineComment> comments)
        {
            var text = new StringBuilder($"Review comments ({comments.Count}):");
            for (int i = 0; i < comments.Count; i++)
                text.Append('\n').Append($"[C{i + 1}] {comments[i].Label}: {comments[i].Comment}");
            return text.ToString();
        }

        /// <summary>
        /// What the agent reads: each comment with an ID, where it is, the lines it is about and
        /// what to do, and a request to answer per ID (the format the research recommends).
        /// </summary>
        public static string BuildPrompt(IReadOnlyList<DiffLineComment> comments)
        {
            var text = new StringBuilder();
            text.AppendLine($"I reviewed your changes and left {comments.Count} comment{(comments.Count == 1 ? "" : "s")} on specific lines. Address each one in the files.");
            text.AppendLine("Line numbers are from when I reviewed; if a file has changed since, find the quoted lines. Read a file before you edit it.");
            for (int i = 0; i < comments.Count; i++)
            {
                DiffLineComment c = comments[i];
                text.AppendLine();
                text.AppendLine($"[C{i + 1}] {c.Path} {c.Where} ({(c.OldSide ? "old version, lines you removed" : "new version")})");
                text.AppendLine("```");
                text.AppendLine(c.QuotedLines);
                text.AppendLine("```");
                text.AppendLine(c.Comment);
            }
            text.AppendLine();
            text.Append("When you finish, report back per comment ID: what you changed for it, or why you left it as is.");
            return text.ToString();
        }
    }
}
