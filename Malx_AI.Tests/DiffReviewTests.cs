using System.Linq;
using Malx_AI;
using Xunit;

namespace Malx_AI.Tests
{
    public sealed class DiffReviewTests
    {
        private static string Lines(int from, int to) => string.Join("\n", Enumerable.Range(from, to - from + 1).Select(i => $"line {i}"));

        [Fact]
        public void UnchangedStretchesFoldToThreeLinesOfContext()
        {
            string before = Lines(1, 40);
            string after = before.Replace("line 20", "line twenty");
            var rows = DiffReview.BuildRows(before, after);

            Assert.Equal(DiffReviewRowKind.Gap, rows[0].Kind);
            Assert.Equal(16, rows[0].HiddenLines);
            Assert.Single(rows, r => r.Kind == DiffReviewRowKind.Removed && r.Text == "line 20");
            Assert.Single(rows, r => r.Kind == DiffReviewRowKind.Added && r.Text == "line twenty" && r.NewLine == 20);
            Assert.Equal(DiffReviewRowKind.Gap, rows[^1].Kind);
            Assert.Equal(Enumerable.Range(0, rows.Count), rows.Select(r => r.Index));
        }

        [Fact]
        public void TwoFoldsWithTheSameSizeAreStillDifferentRows()
        {
            string before = Lines(1, 30);
            string after = before.Replace("line 15", "changed");
            var rows = DiffReview.BuildRows(before, after);
            var gaps = rows.Where(r => r.Kind == DiffReviewRowKind.Gap).ToList();
            Assert.Equal(2, gaps.Count);
            Assert.NotEqual(gaps[0], gaps[1]);
        }

        [Fact]
        public void ACommentOnAnAddedLineIsAnchoredInTheNewFile()
        {
            var rows = DiffReview.BuildRows(Lines(1, 10), Lines(1, 10).Replace("line 5", "line five"));
            int added = rows.ToList().FindIndex(r => r.Kind == DiffReviewRowKind.Added);
            DiffLineComment? comment = DiffReview.CreateComment(@"C:\p\a.txt", "a.txt", rows, added, added, "  Use a number.  ");
            Assert.NotNull(comment);
            Assert.False(comment!.OldSide);
            Assert.Equal(5, comment.StartLine);
            Assert.Equal("Use a number.", comment.Comment);
            Assert.Equal("+ line five", comment.QuotedLines);
        }

        [Fact]
        public void ARangeOfRemovedLinesIsAnchoredInTheOldFile()
        {
            var rows = DiffReview.BuildRows(Lines(1, 10), "line 1\nline 2\nline 3\nline 8\nline 9\nline 10");
            var removed = rows.Select((r, i) => (r, i)).Where(x => x.r.Kind == DiffReviewRowKind.Removed).Select(x => x.i).ToList();
            DiffLineComment? comment = DiffReview.CreateComment("b.txt", "b.txt", rows, removed[^1], removed[0], "Why delete these?");
            Assert.NotNull(comment);
            Assert.True(comment!.OldSide);
            Assert.Equal("lines 4-7", comment.Where);
        }

        [Fact]
        public void ARangeAcrossAFoldOrWithNoTextIsRefused()
        {
            string before = Lines(1, 40);
            string after = before.Replace("line 5", "x").Replace("line 35", "y");
            var rows = DiffReview.BuildRows(before, after);
            int gap = rows.ToList().FindIndex(r => r.Kind == DiffReviewRowKind.Gap && r.Index > 0);
            Assert.Null(DiffReview.CreateComment("c.txt", "c.txt", rows, gap - 1, gap + 1, "spans a fold"));
            Assert.Null(DiffReview.CreateComment("c.txt", "c.txt", rows, 1, 1, "   "));
        }

        [Fact]
        public void ThePromptHasIdsQuotedLinesAndAsksForAnAnswerPerComment()
        {
            var rows = DiffReview.BuildRows("a\nb\nc", "a\nB\nc");
            int added = rows.ToList().FindIndex(r => r.Kind == DiffReviewRowKind.Added);
            var first = DiffReview.CreateComment("src/x.cs", "x.cs", rows, added, added, "Keep it lowercase.")!;
            var second = DiffReview.CreateComment("src/y.cs", "y.cs", rows, 0, 0, "Add a test.")!;

            string prompt = DiffReview.BuildPrompt(new[] { first, second });
            Assert.Contains("[C1] src/x.cs line 2 (new version)", prompt);
            Assert.Contains("```\n+ B\n```".Replace("\n", System.Environment.NewLine), prompt);
            Assert.Contains("[C2] src/y.cs line 1", prompt);
            Assert.Contains("report back per comment ID", prompt);

            string display = DiffReview.BuildDisplay(new[] { first, second });
            Assert.StartsWith("Review comments (2):", display);
            Assert.DoesNotContain("```", display);
        }
    }
}
