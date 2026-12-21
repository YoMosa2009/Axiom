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
    public sealed class RewindTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "axiom-rewind-tests-" + Guid.NewGuid().ToString("N"));

        public RewindTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); }
            catch { }
        }

        private string Work(string name) => Path.Combine(_root, "work", name);

        private static void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        /// <summary>One agent run: back up, write, seal.</summary>
        private AgentRunJournal Run(string name, params (string Path, string Text)[] writes)
        {
            var journal = new AgentRunJournal(Path.Combine(_root, "runs", name));
            foreach ((string path, string text) in writes)
            {
                journal.BeforeChange(path);
                Write(path, text);
            }
            journal.Seal();
            return journal;
        }

        [Fact]
        public void AnEarlierRunCanBeUndoneAloneUnlessALaterRunWroteTheSameFiles()
        {
            string a = Work("a.txt"), b = Work("b.txt"), c = Work("c.txt");
            Write(a, "a0");
            Write(b, "b0");
            AgentRunJournal first = Run("1", (a, "a1"));
            AgentRunJournal second = Run("2", (b, "b1"));
            AgentRunJournal third = Run("3", (b, "b2"), (c, "c1"));

            Assert.False(AgentRunJournal.TouchedSameFiles(first, second));
            Assert.False(AgentRunJournal.TouchedSameFiles(first, third));
            Assert.True(AgentRunJournal.TouchedSameFiles(second, third));

            // Undoing the first run out of order restores only its own file.
            AgentUndoResult result = first.Undo();
            Assert.Single(result.Restored);
            Assert.Equal("a0", File.ReadAllText(a));
            Assert.Equal("b2", File.ReadAllText(b));
            Assert.Equal("c1", File.ReadAllText(c));
        }

        [Fact]
        public void JournalsToUndoAreTheTargetAndLaterRunsNewestFirst()
        {
            var roots = new List<string?> { "r1", null, "r2", null, "r3" };
            Assert.Equal(new[] { "r3", "r2" }, WorkplaceRewind.JournalsToUndo(roots, 1));
            Assert.Equal(new[] { "r3", "r2", "r1" }, WorkplaceRewind.JournalsToUndo(roots, 0));
            Assert.Empty(WorkplaceRewind.JournalsToUndo(roots, 5));
        }

        [Fact]
        public void RewindingThroughSeveralRunsOfTheSameFileGetsTheOriginalBack()
        {
            string a = Work("a.txt");
            Write(a, "original");
            AgentRunJournal first = Run("1", (a, "first run"));
            Thread.Sleep(20);
            AgentRunJournal second = Run("2", (a, "second run"));

            var byRoot = new Dictionary<string, AgentRunJournal> { [first.Root] = first, [second.Root] = second };
            RewindFileResult result = WorkplaceRewind.UndoNewestFirst([second.Root, first.Root], r => byRoot[r]);

            Assert.Equal("original", File.ReadAllText(a));
            Assert.Equal(2, result.RunsUndone);
            Assert.Empty(result.Skipped);
        }

        [Fact]
        public void AFileTheUserChangedAfterTheRunIsLeftAlone()
        {
            string a = Work("a.txt");
            Write(a, "original");
            AgentRunJournal run = Run("1", (a, "agent"));
            Thread.Sleep(20);
            Write(a, "user edit");

            RewindFileResult result = WorkplaceRewind.UndoNewestFirst([run.Root], _ => run);

            Assert.Equal("user edit", File.ReadAllText(a));
            Assert.Single(result.Skipped);
        }

        [Fact]
        public void ARunRecordSurvivesARestartAndCreatedFilesAreRemoved()
        {
            string created = Work("new.txt");
            string edited = Work("old.txt");
            Write(edited, "before");
            AgentRunJournal run = Run("1", (created, "made by agent"), (edited, "after"));

            AgentRunJournal? reloaded = AgentRunJournal.Load(run.Root);
            Assert.NotNull(reloaded);
            Assert.True(reloaded!.IsSealed);
            RewindFileResult result = WorkplaceRewind.UndoNewestFirst([run.Root], AgentRunJournal.Load);

            Assert.False(File.Exists(created));
            Assert.Equal("before", File.ReadAllText(edited));
            Assert.Contains(created, result.Removed);
            Assert.True(AgentRunJournal.Load(run.Root)!.IsUndone);
        }

        [Fact]
        public void AMissingRecordIsReportedNotGuessed()
        {
            RewindFileResult result = WorkplaceRewind.UndoNewestFirst([Path.Combine(_root, "gone")], AgentRunJournal.Load);
            Assert.Single(result.MissingCheckpoints);
            Assert.Contains("cleaned up", WorkplaceRewind.Describe(RewindScope.FilesAndConversation, result, "build it"));
        }

        [Fact]
        public void TheNoteSaysWhatHappened()
        {
            var result = new RewindFileResult(["a"], ["b"], [], [], 1);
            string text = WorkplaceRewind.Describe(RewindScope.FilesAndConversation, result, "make the page blue");
            Assert.Contains("put back 1 file", text);
            Assert.Contains("removed 1 file", text);
            Assert.Contains("make the page blue", text);
            Assert.Contains("Files were left", WorkplaceRewind.Describe(RewindScope.ConversationOnly, null, "x"));
            Assert.Contains("conversation is unchanged", WorkplaceRewind.Describe(RewindScope.FilesOnly, result, "x"));
        }
    }

    public sealed class CompactionContinuesTests : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "AxiomCompactionTests", Guid.NewGuid().ToString("N"));

        public CompactionContinuesTests() => Directory.CreateDirectory(_folder);

        public void Dispose()
        {
            try { Directory.Delete(_folder, recursive: true); }
            catch { }
        }

        /// <summary>Writes files; the provider rejects the request as too long once, at a set step.</summary>
        private sealed class OverflowOnceModel : IAgentModel
        {
            private readonly int _overflowAt;
            private int _calls;
            private bool _overflowed;
            public List<IReadOnlyList<AgentExchange>> Seen { get; } = new();
            public string? Unavailable => null;

            public OverflowOnceModel(int overflowAt) => _overflowAt = overflowAt;

            public Task<AgentModelReply> NextAsync(string goal, IReadOnlyList<AgentExchange> history, CancellationToken token)
            {
                _calls++;
                Seen.Add(history.ToList());
                if (_calls == _overflowAt && !_overflowed)
                {
                    _overflowed = true;
                    throw new AgentContextOverflowException("This model's maximum context length is 8192 tokens.");
                }
                int written = history.Count(e => e.Call.Tool == AgentToolNames.WriteFile);
                return Task.FromResult(written < 10
                    ? AgentModelReply.Tool(new AgentToolCall(AgentToolNames.WriteFile,
                        new Dictionary<string, string> { ["path"] = $"f{written}.txt", ["content"] = new string('x', 3000) }))
                    : AgentModelReply.Answer("All ten written."));
            }
        }

        [Theory]
        [InlineData("This model's maximum context length is 8192 tokens.", true)]
        [InlineData("prompt is too long: 210000 tokens > 200000 maximum", true)]
        [InlineData("the request exceeds the available context size", true)]
        [InlineData("rate limited", false)]
        public void OverflowErrorsAreRecognised(string message, bool expected) =>
            Assert.Equal(expected, AgentContextOverflowException.Matches(message));

        [Fact]
        public async Task AContextOverflowCompactsAndTheRunCarriesOn()
        {
            var model = new OverflowOnceModel(overflowAt: 8);
            var session = new AgentSession(AgentScope.Folder(_folder), 40);
            var notices = new List<AgentCompactionNotice>();
            var started = new List<int>();
            session.CompactionStarting = started.Add;
            session.CompactionFinished = notices.Add;

            AgentRunResult result = await session.RunAsync("write ten files", AgentApprovalMode.Auto, model,
                (_, _, _) => Task.FromResult(AgentApprovalOutcome.Approve), _ => { }, CancellationToken.None,
                policy: AgentTurnPolicy.Default with { Compaction = new AgentCompactionPolicy(400_000, AgentCompactionMode.Deterministic) });

            Assert.Equal("All ten written.", result.FinalMessage);
            Assert.NotEmpty(started);
            Assert.Contains(notices, n => n.AfterOverflow);
            Assert.Equal(10, Directory.GetFiles(_folder, "f*.txt").Length);
        }

        [Fact]
        public async Task AfterACompactionTheModelIsToldToCarryOn()
        {
            var model = new OverflowOnceModel(overflowAt: int.MaxValue);
            var session = new AgentSession(AgentScope.Folder(_folder), 40);
            var notices = new List<AgentCompactionNotice>();
            session.CompactionFinished = notices.Add;

            await session.RunAsync("write ten files", AgentApprovalMode.Auto, model,
                (_, _, _) => Task.FromResult(AgentApprovalOutcome.Approve), _ => { }, CancellationToken.None,
                policy: AgentTurnPolicy.Default with { Compaction = new AgentCompactionPolicy(9_000, AgentCompactionMode.Deterministic) });

            Assert.Contains(notices, n => n.Changed && n.TokensAfter < n.TokensBefore);
            Assert.Contains(model.Seen, h => h.Any(e => e.Call.Tool == AgentRunCompactor.ContinueTool
                && e.Observation.Contains("do not stop to ask whether to continue", StringComparison.Ordinal)));
            Assert.Contains("Continuing your task", notices.First(n => n.Changed).Summary);
        }

        [Fact]
        public void TheContinuationNoteNamesTheNextOpenStep()
        {
            AgentPlan? plan = AgentPlan.TryParse("[x] Read the files\n[>] Write the tests\n[ ] Run them", null, 12, out _);
            Assert.Contains("\"Write the tests\"", AgentRunCompactor.ContinuationNote(plan));
            Assert.Contains("carry on from where you are", AgentRunCompactor.ContinuationNote(null));
        }
    }
}
