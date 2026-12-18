namespace Malx_AI.Tests
{
    using System;
    using Malx_AI.Controls;
    using Xunit;

    public class ThinkingTraceModelTests
    {
        [Theory]
        [InlineData(4.2, "Thought for 4 seconds")]
        [InlineData(1.0, "Thought for 1 second")]
        [InlineData(0.2, "Thought for 1 second")]
        [InlineData(60, "Thought for 1 minute")]
        [InlineData(125, "Thought for 2 minutes 5 seconds")]
        [InlineData(61, "Thought for 1 minute 1 second")]
        [InlineData(3600, "Thought for 1 hour")]
        public void ThoughtForLabelUsesWholeUnits(double seconds, string expected)
        {
            Assert.Equal(expected, ThinkingTraceModel.FormatThoughtFor(TimeSpan.FromSeconds(seconds)));
        }

        [Fact]
        public void ZeroOrNegativeDurationReadsAsOneSecond()
        {
            Assert.Equal("1 second", ThinkingTraceModel.FormatDuration(TimeSpan.Zero));
            Assert.Equal("1 second", ThinkingTraceModel.FormatDuration(TimeSpan.FromSeconds(-3)));
        }

        [Fact]
        public void MeasuredTimeBeatsAnyStoredHeader()
        {
            string label = ThinkingTraceModel.SettledReasoningLabel(TimeSpan.FromSeconds(7), "View reasoning");
            Assert.Equal("Thought for 7 seconds", label);
        }

        [Fact]
        public void RestoredTimedHeaderIsKept()
        {
            Assert.Equal("Thought for 12 seconds", ThinkingTraceModel.SettledReasoningLabel(null, "  Thought for 12 seconds "));
        }

        [Theory]
        [InlineData((string?)null)]
        [InlineData("")]
        [InlineData("Thinking")]
        [InlineData("View reasoning")]
        [InlineData("view REASONING")]
        public void GenericStoredHeaderFallsBackToNeutralLabel(string? header)
        {
            Assert.True(ThinkingTraceModel.IsGenericReasoningHeader(header));
            Assert.Equal(ThinkingTraceModel.UntimedReasoningLabel, ThinkingTraceModel.SettledReasoningLabel(null, header));
        }

        [Theory]
        [InlineData(0, "Ran no tools")]
        [InlineData(1, "Ran 1 tool")]
        [InlineData(3, "Ran 3 tools")]
        public void ToolsLabelCountsTools(int count, string expected)
        {
            Assert.Equal(expected, ThinkingTraceModel.SettledToolsLabel(count));
        }

        [Fact]
        public void CodingDefaultLabelCountsOnlyToolRows()
        {
            var rows = new[]
            {
                new ThinkingTraceRow { Kind = ThinkingTraceRowKind.Read, Text = "flavors.ts" },
                new ThinkingTraceRow { Kind = ThinkingTraceRowKind.Note, Text = "Looking around" },
                new ThinkingTraceRow { Kind = ThinkingTraceRowKind.Edit, Text = "ChurnSchedule.tsx" },
                new ThinkingTraceRow { Kind = ThinkingTraceRowKind.Run, Text = "npm run freeze" }
            };

            Assert.Equal("Ran 3 tools", ThinkingTraceModel.DefaultSettledLabel(ThinkingTraceVariant.Coding, null, rows));
            Assert.Equal("Searched the web", ThinkingTraceModel.DefaultSettledLabel(ThinkingTraceVariant.Search, null, rows));
            Assert.Equal("Completed 4 steps", ThinkingTraceModel.DefaultSettledLabel(ThinkingTraceVariant.Steps, null, rows));
            Assert.Equal("Thought for 2 seconds", ThinkingTraceModel.DefaultSettledLabel(ThinkingTraceVariant.Reasoning, TimeSpan.FromSeconds(2), rows));
        }

        [Fact]
        public void AddsAndDeletionsUseSignsAndRealMinus()
        {
            Assert.Equal("+74", ThinkingTraceModel.FormatAdditions(74));
            Assert.Equal("\u221241", ThinkingTraceModel.FormatDeletions(41));
            Assert.Equal(string.Empty, ThinkingTraceModel.FormatAdditions(0));
            Assert.Equal(string.Empty, ThinkingTraceModel.FormatDeletions(-2));
        }

        [Fact]
        public void EditRowDescribesFileAndChangeCounts()
        {
            var edit = new ThinkingTraceRow { Kind = ThinkingTraceRowKind.Edit, Text = "ChurnSchedule.tsx", Additions = 74, Deletions = 41 };
            var read = new ThinkingTraceRow { Kind = ThinkingTraceRowKind.Read, Text = "flavors.ts" };
            var run = new ThinkingTraceRow { Kind = ThinkingTraceRowKind.Run, Text = "npm run freeze" };

            Assert.Equal("Edit ChurnSchedule.tsx +74 \u221241", ThinkingTraceModel.DescribeRow(edit));
            Assert.Equal("Read flavors.ts", ThinkingTraceModel.DescribeRow(read));
            Assert.Equal("Run npm run freeze", ThinkingTraceModel.DescribeRow(run));
        }

        [Fact]
        public void MoreCountIsEmptyWhenNothingIsHidden()
        {
            Assert.Equal("+5 more", ThinkingTraceModel.FormatMoreCount(5));
            Assert.Equal(string.Empty, ThinkingTraceModel.FormatMoreCount(0));
        }

        [Fact]
        public void ParagraphsSplitOnBlankLinesOnly()
        {
            var paragraphs = ThinkingTraceModel.SplitParagraphs("First line\r\nstill first\r\n\r\n  \r\nSecond\n \t\nThird  ");

            Assert.Equal(3, paragraphs.Count);
            Assert.Equal("First line\nstill first", paragraphs[0]);
            Assert.Equal("Second", paragraphs[1]);
            Assert.Equal("Third", paragraphs[2]);
        }

        [Fact]
        public void EmptyReasoningHasNoParagraphs()
        {
            Assert.Empty(ThinkingTraceModel.SplitParagraphs(null));
            Assert.Empty(ThinkingTraceModel.SplitParagraphs(" \n\n "));
        }

        [Theory]
        [InlineData("https://example.com/a", true)]
        [InlineData("http://example.com", true)]
        [InlineData("file:///C:/Windows/system32/calc.exe", false)]
        [InlineData("javascript:alert(1)", false)]
        [InlineData("ms-settings:privacy", false)]
        [InlineData("example.com", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void OnlyWebLinksAreOpenable(string? url, bool expected)
        {
            Assert.Equal(expected, ThinkingTraceModel.IsOpenableUrl(url));
        }

        [Fact]
        public void DomainDropsWwwAndResultDetailPrefersExplicitDetail()
        {
            Assert.Equal("example.com", ThinkingTraceModel.DomainOf("https://www.example.com/path?q=1"));
            Assert.Equal(string.Empty, ThinkingTraceModel.DomainOf("not a url"));

            var withDetail = new ThinkingTraceRow { Kind = ThinkingTraceRowKind.SearchResult, Url = "https://www.example.com", Detail = "Example Docs" };
            var withoutDetail = withDetail with { Detail = "" };
            Assert.Equal("Example Docs", ThinkingTraceModel.ResultDetail(withDetail));
            Assert.Equal("example.com", ThinkingTraceModel.ResultDetail(withoutDetail));
        }

        [Fact]
        public void GlobeColoursRotateThroughThree()
        {
            Assert.Equal(0, ThinkingTraceModel.GlobeColorIndex(0));
            Assert.Equal(1, ThinkingTraceModel.GlobeColorIndex(1));
            Assert.Equal(2, ThinkingTraceModel.GlobeColorIndex(2));
            Assert.Equal(0, ThinkingTraceModel.GlobeColorIndex(3));
            Assert.Equal(2, ThinkingTraceModel.GlobeColorIndex(-1));
        }

        [Fact]
        public void StaggerGrowsBy120MillisecondsAndIsCapped()
        {
            Assert.Equal(TimeSpan.Zero, ThinkingTraceModel.StaggerDelay(0));
            Assert.Equal(TimeSpan.FromMilliseconds(240), ThinkingTraceModel.StaggerDelay(2));
            Assert.Equal(ThinkingTraceModel.StaggerDelay(ThinkingTraceModel.MaxStaggeredRows), ThinkingTraceModel.StaggerDelay(50));
            Assert.Equal(TimeSpan.Zero, ThinkingTraceModel.StaggerDelay(-4));
        }

        [Fact]
        public void SpinnerSitsOnTheLastUnfinishedStepOnlyWhileWorking()
        {
            var rows = new[]
            {
                new ThinkingTraceRow { Text = "Plan", IsDone = true },
                new ThinkingTraceRow { Text = "Build", IsDone = false }
            };

            Assert.Equal(1, ThinkingTraceModel.ActiveStepIndex(rows, isWorking: true));
            Assert.Equal(-1, ThinkingTraceModel.ActiveStepIndex(rows, isWorking: false));

            var allDone = new[] { rows[0], rows[1] with { IsDone = true } };
            Assert.Equal(-1, ThinkingTraceModel.ActiveStepIndex(allDone, isWorking: true));
        }
    }
}
