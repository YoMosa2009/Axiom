using System;
using System.IO;
using Malx_AI.Agent;
using Xunit;

namespace Malx_AI.Tests
{
    /// <summary>
    /// A Workplace chat scoped to one folder must still let the agent read files the user attached
    /// or named from anywhere else, without letting it change them.
    /// </summary>
    public sealed class AttachedFileScopeTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "axiom-scope-" + Guid.NewGuid().ToString("N"));
        private readonly string _project;
        private readonly string _elsewhere;

        public AttachedFileScopeTests()
        {
            _project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
            _elsewhere = Directory.CreateDirectory(Path.Combine(_root, "other drive", "My Docs")).FullName;
            File.WriteAllText(Path.Combine(_elsewhere, "budget 2026.csv"), "a,b");
            File.WriteAllText(Path.Combine(_elsewhere, "notes.txt"), "x");
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        [Fact]
        public void AnAttachedFileElsewhereIsReadableButNotWritable()
        {
            string file = Path.Combine(_elsewhere, "budget 2026.csv");
            AgentScope scope = AgentScope.Folder(_project) with { ReadableAttachments = new[] { file } };
            Assert.True(scope.AllowsRead(file));
            Assert.False(scope.Allows(file));
            Assert.False(scope.AllowsRead(Path.Combine(_elsewhere, "notes.txt")));
        }

        [Fact]
        public void ANamedFolderOpensWhatIsInsideIt()
        {
            AgentScope scope = AgentScope.Folder(_project) with { ReadableAttachments = new[] { _elsewhere } };
            Assert.True(scope.AllowsRead(Path.Combine(_elsewhere, "notes.txt")));
            Assert.True(scope.AllowsRead(_elsewhere));
            Assert.False(scope.AllowsRead(Path.Combine(_root, "other drive")));
        }

        [Fact]
        public void PathsTheUserTypedAreFoundEvenWithSpaces()
        {
            string file = Path.Combine(_elsewhere, "budget 2026.csv");
            var named = AgentScope.PathsNamedIn($"Summarise {file} and compare it with \"{Path.Combine(_elsewhere, "notes.txt")}\". Also C:\\does\\not\\exist.txt");
            Assert.Contains(file, named, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(Path.Combine(_elsewhere, "notes.txt"), named, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(2, named.Count);
        }

        [Fact]
        public void ACommandMayReadAnAttachedFileButNotDeleteIt()
        {
            string file = Path.Combine(_elsewhere, "notes.txt");
            AgentScope scope = AgentScope.Folder(_project) with { ReadableAttachments = new[] { file } };
            Assert.False(CommandSafetyReviewer.ReferencesPathOutsideScope($"python -c \"print(open(r'{file}').read())\"", _project, out _, scope.AllowsRead));
            Assert.True(CommandSafetyReviewer.ReferencesPathOutsideScope($"Remove-Item '{file}'", _project, out _, scope.AllowsRead));
            Assert.True(CommandSafetyReviewer.ReferencesPathOutsideScope($"type \"{Path.Combine(_elsewhere, "budget 2026.csv")}\"", _project, out _, scope.AllowsRead));
            Assert.True(CommandSafetyReviewer.ReferencesPathOutsideScope($"python -c \"open(r'{file}', 'w').write('x')\"", _project, out _, scope.AllowsRead));
        }

        [Fact]
        public void TheModelIsToldItMayReadTheFilesTheUserGaveIt()
        {
            string file = Path.Combine(_elsewhere, "budget 2026.csv");
            AgentScope scope = AgentScope.Folder(_project) with { ReadableAttachments = new[] { file } };
            string prompt = AgentPromptBuilder.Build(AgentTier.Full, scope, AgentApprovalMode.Auto);
            Assert.Contains("you MAY read them", prompt);
            Assert.Contains(file, prompt);
            Assert.DoesNotContain("you MAY read them", AgentPromptBuilder.Build(AgentTier.Full, AgentScope.Folder(_project), AgentApprovalMode.Auto));
        }

        [Fact]
        public void ThePermissionCheckLetsACommandReadAnAttachedFile()
        {
            string file = Path.Combine(_elsewhere, "budget 2026.csv");
            AgentScope scope = AgentScope.Folder(_project) with { ReadableAttachments = new[] { file } };
            var read = new AgentToolCall(AgentToolNames.RunCommand, new System.Collections.Generic.Dictionary<string, string> { ["command"] = $"Get-Content -Path '{file}' -Encoding UTF8" });
            Assert.NotEqual(AgentPermission.Deny, CommandSafetyReviewer.Evaluate(read, scope, CommandReviewMode.AutoReview).Permission);
            var delete = new AgentToolCall(AgentToolNames.RunCommand, new System.Collections.Generic.Dictionary<string, string> { ["command"] = $"Remove-Item -Path '{file}'" });
            Assert.Equal(AgentPermission.Deny, CommandSafetyReviewer.Evaluate(delete, scope, CommandReviewMode.AutoReview).Permission);
        }
    }
}
