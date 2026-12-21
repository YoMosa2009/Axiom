using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Malx_AI.Tests;

public sealed class NormalChatToolHarnessTests
{
    [Theory]
    [InlineData("create a SVG bar graph of the top 5 AI models", true)]
    [InlineData("make me a PDF report about solar panels", true)]
    [InlineData("read my resume and show the changes in the @ProjectCanvas", true)]
    [InlineData("show the changes in the project canvas", true)]
    [InlineData("build a landing page for my bakery", true)]
    [InlineData("design a flowchart for our onboarding", true)]
    [InlineData("what is a pie chart?", false)]
    [InlineData("explain how to make a good diagram", false)]
    [InlineData("hello there", false)]
    [InlineData("how many people live in Seattle", false)]
    public void CanvasRequestsAreDetectedWithoutTheMentionHandle(string message, bool expected)
        => Assert.Equal(expected, NormalChatToolHarness.LooksLikeCanvasRequest(message));

    [Theory]
    [InlineData("Clicking the 'Next' button doesnt seem to work, fix it.", true)]
    [InlineData("its the thing you made in the project canvas", true)]
    [InlineData("make it darker", true)]
    [InlineData("what's the capital of France?", false)]
    public void CanvasFollowUpsAreRecognized(string message, bool expected)
        => Assert.Equal(expected, NormalChatToolHarness.LooksLikeCanvasFollowUp(message));

    [Theory]
    [InlineData("github_create_gist", true)]
    [InlineData("gmail_send", true)]
    [InlineData("todoist_add_task", true)]
    [InlineData("todoist_delete_task", true)]
    [InlineData("github_list_repos", false)]
    [InlineData("github_whoami", false)]
    [InlineData("google_drive_search", false)]
    [InlineData("gmail_create_draft", false)]
    [InlineData("github_get_file", false)]
    public void ConnectorToolsThatChangeThingsNeedConfirmation(string tool, bool expected)
        => Assert.Equal(expected, NormalChatToolHarness.IsMutatingConnectorTool(tool));

    [Fact]
    public void GistsArePrivateUnlessTheUserSaysPublic()
    {
        string forced = NormalChatToolHarness.EnforcePrivateByDefault("github_create_gist",
            """{"description":"resume","public":"true","files":{}}""", "show my resume in the canvas");
        Assert.False(JsonNode.Parse(forced)!["public"]!.GetValue<bool>());

        string added = NormalChatToolHarness.EnforcePrivateByDefault("github_create_gist", """{"description":"x"}""", "save this");
        Assert.False(JsonNode.Parse(added)!["public"]!.GetValue<bool>());

        string kept = NormalChatToolHarness.EnforcePrivateByDefault("github_create_gist",
            """{"public":true}""", "post this as a public gist");
        Assert.True(JsonNode.Parse(kept)!["public"]!.GetValue<bool>());

        string repo = NormalChatToolHarness.EnforcePrivateByDefault("github_create_repo",
            """{"name":"x","visibility":"public"}""", "make a repo");
        Assert.Equal("private", JsonNode.Parse(repo)!["visibility"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"query":"axiom"}""", """{"query":"axiom"}""")]
    [InlineData("""{"arguments":{"query":"axiom"}}""", """{"query":"axiom"}""")]
    [InlineData("""{"input":"{\"query\":\"axiom\"}"}""", """{"query":"axiom"}""")]
    [InlineData("\"{\\\"query\\\":\\\"axiom\\\"}\"", """{"query":"axiom"}""")]
    [InlineData("", "{}")]
    public void ArgumentShapeMistakesAreUnwrapped(string raw, string expected)
        => Assert.Equal(expected, NormalChatToolHarness.NormalizeArgumentsJson(raw));

    [Fact]
    public void StringArgumentsAcceptNumbersAndSingleItemArrays()
    {
        using var doc = JsonDocument.Parse("""{"expression":42,"query":["axiom harness"],"empty":"  ","flag":true}""");
        Assert.True(NormalChatToolHarness.TryReadStringArgument(doc.RootElement, "expression", out string expression));
        Assert.Equal("42", expression);
        Assert.True(NormalChatToolHarness.TryReadStringArgument(doc.RootElement, "query", out string query));
        Assert.Equal("axiom harness", query);
        Assert.True(NormalChatToolHarness.TryReadStringArgument(doc.RootElement, "flag", out string flag));
        Assert.Equal("true", flag);
        Assert.False(NormalChatToolHarness.TryReadStringArgument(doc.RootElement, "empty", out _));
        Assert.False(NormalChatToolHarness.TryReadStringArgument(doc.RootElement, "missing", out _));
    }

    [Fact]
    public void ToolErrorsTellTheModelWhatToDoNext()
    {
        string unknown = NormalChatToolHarness.UnknownToolError("search_web", ["web_search", "calculate", "web_search"]);
        Assert.Contains("web_search, calculate", unknown);
        Assert.StartsWith("ERROR:", NormalChatToolHarness.MissingArgumentError("web_search", "query"));
        Assert.Contains("'query'", NormalChatToolHarness.MissingArgumentError("web_search", "query"));
        Assert.StartsWith("Refused:", NormalChatToolHarness.DeclinedToolResult);
    }

    [Fact]
    public void HistoryBudgetScalesWithTheContextWindow()
    {
        Assert.Equal(6_000, NormalChatToolHarness.ComputeHistoryTokenBudget(0));
        Assert.Equal(6_000, NormalChatToolHarness.ComputeHistoryTokenBudget(8_192));
        Assert.Equal(32_768, NormalChatToolHarness.ComputeHistoryTokenBudget(131_072));
        Assert.Equal(160_000, NormalChatToolHarness.ComputeHistoryTokenBudget(1_048_576));
    }

    [Fact]
    public void CanvasSizeHintNamesTheRealPaneSize()
    {
        string hint = NormalChatToolHarness.BuildCanvasSizeHint(612.4, 780, 1400);
        Assert.Contains("612px wide", hint);
        Assert.Contains("780px tall", hint);
        Assert.Contains("1400px", hint);
        Assert.Equal(string.Empty, NormalChatToolHarness.BuildCanvasSizeHint(0, 0, 0));
    }

    [Fact]
    public void ConfirmationSummaryIsShortAndReadable()
    {
        string summary = NormalChatToolHarness.DescribeToolCallForConfirmation("github_create_gist",
            """{"description":"My resume","public":false,"content":"line1\nline2"}""");
        Assert.StartsWith("github_create_gist", summary);
        Assert.Contains("description: My resume", summary);
        Assert.DoesNotContain("\nline2", summary);
    }
}

public sealed class ComputerUsePlannerRefusalTests
{
    [Theory]
    [InlineData("finish the assignment on my screen", true)]
    [InlineData("fill in this form", true)]
    [InlineData("open paint and draw a stickman", false)]
    public void ScreenReferencesSendTheScreenshotToThePlanner(string request, bool expected)
        => Assert.Equal(expected, Malx_AI.ComputerUse.ComputerUsePlanning.RefersToScreen(request));
}
