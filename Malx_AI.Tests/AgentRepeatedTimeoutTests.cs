using System.Collections.Generic;
using Malx_AI.Agent;
using Xunit;

namespace Malx_AI.Tests
{
    public sealed class AgentRepeatedTimeoutTests
    {
        [Theory]
        [InlineData("& \"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe\" --headless --screenshot=\"C:\\out\\a.png\" file:///C:/site/index.html", "msedge")]
        [InlineData("msedge --headless=new --disable-gpu --screenshot=b.png --window-size=1280,800 file:///C:/site/index.html", "msedge")]
        [InlineData("npm run dev", "npm|run")]
        [InlineData("dotnet build Malx_AI.csproj -c Debug", "dotnet|build")]
        [InlineData("C:/tools/python.exe -m http.server", "python")]
        [InlineData("", "")]
        public void CommandFamily_GroupsVariationsOfTheSameCommand(string command, string expected)
        {
            Assert.Equal(expected, AgentSession.CommandFamily(command));
        }

        [Fact]
        public void OnlyRunCommandTimeoutsCount()
        {
            var run = new AgentToolCall(AgentToolNames.RunCommand, new Dictionary<string, string> { ["command"] = "msedge --headless" });
            var other = new AgentToolCall(AgentToolNames.ReadFile, new Dictionary<string, string> { ["path"] = "a.txt" });

            Assert.True(AgentSession.IsCommandTimeout(run, AgentToolResult.Fail("The command timed out after 60s (60012ms) and was stopped.\n")));
            Assert.False(AgentSession.IsCommandTimeout(run, AgentToolResult.Fail("Exit code 1")));
            Assert.False(AgentSession.IsCommandTimeout(other, AgentToolResult.Fail("The command timed out after 60s")));
        }

        [Fact]
        public void BrowserTimeoutsPointAtTakeScreenshot()
        {
            Assert.Contains("take_screenshot", AgentSession.RepeatedTimeoutMessage("msedge", 2));
            Assert.Contains("start_background_task", AgentSession.RepeatedTimeoutMessage("npm|run", 2));
        }
    }

    public sealed class AgentAttachmentReadTests
    {
        [Fact]
        public async System.Threading.Tasks.Task AttachedFilesOutsideTheFolderCanBeReadButNotWritten()
        {
            string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axiom-scope-" + System.Guid.NewGuid().ToString("N"));
            string store = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axiom-kb-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(root);
            System.IO.Directory.CreateDirectory(store);
            string attached = System.IO.Path.Combine(store, "notes.txt");
            string other = System.IO.Path.Combine(store, "private.txt");
            System.IO.File.WriteAllText(attached, "attached line");
            System.IO.File.WriteAllText(other, "not attached");
            try
            {
                AgentScope scope = AgentScope.Folder(root) with { ReadableAttachments = new[] { attached } };
                var executor = new AgentToolExecutor(scope);

                AgentToolResult read = await executor.ExecuteAsync(
                    new AgentToolCall(AgentToolNames.ReadFile, new Dictionary<string, string> { ["path"] = attached }), default);
                AgentToolResult readOther = await executor.ExecuteAsync(
                    new AgentToolCall(AgentToolNames.ReadFile, new Dictionary<string, string> { ["path"] = other }), default);
                AgentToolResult write = await executor.ExecuteAsync(
                    new AgentToolCall(AgentToolNames.WriteFile, new Dictionary<string, string> { ["path"] = attached, ["content"] = "x" }), default);

                Assert.True(read.Succeeded);
                Assert.Contains("attached line", read.Output);
                Assert.False(readOther.Succeeded);
                Assert.False(write.Succeeded);
                Assert.Equal("attached line", System.IO.File.ReadAllText(attached));
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
                System.IO.Directory.Delete(store, true);
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task BinaryDocumentsComeBackAsText()
        {
            string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "axiom-doc-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(root);
            string pdf = System.IO.Path.Combine(root, "resume.pdf");
            System.IO.File.WriteAllBytes(pdf, new byte[] { 0x25, 0x50, 0x44, 0x46 });
            try
            {
                var executor = new AgentToolExecutor(AgentScope.Folder(root))
                {
                    DocumentTextReader = (path, ct) => System.Threading.Tasks.Task.FromResult<string?>("Line one\nLine two")
                };

                AgentToolResult read = await executor.ExecuteAsync(
                    new AgentToolCall(AgentToolNames.ReadFile, new Dictionary<string, string> { ["path"] = pdf }), default);

                Assert.True(read.Succeeded);
                Assert.Contains("Line two", read.Output);
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }
    }
}
