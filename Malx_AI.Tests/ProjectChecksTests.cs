using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Malx_AI.Agent;
using Xunit;

namespace Malx_AI.Tests
{
    public sealed class ProjectChecksTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "axiom-checks-" + Guid.NewGuid().ToString("N"));

        public ProjectChecksTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); }
            catch { }
        }

        private void Touch(string name, string text = "")
        {
            string path = Path.Combine(_root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        [Fact]
        public void ASolutionIsBuiltWithDotnet()
        {
            Touch("App.csproj");
            Touch("App.sln");
            ProjectCheckCommand? check = ProjectChecks.Detect(_root);
            Assert.NotNull(check);
            Assert.Equal(ProjectCheckKind.DotNet, check!.Kind);
            Assert.Contains("App.sln", check.Display);
            Assert.True(check.Covers([Path.Combine(_root, "Program.cs")]));
            Assert.False(check.Covers([Path.Combine(_root, "notes.md")]));
        }

        [Fact]
        public void ATypecheckScriptWinsOverTsconfig()
        {
            Touch("package.json", "{ \"scripts\": { \"typecheck\": \"tsc --noEmit\" } }");
            Touch("tsconfig.json", "{}");
            Assert.Equal("npm run typecheck", ProjectChecks.Detect(_root)!.Display);
        }

        [Fact]
        public void TsconfigAloneUsesTsc()
        {
            Touch("package.json", "{ \"name\": \"x\" }");
            Touch("tsconfig.json", "{}");
            Assert.Equal("tsc --noEmit", ProjectChecks.Detect(_root)!.Display);
        }

        [Fact]
        public void APlainFolderHasNoCheck()
        {
            Touch("index.html");
            Assert.Null(ProjectChecks.Detect(_root));
        }

        [Fact]
        public void CargoGoAndRuffAreFound()
        {
            Touch("Cargo.toml");
            Assert.Equal(ProjectCheckKind.Cargo, ProjectChecks.Detect(_root)!.Kind);
            File.Delete(Path.Combine(_root, "Cargo.toml"));
            Touch("go.mod");
            Assert.Equal(ProjectCheckKind.Go, ProjectChecks.Detect(_root)!.Kind);
            File.Delete(Path.Combine(_root, "go.mod"));
            Touch("pyproject.toml", "[tool.ruff]\nline-length = 100");
            Assert.Equal(ProjectCheckKind.Ruff, ProjectChecks.Detect(_root)!.Kind);
        }

        [Fact]
        public void MsBuildErrorsAreReadOnceWithoutWarnings()
        {
            string output = @"C:\p\Program.cs(12,9): error CS0103: The name 'x' does not exist in the current context [C:\p\App.csproj]
C:\p\Program.cs(12,9): error CS0103: The name 'x' does not exist in the current context [C:\p\App.csproj]
C:\p\Util.cs(3,1): warning CS0168: The variable 'e' is declared but never used [C:\p\App.csproj]";
            IReadOnlyList<ProjectCheckError> errors = ProjectChecks.ParseErrors(ProjectCheckKind.DotNet, output, @"C:\p");
            ProjectCheckError error = Assert.Single(errors);
            Assert.Equal(12, error.Line);
            Assert.StartsWith("CS0103:", error.Message);
        }

        [Fact]
        public void TscCargoGoAndRuffErrorsAreRead()
        {
            Assert.Single(ProjectChecks.ParseErrors(ProjectCheckKind.TypeScript, "src/a.ts(4,7): error TS2322: Type 'string' is not assignable to type 'number'.", _root));
            Assert.Single(ProjectChecks.ParseErrors(ProjectCheckKind.Cargo, "src/main.rs:10:5: error[E0425]: cannot find value `y` in this scope\nsrc/main.rs:2:1: warning: unused import", _root));
            Assert.Single(ProjectChecks.ParseErrors(ProjectCheckKind.Go, "# example.com/app\n./main.go:7:2: undefined: fmtt", _root));
            Assert.Single(ProjectChecks.ParseErrors(ProjectCheckKind.Ruff, "app.py:3:1: F821 Undefined name `foo`", _root));
        }

        [Fact]
        public void TheModelSeesItsOwnFilesFirstWithCaps()
        {
            var command = new ProjectCheckCommand("dotnet build App.sln", ProjectCheckKind.DotNet, "dotnet", [], _root, [".cs"]);
            string mine = Path.Combine(_root, "Mine.cs");
            var errors = new List<ProjectCheckError>();
            for (int i = 0; i < 30; i++)
                errors.Add(new ProjectCheckError(mine, i + 1, $"CS0001: problem {i}"));
            errors.Add(new ProjectCheckError(Path.Combine(_root, "Aaa.cs"), 1, "CS0002: older problem"));
            var result = new ProjectCheckResult(command, ProjectCheckOutcome.Failed, errors, TimeSpan.FromSeconds(3));

            string text = ProjectChecks.FormatForModel(result, [mine], 1);
            Assert.True(text.IndexOf("Mine.cs", StringComparison.Ordinal) < text.IndexOf("Aaa.cs", StringComparison.Ordinal));
            Assert.Contains("(you changed this file)", text);
            Assert.Contains("and 10 more in this file", text);
            Assert.Contains("already there before your work", text);
            Assert.Contains("check 1 of 3", text);
        }

        [Fact]
        public void AMissingToolMeansTheCheckCouldNotRun()
        {
            var command = new ProjectCheckCommand("nope", ProjectCheckKind.Go, "axiom-no-such-tool-" + Guid.NewGuid().ToString("N"), [], _root, [".go"]);
            ProjectCheckResult result = ProjectChecks.RunAsync(command, TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(ProjectCheckOutcome.Unavailable, result.Outcome);
            Assert.Contains("could not run", ProjectChecks.Describe(result));
        }

        [Fact]
        public async Task ARunWithBuildErrorsIsSentBackUntilTheyAreFixed()
        {
            string folder = Path.Combine(_root, "run");
            Directory.CreateDirectory(folder);
            var command = new ProjectCheckCommand("fake build", ProjectCheckKind.DotNet, "x", [], folder, [".cs"]);
            int checks = 0;
            var model = new ScriptedAgentModel(
                AgentModelReply.Tool(new AgentToolCall(AgentToolNames.WriteFile, new Dictionary<string, string> { ["path"] = "A.cs", ["content"] = "class A { int x = y; }" })),
                AgentModelReply.Answer("Done."),
                AgentModelReply.Tool(new AgentToolCall(AgentToolNames.WriteFile, new Dictionary<string, string> { ["path"] = "A.cs", ["content"] = "class A { int x = 1; }" })),
                AgentModelReply.Answer("Fixed and done."));
            var session = new AgentSession(AgentScope.Folder(folder), 20);
            var seen = new List<ProjectCheckResult>();
            session.ProjectChecked = seen.Add;
            AgentRunResult result = await session.RunAsync("make A", AgentApprovalMode.Auto, model,
                (_, _, _) => Task.FromResult(AgentApprovalOutcome.Approve), _ => { }, CancellationToken.None,
                policy: AgentTurnPolicy.Default with
                {
                    ProjectCheck = (changed, _) =>
                    {
                        checks++;
                        bool broken = File.ReadAllText(Path.Combine(folder, "A.cs")).Contains("= y");
                        return Task.FromResult<ProjectCheckResult?>(new ProjectCheckResult(command,
                            broken ? ProjectCheckOutcome.Failed : ProjectCheckOutcome.Passed,
                            broken ? [new ProjectCheckError(Path.Combine(folder, "A.cs"), 1, "CS0103: The name 'y' does not exist")] : [],
                            TimeSpan.FromSeconds(1)));
                    }
                });

            Assert.Equal("Fixed and done.", result.FinalMessage);
            Assert.Equal(2, checks);
            Assert.Equal(ProjectCheckOutcome.Failed, seen[0].Outcome);
            Assert.Equal(ProjectCheckOutcome.Passed, seen[1].Outcome);
            Assert.Contains(model.SeenHistories.Last(), e => e.Observation.Contains("CS0103", StringComparison.Ordinal));
        }
    }
}
