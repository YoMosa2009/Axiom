using System.Collections.Generic;
using System.IO;
using System.Linq;
using Malx_AI.Agent;
using Xunit;

namespace Malx_AI.Tests
{
    public sealed class BatchedReadTests
    {
        private static OpenRouterToolCall Call(string id, string name, string args) => new(id, name, args);

        [Fact]
        public void SeveralReadsInOneReplyAllRun()
        {
            var batch = CloudAgentModel.SelectBatchedReads(
            [
                Call("a", "read_file", "{\"path\":\"a.cs\"}"),
                Call("b", "read_file", "{\"path\":\"b.cs\"}"),
                Call("c", "search_text", "{\"pattern\":\"Foo\"}")
            ]);

            Assert.Equal(["b", "c"], batch.Select(b => b.Call.Id));
            Assert.Equal("b.cs", batch[0].Parsed.Arg("path"));
            Assert.Equal("search_text", batch[1].Parsed.Tool);
        }

        [Fact]
        public void AReplyWithAnyChangeRunsOnlyItsFirstCall()
        {
            var batch = CloudAgentModel.SelectBatchedReads(
            [
                Call("a", "read_file", "{\"path\":\"a.cs\"}"),
                Call("b", "write_file", "{\"path\":\"a.cs\",\"content\":\"x\"}")
            ]);

            Assert.Empty(batch);
        }

        [Fact]
        public void BatchIsCappedAndStopsAtBrokenArguments()
        {
            var calls = Enumerable.Range(0, 8).Select(i => Call("c" + i, "list_directory", "{\"path\":\"d" + i + "\"}")).ToList();
            Assert.Equal(AgentToolNames.MaxBatchedCalls, CloudAgentModel.SelectBatchedReads(calls).Count);

            var broken = CloudAgentModel.SelectBatchedReads(
            [
                Call("a", "read_file", "{\"path\":\"a\"}"),
                Call("b", "read_file", "{\"path\":"),
                Call("c", "read_file", "{\"path\":\"c\"}")
            ]);
            Assert.Empty(broken);
        }

        [Fact]
        public void ScreenshotsAndCommandsAreNeverBatched()
        {
            Assert.False(AgentToolNames.IsBatchable("take_screenshot"));
            Assert.False(AgentToolNames.IsBatchable("run_command"));
            Assert.True(AgentToolNames.IsBatchable("find_files"));
        }
    }

    public sealed class BrowserChangeDescriptionTests
    {
        private static HeadlessBrowserSession.PageSnapshot Page(string url, string text, params (string Id, string Kind, string Name)[] controls) =>
            new(url, "Title", text, controls.Select(c => new HeadlessBrowserSession.Control(c.Id, c.Kind, c.Name)).ToList(), []);

        [Fact]
        public void SamePageReportsOnlyWhatChanged()
        {
            var before = Page("https://x.test/", "Counter\nCount: 0", ("b1", "click", "Add"), ("b2", "click", "Reset"));
            var after = Page("https://x.test/", "Counter\nCount: 1", ("b1", "click", "Add"), ("b2", "click", "Reset"), ("b3", "click", "Undo"));

            string change = HeadlessBrowserSession.DescribeChange(before, after);

            Assert.Contains("Count: 1", change);
            Assert.DoesNotContain("Counter\n", change);
            Assert.Contains("b3 [click] Undo", change);
            Assert.DoesNotContain("Reset", change);
        }

        [Fact]
        public void NothingChangedSaysSo()
        {
            var page = Page("https://x.test/", "Hello", ("b1", "click", "Go"));
            Assert.StartsWith("Same page, and nothing visible changed", HeadlessBrowserSession.DescribeChange(page, page));
        }

        [Fact]
        public void NewPageIsSummarisedAndCapped()
        {
            var before = Page("https://x.test/", "Home");
            var controls = Enumerable.Range(1, 30).Select(i => ("b" + i, "link", "Link " + i)).ToArray();
            var after = Page("https://x.test/next", new string('a', 5000), controls);

            string change = HeadlessBrowserSession.DescribeChange(before, after, maxNewTextChars: 1000, maxListed: 10);

            Assert.StartsWith("Now on https://x.test/next", change);
            Assert.Contains("[more: read_page]", change);
            Assert.Contains("20 more: inspect", change);
            Assert.True(change.Length < 2000);
        }
    }

    public sealed class CloudToolReliabilityTests
    {
        public CloudToolReliabilityTests() => CloudToolReliability.UseStoragePath(null);

