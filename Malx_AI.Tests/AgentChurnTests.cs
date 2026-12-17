using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Malx_AI;
using Malx_AI.Agent;
using Xunit;

namespace Malx_AI.Tests
{
    /// <summary>
    /// A small task should not run for hours: reproduces the 2026-12-16 Hybrid run that kept
    /// nudging one value in index.html with inline node edits and screenshots after the page worked.
    /// </summary>
    public sealed class AgentChurnTests : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "axiom-churn-" + Guid.NewGuid().ToString("N"));

        public AgentChurnTests() => Directory.CreateDirectory(_folder);

        public void Dispose()
        {
            try { Directory.Delete(_folder, true); }
            catch (IOException) { }
        }

        [Theory]
        [InlineData(@"node -e ""const fs=require('fs');let s=fs.readFileSync('F:/TVRemote3D/index.html','utf8');s=s.replace('a','b');fs.writeFileSync('F:/TVRemote3D/index.html',s)""", @"F:\TVRemote3D\index.html")]
        [InlineData(@"$f='F:\TVRemote3D\index.html'; $lines=Get-Content $f; $lines[242]='x'; Set-Content $f -Value $lines", @"F:\TVRemote3D\index.html")]
        [InlineData(@"Get-Content F:\a\b.txt | Out-File F:\a\c.txt", @"F:\a\c.txt")]
        public void ShellEditsAreTracedToTheFileTheyChange(string command, string expected)
        {
            Assert.Contains(expected, AgentChurn.FilesWrittenByCommand(command), StringComparer.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData(@"Select-String -Path F:\TVRemote3D\index.html -Pattern 'beam'")]
        [InlineData(@"node F:\TVRemote3D\_fix.js")]
        [InlineData(@"Get-ChildItem F:\TVRemote3D -Force")]
        [InlineData(@"node -e ""const s=require('fs').readFileSync('F:/a/index.html','utf8');new Function(s)""")]
        public void CommandsThatOnlyReadChangeNothing(string command)
        {
            Assert.Empty(AgentChurn.FilesWrittenByCommand(command));
        }

        [Fact]
        public void ShellReadsAreRecognisedForTheToolTip()
        {
            Assert.True(AgentChurn.IsFileReadingCommand(@"Select-String -Path F:\x\index.html -Pattern 'a'"));
            Assert.True(AgentChurn.IsFileReadingCommand(@"(Get-Content F:\x\index.html)[42..56]"));
            Assert.False(AgentChurn.IsFileReadingCommand("npm test"));
        }

        [Fact]
        public void ChangeAndCheckCyclesNudgeThenStop()
        {
            var churn = new AgentChurn(threshold: 3);
            var notes = new List<string?>();
            for (int i = 0; i < 7; i++)
            {
                notes.Add(churn.NoteChange(@"F:\p\index.html"));
                churn.NoteCheck();
            }
            Assert.Single(notes, n => n != null);
            Assert.Contains("WRAP UP", notes[3]);
            Assert.NotNull(churn.StopReason);
            Assert.Contains("index.html", churn.StopReason);
        }

        [Fact]
        public void ManyEditsBeforeOneCheckAreNotTuning()
        {
            var churn = new AgentChurn(threshold: 3);
            for (int i = 0; i < 30; i++)
                Assert.Null(churn.NoteChange(@"F:\p\big.cs"));
            churn.NoteCheck();
            Assert.Null(churn.StopReason);
        }

        [Fact]
        public void EffortScalesExtraBudgetsAndTime()
        {
            Assert.Equal(0, AgentAutonomy.For(AgentTier.Full, false, EffortLevel.Light).BudgetExtensions);
            Assert.Equal(1, AgentAutonomy.For(AgentTier.Full, false, EffortLevel.Medium).BudgetExtensions);
            Assert.Equal(3, AgentAutonomy.For(AgentTier.Full, false, EffortLevel.Ultra).BudgetExtensions);
            Assert.True(AgentAutonomy.For(AgentTier.Full, false, EffortLevel.Medium).MaxDuration < TimeSpan.FromHours(1));
            Assert.True(AgentChurn.ThresholdFor(EffortLevel.Medium) < AgentChurn.ThresholdFor(EffortLevel.Ultra));
        }

        [Fact]
        public async Task ARunThatKeepsTuningOneFileClosesWithASummary()
        {
            string page = Path.Combine(_folder, "index.html");
            File.WriteAllText(page, "<html></html>");
            var replies = new List<AgentModelReply>();
            for (int i = 0; i < 40; i++)
            {
                replies.Add(AgentModelReply.Tool(new AgentToolCall(AgentToolNames.EditFile, new Dictionary<string, string>
                {
                    ["path"] = page, ["old_text"] = i == 0 ? "<html>" : $"<!--{i - 1}--><html>", ["new_text"] = $"<!--{i}--><html>"
                })));
                replies.Add(AgentModelReply.Tool(new AgentToolCall(AgentToolNames.RunCommand, new Dictionary<string, string>
                {
                    ["command"] = $"Write-Output check{i}"
                })));
            }
            replies.Add(AgentModelReply.Answer("Summary."));
            var policy = new AgentTurnPolicy { ChurnThreshold = 3 };

            AgentRunResult result = await new AgentSession(AgentScope.Folder(_folder), 200).RunAsync("goal", AgentApprovalMode.Auto,
                new ScriptedAgentModel(replies.ToArray()), (_, _, _) => Task.FromResult(AgentApprovalOutcome.Approve), _ => { },
                CancellationToken.None, policy: policy);

            Assert.Contains("adjusted and re-checked", result.FinalMessage);
            Assert.True(result.Steps.Count <= 20, $"ran {result.Steps.Count} steps: " + result.FinalMessage);
            Assert.Contains(result.Exchanges!, h => h.Observation.Contains("WRAP UP"));
        }
    }
}
