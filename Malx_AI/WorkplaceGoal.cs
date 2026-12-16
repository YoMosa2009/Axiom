using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Malx_AI
{
    public enum WorkplaceGoalStatus
    {
        Active,
        Paused,
        Complete,
        BudgetLimited
    }

    /// <summary>
    /// A long goal the Workplace agent works on over several runs, saved with the session so it
    /// survives a restart. The state is Axiom's, not the model's: pausing is a button, never a
    /// chat message the model must remember (a Codex goal "paused" in chat ran 5.5 hours and
    /// ~900M tokens answering "remain paused" after a compaction).
    /// </summary>
    public sealed class WorkplaceGoalState
    {
        public string Objective { get; set; } = "";
        public string DoneWhen { get; set; } = "";
        public WorkplaceGoalStatus Status { get; set; } = WorkplaceGoalStatus.Active;
        /// <summary>Why it is paused or stopped, in the user's words ("Paused by you", "Axiom was closed").</summary>
        public string StatusReason { get; set; } = "";
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
        public int RunsUsed { get; set; }
        public int MaxRuns { get; set; } = 5;
        public int NoProgressRuns { get; set; }
        public List<string> Progress { get; set; } = new();
        public string LastSummary { get; set; } = "";
        public string Evidence { get; set; } = "";
    }

    public enum GoalCommandKind
    {
        Set,
        Pause,
        Resume,
        Clear,
        Show
    }

    public sealed record GoalCommand(GoalCommandKind Kind, string Argument);

    /// <summary>What happens after a goal run.</summary>
    public enum GoalRunOutcome
    {
        ContinueNext,
        Completed,
        PausedNeedsUser,
        PausedNoProgress,
        BudgetReached,
        PausedStopped
    }

    /// <summary>
    /// Goals for the Workplace agent, after Codex's /goal: active, paused, complete or
    /// budget-limited; the next run starts only when Axiom is idle and the goal is active; done
    /// needs evidence, and running out of runs is not done; runs that change nothing pause it.
    /// Pure.
    /// </summary>
    public static class WorkplaceGoals
    {
        public const string CompleteMarker = "GOAL COMPLETE:";
        public const int MaxProgressEntries = 12;
        public const int NoProgressLimit = 2;

        /// <summary>"/goal ...", "/goal pause", "/goal resume", "/goal clear", "/goal" (show).</summary>
        public static bool TryParseCommand(string? text, out GoalCommand? command)
        {
            command = null;
            string trimmed = (text ?? string.Empty).Trim();
            Match match = Regex.Match(trimmed, @"^/goal(?:\s+(?<rest>[\s\S]*))?$", RegexOptions.IgnoreCase);
            if (!match.Success)
                return false;
            string rest = match.Groups["rest"].Value.Trim();
            command = rest.ToLowerInvariant() switch
            {
                "" or "status" or "show" => new GoalCommand(GoalCommandKind.Show, ""),
                "pause" or "stop" => new GoalCommand(GoalCommandKind.Pause, ""),
                "resume" or "continue" or "start" => new GoalCommand(GoalCommandKind.Resume, ""),
                "clear" or "cancel" or "remove" => new GoalCommand(GoalCommandKind.Clear, ""),
                _ => new GoalCommand(GoalCommandKind.Set, rest)
            };
            return true;
        }

        /// <summary>Runs a goal may use before it stops as budget-limited, by effort.</summary>
        public static int BudgetFor(EffortLevel effort) => effort switch
        {
            EffortLevel.Light => 3,
            EffortLevel.Medium => 5,
            EffortLevel.High => 8,
            EffortLevel.ExtraHigh => 10,
            _ => 12
        };

        /// <summary>A new goal from the user's text. "Done when: ..." (or "until ...") sets the finish line.</summary>
        public static WorkplaceGoalState Create(string text, EffortLevel effort)
        {
            string objective = (text ?? string.Empty).Trim();
            string doneWhen = string.Empty;
            Match split = Regex.Match(objective, @"(?:^|[\s.;,-])(?:done when|finished when|complete when|until)\s*:?\s+(?<done>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (split.Success && split.Index > 8)
            {
                doneWhen = split.Groups["done"].Value.Trim().TrimEnd('.');
                objective = objective[..split.Index].Trim().TrimEnd('.', ';', ',', '-').Trim();
            }
            return new WorkplaceGoalState
            {
                Objective = objective,
                DoneWhen = doneWhen,
                MaxRuns = BudgetFor(effort),
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            };
        }

        /// <summary>A goal that was running when Axiom closed waits for the user instead of starting by itself.</summary>
        public static void RestoreAfterRestart(WorkplaceGoalState goal)
        {
            if (goal.Status == WorkplaceGoalStatus.Active)
            {
                goal.Status = WorkplaceGoalStatus.Paused;
                goal.StatusReason = "Paused because Axiom was closed. Files may have changed since.";
            }
        }

        /// <summary>What the agent reads at the start of each goal run.</summary>
        public static string BuildRunPrompt(WorkplaceGoalState goal, bool resumedAfterPause)
        {
            var text = new StringBuilder();
            text.AppendLine("[GOAL]");
            text.AppendLine("You are working toward a goal over several runs. This is run " + (goal.RunsUsed + 1) + " of at most " + goal.MaxRuns + ".");
            text.AppendLine("Goal: " + goal.Objective);
            if (!string.IsNullOrWhiteSpace(goal.DoneWhen))
                text.AppendLine("Done when: " + goal.DoneWhen);
            if (goal.Progress.Count > 0)
            {
                text.AppendLine("Progress so far (newest last):");
                foreach (string entry in goal.Progress.TakeLast(8))
                    text.AppendLine("- " + entry);
            }
            if (resumedAfterPause)
                text.AppendLine("The goal was paused and is now resumed. Files may have changed while it was paused: check the current state before you continue.");
            text.AppendLine("Do the next useful piece of work now, with your tools. Check the files instead of trusting the notes above.");
            text.AppendLine($"Only when the whole goal is done AND you have checked it (ran it, built it, or read the result back), end your reply with a line \"{CompleteMarker} <the evidence>\".");
            text.AppendLine($"If you are blocked on something only the user can give, end with a line starting \"{Agent.AgentAutonomy.NeedsUserMarker}\" and the question.");
            text.Append("[/GOAL]");
            return text.ToString();
        }

        /// <summary>The short line the chat shows for a goal run (the full brief goes only to the model).</summary>
        public static string RunLabel(WorkplaceGoalState goal) =>
            $"Continue goal · run {goal.RunsUsed + 1} of {goal.MaxRuns}: {Preview(goal.Objective, 80)}";

        /// <summary>
        /// Records a finished goal run and decides what comes next. <paramref name="madeProgress"/>:
        /// the run changed a file or ran a command that succeeded.
        /// </summary>
        public static GoalRunOutcome RecordRun(WorkplaceGoalState goal, string finalMessage, bool madeProgress, bool cancelled)
        {
            string message = finalMessage ?? string.Empty;
            goal.RunsUsed++;
            goal.UpdatedAt = DateTime.Now;
            goal.LastSummary = Preview(message, 600);
            goal.Progress.Add($"Run {goal.RunsUsed}: {Preview(FirstMeaningfulLine(message), 160)}");
            while (goal.Progress.Count > MaxProgressEntries)
                goal.Progress.RemoveAt(0);

            if (cancelled)
            {
                goal.Status = WorkplaceGoalStatus.Paused;
                goal.StatusReason = "Paused because you stopped the run.";
                return GoalRunOutcome.PausedStopped;
            }

            Match done = Regex.Match(message, Regex.Escape(CompleteMarker) + @"\s*(?<evidence>.*)$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            if (done.Success)
            {
                goal.Status = WorkplaceGoalStatus.Complete;
                goal.Evidence = Preview(done.Groups["evidence"].Value, 300);
                goal.StatusReason = "Done.";
                return GoalRunOutcome.Completed;
            }

            if (Agent.AgentAutonomy.NeedsUser(message))
            {
                goal.Status = WorkplaceGoalStatus.Paused;
                goal.StatusReason = "Paused: Axiom needs something from you (see its last message).";
                return GoalRunOutcome.PausedNeedsUser;
            }

            goal.NoProgressRuns = madeProgress ? 0 : goal.NoProgressRuns + 1;
            if (goal.NoProgressRuns >= NoProgressLimit)
            {
                goal.Status = WorkplaceGoalStatus.Paused;
                goal.StatusReason = $"Paused: the last {NoProgressLimit} runs changed nothing.";
                return GoalRunOutcome.PausedNoProgress;
            }

            if (goal.RunsUsed >= goal.MaxRuns)
            {
                goal.Status = WorkplaceGoalStatus.BudgetLimited;
                goal.StatusReason = $"Stopped after {goal.MaxRuns} runs without finishing. Resume to give it more runs.";
                return GoalRunOutcome.BudgetReached;
            }

            return GoalRunOutcome.ContinueNext;
        }

        /// <summary>Resuming a goal that ran out of runs gives it another budget.</summary>
        public static void Resume(WorkplaceGoalState goal, EffortLevel effort)
        {
            if (goal.Status == WorkplaceGoalStatus.BudgetLimited || goal.RunsUsed >= goal.MaxRuns)
                goal.MaxRuns = goal.RunsUsed + BudgetFor(effort);
            goal.Status = WorkplaceGoalStatus.Active;
            goal.StatusReason = "";
            goal.NoProgressRuns = 0;
            goal.UpdatedAt = DateTime.Now;
        }

        public static string StatusLabel(WorkplaceGoalState goal) => goal.Status switch
        {
            WorkplaceGoalStatus.Active => $"Working · run {Math.Min(goal.RunsUsed + 1, goal.MaxRuns)} of {goal.MaxRuns}",
            WorkplaceGoalStatus.Paused => $"Paused · {goal.RunsUsed} of {goal.MaxRuns} runs used",
            WorkplaceGoalStatus.Complete => $"Done in {goal.RunsUsed} run{(goal.RunsUsed == 1 ? "" : "s")}",
            _ => $"Out of runs · {goal.RunsUsed} used"
        };

        private static string FirstMeaningfulLine(string text) =>
            (text ?? string.Empty).Split('\n').Select(l => l.Trim().TrimStart('#', '*', '-', ' ')).FirstOrDefault(l => l.Length > 0) ?? "(no summary)";

        public static string Preview(string text, int max)
        {
            string clean = Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
            return clean.Length <= max ? clean : clean[..(max - 1)].TrimEnd() + "…";
        }
    }
}
