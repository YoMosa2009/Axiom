using System.Text.Json;
using Malx_AI;
using Xunit;

namespace Malx_AI.Tests
{
    public sealed class WorkplaceGoalTests
    {
        [Theory]
        [InlineData("/goal", GoalCommandKind.Show)]
        [InlineData("/goal pause", GoalCommandKind.Pause)]
        [InlineData("/GOAL Resume", GoalCommandKind.Resume)]
        [InlineData("/goal clear", GoalCommandKind.Clear)]
        [InlineData("/goal add a settings page", GoalCommandKind.Set)]
        public void GoalCommandsAreRead(string text, GoalCommandKind kind)
        {
            Assert.True(WorkplaceGoals.TryParseCommand(text, out GoalCommand? command));
            Assert.Equal(kind, command!.Kind);
        }

        [Fact]
        public void OtherTextIsNotAGoalCommand()
        {
            Assert.False(WorkplaceGoals.TryParseCommand("set a goal for me", out _));
            Assert.False(WorkplaceGoals.TryParseCommand("/goals", out _));
        }

        [Fact]
        public void DoneWhenIsSplitOff()
        {
            WorkplaceGoalState goal = WorkplaceGoals.Create("Port the parser to Rust, done when cargo test passes.", EffortLevel.High);
            Assert.Equal("Port the parser to Rust", goal.Objective);
            Assert.Equal("cargo test passes", goal.DoneWhen);
            Assert.Equal(8, goal.MaxRuns);
        }

        [Fact]
        public void AGoalThatWasWorkingComesBackPausedAfterARestart()
        {
            WorkplaceGoalState goal = WorkplaceGoals.Create("Write the docs", EffortLevel.Medium);
            WorkplaceGoalState restored = JsonSerializer.Deserialize<WorkplaceGoalState>(JsonSerializer.Serialize(goal))!;
            WorkplaceGoals.RestoreAfterRestart(restored);
            Assert.Equal(WorkplaceGoalStatus.Paused, restored.Status);
            Assert.Contains("Axiom was closed", restored.StatusReason);
            Assert.Contains("Files may have changed", WorkplaceGoals.BuildRunPrompt(restored, resumedAfterPause: true));
        }

        [Fact]
        public void DoneNeedsTheMarkerNotJustAClaim()
        {
            WorkplaceGoalState goal = WorkplaceGoals.Create("Fix the tests", EffortLevel.Medium);
            Assert.Equal(GoalRunOutcome.ContinueNext, WorkplaceGoals.RecordRun(goal, "All done, the tests should pass now.", madeProgress: true, cancelled: false));
            Assert.Equal(GoalRunOutcome.Completed, WorkplaceGoals.RecordRun(goal, "Fixed the last one.\nGOAL COMPLETE: dotnet test: 42 passed, 0 failed", madeProgress: true, cancelled: false));
            Assert.Equal(WorkplaceGoalStatus.Complete, goal.Status);
            Assert.Equal("dotnet test: 42 passed, 0 failed", goal.Evidence);
        }

        [Fact]
        public void RunsThatChangeNothingPauseTheGoal()
        {
            WorkplaceGoalState goal = WorkplaceGoals.Create("Refactor", EffortLevel.Ultra);
            Assert.Equal(GoalRunOutcome.ContinueNext, WorkplaceGoals.RecordRun(goal, "Looked around.", madeProgress: false, cancelled: false));
            Assert.Equal(GoalRunOutcome.PausedNoProgress, WorkplaceGoals.RecordRun(goal, "Looked again.", madeProgress: false, cancelled: false));
            Assert.Equal(WorkplaceGoalStatus.Paused, goal.Status);
        }

        [Fact]
        public void ABlockedRunWaitsForTheUser()
        {
            WorkplaceGoalState goal = WorkplaceGoals.Create("Deploy", EffortLevel.Medium);
            Assert.Equal(GoalRunOutcome.PausedNeedsUser,
                WorkplaceGoals.RecordRun(goal, "Built it.\nNEEDS YOU: which server should it go to?", madeProgress: true, cancelled: false));
        }

        [Fact]
        public void RunningOutOfRunsIsNotDoneAndResumeGivesMore()
        {
            WorkplaceGoalState goal = WorkplaceGoals.Create("Big job", EffortLevel.Light);
            GoalRunOutcome last = GoalRunOutcome.ContinueNext;
            for (int i = 0; i < 3; i++)
                last = WorkplaceGoals.RecordRun(goal, $"Step {i}", madeProgress: true, cancelled: false);
            Assert.Equal(GoalRunOutcome.BudgetReached, last);
            Assert.Equal(WorkplaceGoalStatus.BudgetLimited, goal.Status);

            WorkplaceGoals.Resume(goal, EffortLevel.Light);
            Assert.Equal(WorkplaceGoalStatus.Active, goal.Status);
            Assert.Equal(6, goal.MaxRuns);
            Assert.Contains("run 4 of at most 6", WorkplaceGoals.BuildRunPrompt(goal, resumedAfterPause: true));
        }

        [Fact]
        public void StoppingARunPausesTheGoalAndProgressIsKeptShort()
        {
            WorkplaceGoalState goal = WorkplaceGoals.Create("Long", EffortLevel.Ultra);
            for (int i = 0; i < 11; i++)
                WorkplaceGoals.RecordRun(goal, $"Did part {i}", madeProgress: true, cancelled: false);
            Assert.Equal(GoalRunOutcome.PausedStopped, WorkplaceGoals.RecordRun(goal, "stopped", madeProgress: true, cancelled: true));
            Assert.True(goal.Progress.Count <= WorkplaceGoals.MaxProgressEntries);
            Assert.StartsWith("Run 12:", goal.Progress[^1]);
        }
    }
}
