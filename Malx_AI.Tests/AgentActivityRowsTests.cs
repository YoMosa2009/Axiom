using System;
using Malx_AI;
using Malx_AI.Agent;
using Xunit;

namespace Malx_AI.Tests;

public class AgentActivityRowsTests
{
    [Fact]
    public void EachKindOfStepGetsItsOwnIconNotATick()
    {
        Assert.Equal(ActivityKind.Command, AgentActivityRows.Parse("✓ Ran npm test (2.1s)").Kind);
        Assert.Equal(ActivityKind.Read, AgentActivityRows.Parse("✓ Read index.html").Kind);
        Assert.Equal(ActivityKind.Write, AgentActivityRows.Parse("✓ Wrote app.js +40 -0").Kind);
        Assert.Equal(ActivityKind.Web, AgentActivityRows.Parse("✓ Searched the web: wind tunnel").Kind);
        Assert.Equal(ActivityKind.Search, AgentActivityRows.Parse("✓ Searched for TODO").Kind);
        Assert.Equal(ActivityKind.List, AgentActivityRows.Parse("✓ Listed src").Kind);
        Assert.Equal(ActivityKind.Check, AgentActivityRows.Parse("✓ Build check passed: dotnet build (4.0s)").Kind);
        Assert.Equal(ActivityKind.Web, AgentActivityRows.Parse("✓ Searching the web for 'x'...").Kind);
        Assert.Equal(ActivityKind.Folded, AgentActivityRows.Parse("⋯ 4 earlier actions").Kind);

        ActivityRow failed = AgentActivityRows.Parse("✗ Ran npm test — exit code 1");
        Assert.True(failed.Failed);
        Assert.Equal("Ran npm test — exit code 1", failed.Text);
        foreach (ActivityKind kind in Enum.GetValues<ActivityKind>())
            Assert.False(string.IsNullOrWhiteSpace(AgentActivityRows.IconPath(kind)));
    }

    [Fact]
    public void AThinkingRowCarriesItsThinkingAcrossLinesAndBack()
    {
        string thinking = "First, look at the folder.\n\nThen write `index.html` with a C:\\path and a ⟫ mark.";
        string line = AgentActivityRows.ThoughtLine(thinking);

        Assert.DoesNotContain("\n", line);
        Assert.DoesNotContain("```", line);
        ActivityRow row = AgentActivityRows.Parse(line);
        Assert.Equal(ActivityKind.Thought, row.Kind);
        Assert.Equal("Thinking process", row.Text);
        Assert.Contains("First, look at the folder.\n\nThen write", row.Detail);
        Assert.Contains("C:\\path", row.Detail);
        Assert.Equal(string.Empty, AgentActivityRows.ThoughtLine("  "));
    }

    [Fact]
    public void AVeryLongThinkKeepsItsEndWhereTheModelDecided()
    {
        string line = AgentActivityRows.ThoughtLine("Options " + new string('x', 20_000) + " Decided: write it.");
        string detail = AgentActivityRows.Parse(line).Detail!;
        Assert.EndsWith("Decided: write it.", detail);
        Assert.True(detail.Length <= AgentActivityRows.MaxThoughtChars + 2);
    }

    [Fact]
    public void TheSummaryCountsEachKindLikeTheReference()
    {
        string[] lines =
        {
            AgentActivityRows.ThoughtLine("a"), "✓ Ran x", AgentActivityRows.ThoughtLine("b"), "✓ Ran y",
            "✓ Read a.cs", "✗ Wrote b.cs — denied",
        };
        Assert.Equal("Thought 2 times, Read 1 file, Edited 1 file, Ran 2 commands, 1 failed", AgentActivityRows.Summary(lines));
        Assert.Equal("Thought 1 time, Ran 1 command", AgentActivityRows.Summary(new[] { AgentActivityRows.ThoughtLine("a"), "✓ Ran x" }));
    }

    [Fact]
    public void TheDoingNowLineFollowsAStreamingReplyInWholeSentences()
    {
        var live = new LiveNarration();
        DateTime t = new(2026, 12, 17, 22, 0, 0, DateTimeKind.Utc);

        live.Append("The user wants a wind tunnel. I'll start by listing the fol");
        Assert.Equal("The user wants a wind tunnel.", live.TryTake(t));

        live.Append("der to see what exists. Then I will write index.html");
        // Too soon after the last change: the line stays calm.
        Assert.Null(live.TryTake(t.AddSeconds(1)));
        string? second = live.TryTake(t.AddSeconds(3));
        Assert.Equal("I'll start by listing the folder to see what exists.", second);

        // Nothing new: nothing to show.
        Assert.Null(live.TryTake(t.AddSeconds(10)));

        live.Reset();
        live.Append("```html\n<div>Some code. More code. </div>");
        Assert.Null(live.TryTake(t.AddSeconds(20)));
    }
    [Fact]
    public void AScreenshotRowKeepsItsPictureOutOfSightAndStillCountsAsAScreenshot()
    {
        string line = AgentActivityRows.WithDetail("✓ Took a screenshot (1.2s)", @"C:\Captures\screenshot_1.png");
        ActivityRow row = AgentActivityRows.Parse(line);

        Assert.Equal(ActivityKind.Screenshot, row.Kind);
        Assert.Equal("Took a screenshot (1.2s)", row.Text);
        Assert.Equal(@"C:\Captures\screenshot_1.png", row.Detail);
        Assert.Equal("Took 1 screenshot", AgentActivityRows.Summary([line]));
        Assert.Equal("✓ Ran npm test", AgentActivityRows.WithDetail("✓ Ran npm test", null));
    }
}