        [Theory]
        [InlineData("ERROR: the arguments for web_search were not valid JSON", CloudToolOutcome.InvalidArguments)]
        [InlineData("ERROR: web_search needs 'query' (a string).", CloudToolOutcome.MissingArgument)]
        [InlineData("ERROR: there is no tool named 'browse'.", CloudToolOutcome.UnknownTool)]
        [InlineData("Tool execution failed: timeout", CloudToolOutcome.Failed)]
        [InlineData("Result: 42", CloudToolOutcome.Ok)]
        public void OutcomesAreReadFromTheToolResult(string result, CloudToolOutcome expected)
        {
            Assert.Equal(expected, CloudToolReliability.Classify(result));
        }

        [Fact]
        public void AModelThatKeepsBreakingAToolGetsAReminder()
        {
            for (int i = 0; i < 3; i++)
                CloudToolReliability.Record("vendor/model-a", "web_search", CloudToolOutcome.InvalidArguments);
            CloudToolReliability.Record("vendor/model-a", "web_search", CloudToolOutcome.Ok);

            string hints = CloudToolReliability.BuildHints("vendor/model-a", ["web_search"]);

            Assert.Contains("web_search: 75%", hints);
            Assert.Contains("one complete JSON object", hints);
            Assert.Equal(string.Empty, CloudToolReliability.BuildHints("vendor/model-b", ["web_search"]));
        }

        [Fact]
        public void FailuresTheToolReportsAreNotTheModelsHabit()
        {
            for (int i = 0; i < 6; i++)
                CloudToolReliability.Record("vendor/model-c", "web_search", CloudToolOutcome.Failed);

            Assert.Equal(string.Empty, CloudToolReliability.BuildHints("vendor/model-c", ["web_search"]));
        }

        [Fact]
        public void ToolsNotOfferedThisTurnAreNotMentioned()
        {
            for (int i = 0; i < 5; i++)
                CloudToolReliability.Record("vendor/model-d", "run_java", CloudToolOutcome.MissingArgument);

            Assert.Equal(string.Empty, CloudToolReliability.BuildHints("vendor/model-d", ["web_search"]));
            Assert.Contains("fill in every required argument", CloudToolReliability.BuildHints("vendor/model-d", ["run_java"]));
        }

        [Fact]
        public void RecordSurvivesARestart()
        {
            string path = Path.Combine(Path.GetTempPath(), "axiom-ctr-" + System.Guid.NewGuid().ToString("N") + ".json");
            try
            {
                CloudToolReliability.UseStoragePath(path);
                CloudToolReliability.Record("vendor/model-e", "calculate", CloudToolOutcome.Ok);
                CloudToolReliability.UseStoragePath(path);
                Assert.Equal(1, CloudToolReliability.Get("vendor/model-e", "calculate")?.Calls);
            }
            finally
            {
                CloudToolReliability.UseStoragePath(null);
                File.Delete(path);
            }
        }
    }

    public sealed class ConstraintLedgerTests
    {
        [Fact]
        public void StandingRulesAreKeptAndQuestionsAreNot()
        {
            List<string> rules = ConstraintLedger.Extract(
                "Write me a poem about rain. Don't use any rhymes. Can you make it short? Always answer in British English.");

            Assert.Equal(["Don't use any rhymes.", "Always answer in British English."], rules);
        }

        [Fact]
        public void ALaterRuleOnTheSameSubjectReplacesTheEarlierOne()
        {
            List<string> ledger = ConstraintLedger.Build(
            [
                "Never use tables.",
                "Keep answers under 200 words.",
                "Actually, only use tables."
            ]);

            Assert.Equal(["Keep answers under 200 words.", "Actually, only use tables."], ledger);
        }

        [Fact]
        public void CodeBlocksAreNotReadAsRules()
        {
            Assert.Empty(ConstraintLedger.Extract("Fix this:\n```\n// always keep this comment\nint x = 1;\n```"));
        }

        [Fact]
        public void OldestRulesGoFirstWhenOverBudget()
        {
            var messages = Enumerable.Range(1, 40).Select(i => $"Always mention topic{i} with care and detail please.").ToList();
            List<string> ledger = ConstraintLedger.Build(messages, maxChars: 400);

            Assert.Contains("topic40", ledger[^1]);
            Assert.DoesNotContain(ledger, r => r.Contains("topic1 "));
            Assert.True(string.Join("", ledger).Length <= 400);
        }

