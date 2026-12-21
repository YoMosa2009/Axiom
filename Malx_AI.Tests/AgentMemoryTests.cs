using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Malx_AI.Agent;
using Xunit;

namespace Malx_AI.Tests
{
    public sealed class AgentMemoryTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "axiom-memory-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); }
            catch { }
        }

        [Fact]
        public void TheIndexHoldsOnlyShortPointersAndTopicsHoldTheContent()
        {
            var store = AgentMemoryStore.ForProject(_root, @"C:\Code\My App");
            store.Save("Build steps", "How to build and test this repo", "Run `dotnet build App.sln`, then `dotnet test`. The UI tests need the app closed first.");
            store.Save("User prefers tabs", "", "The user wants tabs, not spaces, in every file.");

            string index = File.ReadAllText(Path.Combine(store.Folder, AgentMemoryStore.IndexFile));
            Assert.Contains("- [Build steps](build-steps.md) — How to build and test this repo", index);
            Assert.DoesNotContain("dotnet test", index);
            Assert.All(index.Split('\n').Where(l => l.StartsWith("- ")), l => Assert.True(l.Length <= AgentMemoryStore.MaxIndexLineChars));
            Assert.Contains("dotnet test", store.Read("build steps"));
            Assert.Contains("build-steps", store.IndexForPrompt());
            Assert.StartsWith("My-App-", Path.GetFileName(store.Folder));
        }

        [Fact]
        public void SavingTheSameNameUpdatesInsteadOfDuplicating()
        {
            var store = new AgentMemoryStore(_root);
            store.Save("Ports", "dev server port", "3000");
            string result = store.Save("ports", "dev server port", "5173 since the Vite move");
            Assert.StartsWith("Updated", result);
            Assert.Single(store.Entries());
            Assert.Contains("5173", store.Read("Ports"));
        }

        [Theory]
        [InlineData("key is sk-abcdefghijklmnopqrstuvwxyz123456")]
        [InlineData("token ghp_abcdefghijklmnopqrstuvwxyz0123456789")]
        [InlineData("password = hunter2hunter2")]
        [InlineData("-----BEGIN RSA PRIVATE KEY-----")]
        public void SecretsAreNeverWritten(string content)
        {
            var store = new AgentMemoryStore(_root);
            Assert.Throws<InvalidOperationException>(() => store.Save("Deploy", "deploy notes", content));
            Assert.False(Directory.Exists(_root) && Directory.GetFiles(_root, "*.md").Length > 0);
        }

        [Fact]
        public void ForgetRemovesTheNoteAndItsPointer()
        {
            var store = new AgentMemoryStore(_root);
            store.Save("Old gotcha", "no longer true", "x");
            Assert.True(store.Forget("old gotcha"));
            Assert.Empty(store.Entries());
            Assert.Null(store.Read("old gotcha"));
            Assert.False(store.Forget("old gotcha"));
        }

        [Fact]
        public void ThePromptSectionStaysSmallAsNotesGrow()
        {
            var store = new AgentMemoryStore(_root);
            for (int i = 0; i < AgentMemoryStore.MaxEntries; i++)
                store.Save($"Note {i}", new string('d', 200), $"content {i}");
            Assert.Throws<InvalidOperationException>(() => store.Save("One too many", "x", "y"));
            Assert.True(store.IndexForPrompt().Length <= AgentMemoryStore.MaxIndexPromptChars);
            Assert.Contains("Note 39", store.IndexForPrompt());
        }

        [Fact]
        public async Task TheAgentToolSavesReadsAndNeedsNoApproval()
        {
            var executor = new AgentToolExecutor(AgentScope.Folder(_root)) { Memory = new AgentMemoryStore(Path.Combine(_root, "mem")) };
            var save = new AgentToolCall(AgentToolNames.Memory, new System.Collections.Generic.Dictionary<string, string>
            {
                ["action"] = "save", ["name"] = "Test command", ["description"] = "how to run tests", ["content"] = "npm test -- --runInBand"
            });
            Assert.True((await executor.ExecuteAsync(save, CancellationToken.None)).Succeeded);
            var read = new AgentToolCall(AgentToolNames.Memory, new System.Collections.Generic.Dictionary<string, string> { ["action"] = "read", ["name"] = "test command" });
            AgentToolResult result = await executor.ExecuteAsync(read, CancellationToken.None);
            Assert.Contains("runInBand", result.Output);
            Assert.Equal(AgentPermission.Allow, AgentPermissionPolicy.Evaluate(save, AgentApprovalMode.Manual).Permission);
        }
    }
}