        [Fact]
        public void NoRulesMeansNoBlock()
        {
            Assert.Equal(string.Empty, ConstraintLedger.BuildBlock(["hello", "what is 2+2?"]));
            Assert.StartsWith("[USER'S STANDING INSTRUCTIONS]", ConstraintLedger.BuildBlock(["Never use emoji."]));
        }
    }

    public sealed class ConnectorToolCatalogTests
    {
        private static ConnectorToolCatalog.Tool Tool(string name, string description, string group, string parameters = "{}") =>
            new(name, description, parameters, group);

        private static readonly List<ConnectorToolCatalog.Tool> Tools =
        [
            Tool("gmail_search", "Search the user's Gmail messages.", "Gmail", "{\"query\":{\"type\":\"string\"}}"),
            Tool("gmail_create_draft", "Create an email draft in Gmail.", "Gmail"),
            Tool("github_create_issue", "Open a new issue in a GitHub repository.", "GitHub"),
            Tool("todoist_add_task", "Add a task to Todoist.", "Todoist"),
            Tool("drive_search_files", "Find files in Google Drive by name or content.", "Google Drive")
        ];

        [Fact]
        public void SearchFindsTheRightTool()
        {
            Assert.Equal("github_create_issue", ConnectorToolCatalog.Search(Tools, "open a github issue")[0].Tool.Name);
            Assert.Equal("gmail_create_draft", ConnectorToolCatalog.Search(Tools, "draft an email")[0].Tool.Name);
            Assert.Equal("drive_search_files", ConnectorToolCatalog.Search(Tools, "find my files in drive")[0].Tool.Name);
            Assert.Empty(ConnectorToolCatalog.Search(Tools, "weather tomorrow"));
        }

        [Fact]
        public void SmallSetsStayInlineAndLargeOnesAreDeferred()
        {
            Assert.False(ConnectorToolCatalog.ShouldDefer(Tools, 131_072));

            var many = Enumerable.Range(0, 70).Select(i => Tool("t" + i, "d", "G")).ToList();
            Assert.True(ConnectorToolCatalog.ShouldDefer(many, 1_000_000));

            var big = Enumerable.Range(0, 20).Select(i => Tool("t" + i, new string('x', 600), "G", new string('y', 600))).ToList();
            Assert.False(ConnectorToolCatalog.ShouldDefer(big, 131_072));
            Assert.True(ConnectorToolCatalog.ShouldDefer(big, 32_768));
        }

        [Fact]
        public void CatalogIsGroupedAndInAFixedOrder()
        {
            var shuffled = Tools.AsEnumerable().Reverse().ToList();
            Assert.Equal(ConnectorToolCatalog.BuildCatalog(Tools), ConnectorToolCatalog.BuildCatalog(shuffled));
            Assert.Contains("- Gmail: gmail_create_draft, gmail_search", ConnectorToolCatalog.BuildCatalog(Tools));
        }

        [Fact]
        public void SearchResultCarriesTheSchema()
        {
            string result = ConnectorToolCatalog.FormatSearchResult(ConnectorToolCatalog.Search(Tools, "gmail search"), "gmail search");
            Assert.Contains("name: gmail_search", result);
            Assert.Contains("\"query\"", result);
        }
    }

    public sealed class ArtifactPreflightTests
    {
        [Fact]
        public void HealthyPageHasNoProblems()
        {
            Assert.Empty(ArtifactPreflight.Check("<!DOCTYPE html><html><head><style>p{}</style></head><body><p>Hi</p><script>1</script></body></html>", isSvg: false));
        }

        [Fact]
        public void CutOffPageIsCaught()
        {
            List<string> problems = ArtifactPreflight.Check("<html><body><script>let x = 1;", isSvg: false);
            Assert.Contains(problems, p => p.Contains("cut off"));
            Assert.Contains(problems, p => p.Contains("<script>"));
        }

        [Fact]
        public void PlaceholdersAreCaught()
        {
            Assert.Contains(ArtifactPreflight.Check("<html><body><script>// ... rest of the code\n</script></body></html>", false),
                p => p.Contains("placeholder"));
        }

        [Fact]
        public void BrokenSvgIsCaught()
        {
            Assert.Contains(ArtifactPreflight.Check("<svg viewBox=\"0 0 10 10\"><rect width=10></svg>", isSvg: true), p => p.Contains("not well-formed"));
            Assert.Contains(ArtifactPreflight.Check("<svg width=\"10\"><rect width=\"10\"/></svg>", isSvg: true), p => p.Contains("viewBox"));
            Assert.Empty(ArtifactPreflight.Check("<svg viewBox=\"0 0 10 10\"><rect width=\"10\"/></svg>", isSvg: true));
        }

        [Fact]
        public void ProbeGoesBeforeThePagesOwnScripts()
        {
            string injected = ArtifactPreflight.InjectProbe("<html><head><script>boom()</script></head><body></body></html>");
            Assert.True(injected.IndexOf("__axiomErrors") < injected.IndexOf("boom()"));
            Assert.Equal(injected, ArtifactPreflight.InjectProbe(injected));
            Assert.StartsWith("<script>", ArtifactPreflight.InjectProbe("<div>no head</div>"));
        }

        [Fact]
        public void ProbeResultBecomesProblems()
        {
            string json = System.Text.Json.JsonSerializer.Serialize(
                "{\"errors\":[\"ReferenceError: chart is not defined (line 12)\"],\"overflowX\":true,\"width\":1900,\"viewport\":800,\"empty\":false}");
            List<string> problems = ArtifactPreflight.ParseProbe(json);

            Assert.Equal(2, problems.Count);
            Assert.Contains("ReferenceError", problems[0]);
            Assert.Contains("1900px", problems[1]);
            Assert.Empty(ArtifactPreflight.ParseProbe("\"{\\\"errors\\\":[],\\\"overflowX\\\":false,\\\"empty\\\":false}\""));
            Assert.Empty(ArtifactPreflight.ParseProbe("null"));
        }

        [Fact]
        public void AFixMustBeBetterAndComplete()
        {
            string broken = "<html><body><p>" + new string('x', 400) + "</p><script>let a=1;";
            List<string> before = ArtifactPreflight.Check(broken, false);

            Assert.True(ArtifactPreflight.IsImprovement(before, broken, broken + "</script></body></html>", false, out _));
            Assert.False(ArtifactPreflight.IsImprovement(before, broken, "<html><body>short</body></html>", false, out _));
            Assert.False(ArtifactPreflight.IsImprovement(before, broken, broken, false, out _));
            Assert.False(ArtifactPreflight.IsImprovement(before, broken, null, false, out _));
        }
    }
}

namespace Malx_AI.Tests
{
    public sealed class ToolProgramTests
    {
        private static readonly string[] Allowed = ["calculate", "web_search"];

        [Fact]
        public void StepsRunInOrderAndCanUseEarlierResults()
        {
            Assert.True(ToolProgram.TryParse(
                "{\"steps\":[{\"tool\":\"web_search\",\"arguments\":{\"query\":\"tallest building\"}},{\"tool\":\"calculate\",\"arguments\":{\"expression\":\"{{step1.line1}} * 2\"}}]}",
                Allowed, out var steps, out _));

            var seen = new System.Collections.Generic.List<string>();
            var (text, ran, ok) = ToolProgram.RunAsync(steps, step =>
            {
                seen.Add(step.Tool + " " + step.ArgumentsJson);
                return System.Threading.Tasks.Task.FromResult(new ToolProgram.StepResult(true, step.Tool == "web_search" ? "828\nBurj Khalifa" : "1656"));
            }).GetAwaiter().GetResult();

            Assert.True(ok);
            Assert.Equal(2, ran);
            Assert.Contains("\"828 * 2\"", seen[1]);
            Assert.Contains("### Step 2: calculate", text);
        }

        [Fact]
        public void StopsAtTheFirstFailureAndSaysWhatDidNotRun()
        {
            ToolProgram.TryParse("{\"steps\":[{\"tool\":\"calculate\",\"arguments\":{}},{\"tool\":\"calculate\",\"arguments\":{}},{\"tool\":\"calculate\",\"arguments\":{}}]}",
                Allowed, out var steps, out _);
            int calls = 0;
            var (text, ran, ok) = ToolProgram.RunAsync(steps, _ =>
                System.Threading.Tasks.Task.FromResult(new ToolProgram.StepResult(++calls != 2, "r" + calls))).GetAwaiter().GetResult();

            Assert.False(ok);
            Assert.Equal(2, ran);
            Assert.Equal(2, calls);
            Assert.Contains("Steps 3-3 did not run", text);
            Assert.Contains("r1", text);
        }

        [Theory]
        [InlineData("{\"steps\":[{\"tool\":\"gmail_send\",\"arguments\":{}}]}", "cannot run")]
        [InlineData("{\"steps\":[{\"tool\":\"run_tool_steps\",\"arguments\":{}}]}", "itself")]
        [InlineData("{\"steps\":[]}", "non-empty")]
        [InlineData("{\"steps\":[{\"tool\":", "not valid JSON")]
        public void BadProgramsAreRefusedWithAReason(string json, string expected)
        {
            Assert.False(ToolProgram.TryParse(json, Allowed, out _, out string error));
            Assert.Contains(expected, error);
        }

        [Fact]
        public void StepsSentAsAStringAndTooManyStepsAreHandled()
        {
            Assert.True(ToolProgram.TryParse("{\"steps\":\"[{\\\"tool\\\":\\\"calculate\\\",\\\"arguments\\\":{\\\"expression\\\":\\\"1+1\\\"}}]\"}", Allowed, out var steps, out _));
            Assert.Single(steps);

            string many = "{\"steps\":[" + string.Join(",", System.Linq.Enumerable.Repeat("{\"tool\":\"calculate\",\"arguments\":{}}", ToolProgram.MaxSteps + 1)) + "]}";
            Assert.False(ToolProgram.TryParse(many, Allowed, out _, out string error));
            Assert.Contains("at most", error);
            Assert.Equal(1, ToolProgram.CountSteps("{\"steps\":[{\"tool\":\"web_search\",\"arguments\":{}},{\"tool\":\"calculate\",\"arguments\":{}}]}", "web_search", Allowed));
        }

        [Fact]
        public void TheAgentOffersItForReadsOnly()
        {
            Assert.Contains(Malx_AI.Agent.AgentToolNames.RunToolSteps, Malx_AI.Agent.AgentToolNames.All);
            Assert.True(Malx_AI.Agent.AgentToolNames.IsReadOnly(Malx_AI.Agent.AgentToolNames.RunToolSteps));
            var schema = Malx_AI.Agent.AgentToolSchemas.All().Single(t => t.Name == ToolProgram.ToolName).ParametersSchema.ToJsonString();
            Assert.Contains("read_file", schema);
            Assert.DoesNotContain("write_file", schema);
            Assert.DoesNotContain("run_command", schema);
        }
    }

    public sealed class CouncilHandoffTests
    {
        [Fact]
        public void ShortReportsPassWhole()
        {
            Assert.Equal("plan", CouncilHandoff.CapReport("plan"));
        }

        [Fact]
        public void LongReportsKeepBothEnds()
        {
            string report = "STEPS-FIRST" + new string('x', 20_000) + "VERDICT-LAST";
            string capped = CouncilHandoff.CapReport(report);

            Assert.StartsWith("STEPS-FIRST", capped);
            Assert.EndsWith("VERDICT-LAST", capped);
            Assert.Contains("left out", capped);
            Assert.True(capped.Length < CouncilHandoff.MaxReportChars);
        }

        [Fact]
        public void ExactWordsOnlyWhenTheGoalIsNotAlreadyThem()
        {
            Assert.Equal(string.Empty, CouncilHandoff.ExactWords("Build a  todo app", "Build a todo app"));
            string words = CouncilHandoff.ExactWords("Build a todo app with dark mode and keyboard shortcuts", "Build a todo app with dark...");
            Assert.Contains("<<<\nBuild a todo app with dark mode and keyboard shortcuts\n>>>", words);
        }

        [Fact]
        public void DoneWhenNamesTheChecks()
        {
            Assert.Contains("A1-A3", CouncilHandoff.DoneWhen(3, "x"));
            Assert.DoesNotContain("A1", CouncilHandoff.DoneWhen(0, "x"));
        }
    }

    public sealed class TurnToolNoticeTests
    {
        [Fact]
        public void NoticeListsWhatThisMessageCannotUse()
        {
            Assert.Equal(string.Empty, NormalChatToolHarness.BuildTurnToolNotice(new System.Collections.Generic.Dictionary<string, string>()));
            string notice = NormalChatToolHarness.BuildTurnToolNotice(new System.Collections.Generic.Dictionary<string, string>
            {
                ["web_search"] = "Web Search is off",
                ["run_java"] = "canvas only"
            });
            Assert.StartsWith("[TOOLS FOR THIS MESSAGE]", notice);
            Assert.True(notice.IndexOf("run_java") < notice.IndexOf("web_search"));
            Assert.Contains("is not available for this message (Web Search is off)", NormalChatToolHarness.ToolOffThisTurnResult("web_search", "Web Search is off"));
        }
    }
}
