using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Malx_AI.Agent;

namespace Malx_AI
{
    /// <summary>
    /// Long goals (/goal): the agent works toward one goal over several runs, one after another,
    /// while Axiom is open and idle. The goal is saved with the session; one that was working when
    /// Axiom closed comes back paused, because files may have changed (WorkplaceGoals).
    /// </summary>
    public partial class WorkplaceView
    {
        private WorkplaceGoalState? _goal;
        /// <summary>Set while a goal or review run starts: the brief the model gets instead of the text box.</summary>
        private string? _scriptedTurnPrompt;
        /// <summary>What the chat shows for that run instead of the whole brief.</summary>
        private string? _scriptedTurnDisplay;
        /// <summary>The session title if that run is the session's first.</summary>
        private string? _scriptedTurnTitle;
        private bool _goalRunInFlight;
        private bool _goalLoopScheduled;
        private AgentRunResult? _lastAgentRunResult;

        private void RestoreGoal(WorkplaceGoalState? saved)
        {
            _goal = null;
            if (saved != null && !string.IsNullOrWhiteSpace(saved.Objective))
            {
                // A copy: the saved session snapshot is shared with the session list's cache.
                _goal = JsonSerializer.Deserialize<WorkplaceGoalState>(JsonSerializer.Serialize(saved));
                if (_goal != null)
                    WorkplaceGoals.RestoreAfterRestart(_goal);
            }
            RefreshGoalBanner();
        }

        /// <summary>Handles "/goal ..." typed in the box. True when the text was a goal command.</summary>
        private bool TryHandleGoalCommand()
        {
            if (!WorkplaceGoals.TryParseCommand(QueryInput.Text, out GoalCommand? command) || command == null)
                return false;
            // Pause, remove and status work mid-run; a new goal or a resume waits for the run to end.
            if (_isProcessing && command.Kind is GoalCommandKind.Set or GoalCommandKind.Resume)
            {
                AppendVisibleNotice("Axiom is still working. Set or resume a goal once this run finishes, or press Stop first.");
                return true;
            }

            QueryInput.Text = string.Empty;
            switch (command.Kind)
            {
                case GoalCommandKind.Set:
                    if (!_agentEnabled)
                    {
                        AppendVisibleNotice("Goals need Agent Access, so Axiom can work on your files between runs. Turn it on, then set the goal again.");
                        return true;
                    }
                    _goal = WorkplaceGoals.Create(command.Argument, EffortPolicy.Current);
                    AppendChat("notice", $"Goal set: {_goal.Objective}"
                        + (string.IsNullOrWhiteSpace(_goal.DoneWhen) ? string.Empty : $"\nDone when: {_goal.DoneWhen}")
                        + $"\nAxiom works on it in up to {_goal.MaxRuns} runs, one after another, and stops when it is done, needs you, or stops making progress. Pause it any time from the bar above the message box.");
                    RefreshGoalBanner();
                    RequestWorkspaceStateSave();
                    _ = RunGoalLoopAsync(resumed: false);
                    break;
                case GoalCommandKind.Pause:
                    PauseGoal("Paused by you.");
                    break;
                case GoalCommandKind.Resume:
                    ResumeGoal();
                    break;
                case GoalCommandKind.Clear:
                    ClearGoal();
                    break;
                default:
                    AppendVisibleNotice(_goal == null
                        ? "No goal yet. Type /goal followed by what you want done, for example: /goal add dark mode to the settings page, done when it builds and the toggle works."
                        : $"Goal: {_goal.Objective}\n{WorkplaceGoals.StatusLabel(_goal)}{(string.IsNullOrWhiteSpace(_goal.StatusReason) ? string.Empty : ". " + _goal.StatusReason)}");
                    break;
            }
            return true;
        }

        /// <summary>Runs goal turns one after another while the goal stays active and Axiom is idle.</summary>
        private async Task RunGoalLoopAsync(bool resumed)
        {
            if (_goalLoopScheduled)
                return;
            _goalLoopScheduled = true;
            try
            {
                bool first = true;
                while (_goal is { Status: WorkplaceGoalStatus.Active } goal)
                {
                    // Only start when nothing else runs; the user's own message wins.
                    while (_isProcessing)
                        await Task.Delay(500);
                    if (!first)
                        await Task.Delay(1200);
                    if (_goal != goal || goal.Status != WorkplaceGoalStatus.Active || _isProcessing)
                        continue;
                    if (!_agentEnabled)
                    {
                        PauseGoal("Paused: Agent Access was turned off.");
                        break;
                    }

                    _scriptedTurnPrompt = WorkplaceGoals.BuildRunPrompt(goal, resumed && first);
                    _scriptedTurnDisplay = WorkplaceGoals.RunLabel(goal);
                    _scriptedTurnTitle = goal.Objective;
                    _lastAgentRunResult = null;
                    _goalRunInFlight = true;
                    first = false;
                    RefreshGoalBanner();
                    try
                    {
                        HideRunFailureCard();
                        await SendQueryAsync();
                    }
                    finally
                    {
                        _goalRunInFlight = false;
                        _scriptedTurnPrompt = null;
                        _scriptedTurnDisplay = null;
                        _scriptedTurnTitle = null;
                    }

                    if (_goal != goal)
                        break;
                    AgentRunResult? result = _lastAgentRunResult;
                    if (result == null)
                    {
                        goal.RunsUsed++;
                        goal.Status = WorkplaceGoalStatus.Paused;
                        goal.StatusReason = "Paused: the last run stopped before it finished (see the message above).";
                        AnnounceGoalOutcome(goal, GoalRunOutcome.PausedStopped);
                        break;
                    }
                    bool madeProgress = result.Steps.Any(s => s.Result is { Succeeded: true }
                        && (AgentSession.IsProgressTool(s.Call.Tool)
                            || string.Equals(s.Call.Tool, AgentToolNames.RunCommand, StringComparison.OrdinalIgnoreCase)));
                    GoalRunOutcome outcome = WorkplaceGoals.RecordRun(goal, result.FinalMessage, madeProgress, result.Cancelled);
                    AnnounceGoalOutcome(goal, outcome);
                    if (outcome != GoalRunOutcome.ContinueNext)
                        break;
                }
            }
            finally
            {
                _goalLoopScheduled = false;
                RefreshGoalBanner();
                RequestWorkspaceStateSave();
            }
        }

        private void AnnounceGoalOutcome(WorkplaceGoalState goal, GoalRunOutcome outcome)
        {
            string? text = outcome switch
            {
                GoalRunOutcome.Completed => $"Goal done in {goal.RunsUsed} run{(goal.RunsUsed == 1 ? "" : "s")}."
                    + (string.IsNullOrWhiteSpace(goal.Evidence) ? string.Empty : $" Checked: {goal.Evidence}"),
                GoalRunOutcome.ContinueNext => null,
                _ => $"Goal paused. {goal.StatusReason} Press Resume on the goal bar to carry on."
            };
            if (outcome == GoalRunOutcome.BudgetReached)
                text = $"Goal stopped. {goal.StatusReason}";
            if (text != null)
                AppendChat("notice", text);
            _ = BackendLogService.LogEventAsync("Workplace.Goal", $"outcome:{outcome} runs:{goal.RunsUsed}/{goal.MaxRuns} noProgress:{goal.NoProgressRuns}");
            RefreshGoalBanner();
            RequestWorkspaceStateSave();
        }

        private void PauseGoal(string reason)
        {
            if (_goal == null)
                return;
            if (_goal.Status == WorkplaceGoalStatus.Active)
            {
                _goal.Status = WorkplaceGoalStatus.Paused;
                _goal.StatusReason = reason;
                _goal.UpdatedAt = DateTime.Now;
            }
            // The run in progress finishes its current step and stops; the goal stays paused.
            if (_goalRunInFlight && _isProcessing)
            {
                NoteAgentStopRequested();
                _cancellationTokenSource?.Cancel();
            }
            RefreshGoalBanner();
            RequestWorkspaceStateSave();
        }

        private void ResumeGoal()
        {
            if (_goal == null)
            {
                AppendVisibleNotice("There is no goal to resume. Type /goal followed by what you want done.");
                return;
            }
            if (_goal.Status == WorkplaceGoalStatus.Complete)
            {
                AppendVisibleNotice("That goal is done. Type /goal with a new goal to start another.");
                return;
            }
            WorkplaceGoals.Resume(_goal, EffortPolicy.Current);
            RefreshGoalBanner();
            RequestWorkspaceStateSave();
            _ = RunGoalLoopAsync(resumed: true);
        }

        private void ClearGoal()
        {
            if (_goal == null)
                return;
            bool running = _goalRunInFlight && _isProcessing;
            _goal = null;
            if (running)
            {
                NoteAgentStopRequested();
                _cancellationTokenSource?.Cancel();
            }
            AppendChat("notice", "Goal removed." + (running ? " The run in progress was stopped." : string.Empty));
            RefreshGoalBanner();
            RequestWorkspaceStateSave();
        }

        private void GoalPauseResume_Click(object sender, RoutedEventArgs e)
        {
            if (_goal == null)
                return;
            if (_goal.Status == WorkplaceGoalStatus.Active)
                PauseGoal("Paused by you.");
            else
                ResumeGoal();
        }

        private void GoalClear_Click(object sender, RoutedEventArgs e) => ClearGoal();

        /// <summary>The + menu's "Set a goal…": starts "/goal " in the box for the user to finish.</summary>
        private void WorkplaceSetGoalMenu_Click(object sender, RoutedEventArgs e)
        {
            if (WorkplacePlusPopup != null)
                WorkplacePlusPopup.IsOpen = false;
            string current = (QueryInput.Text ?? string.Empty).Trim();
            if (!current.StartsWith("/goal", StringComparison.OrdinalIgnoreCase))
                QueryInput.Document.Text = "/goal " + current;
            QueryInput.CaretOffset = QueryInput.Document.TextLength;
            QueryInput.Focus();
            if (!_agentEnabled)
                AppendVisibleNotice("Goals need Agent Access. Turn it on before you send the goal.");
        }

        private void RefreshGoalBanner()
        {
            if (GoalBanner == null)
                return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(RefreshGoalBanner));
                return;
            }
            WorkplaceGoalState? goal = _goal;
            if (goal == null)
            {
                GoalBanner.Visibility = Visibility.Collapsed;
                return;
            }
            GoalBanner.Visibility = Visibility.Visible;
            GoalObjectiveText.Text = "Goal: " + WorkplaceGoals.Preview(goal.Objective, 140);
            GoalObjectiveText.ToolTip = goal.Objective + (string.IsNullOrWhiteSpace(goal.DoneWhen) ? string.Empty : "\nDone when: " + goal.DoneWhen);
            string status = WorkplaceGoals.StatusLabel(goal);
            if (goal.Status != WorkplaceGoalStatus.Active && !string.IsNullOrWhiteSpace(goal.StatusReason))
                status += " · " + goal.StatusReason;
            GoalStatusText.Text = status;
            GoalStatusText.ToolTip = goal.Progress.Count == 0 ? null : string.Join("\n", goal.Progress);
            string brushKey = goal.Status switch
            {
                WorkplaceGoalStatus.Active => "PrimaryAccentBrush",
                WorkplaceGoalStatus.Complete => "SuccessBrush",
                _ => "WarningBrush"
            };
            GoalStatusDot.Background = TryFindResource(brushKey) as Brush ?? Brushes.Gray;
            GoalPauseResumeButton.Visibility = goal.Status == WorkplaceGoalStatus.Complete ? Visibility.Collapsed : Visibility.Visible;
            GoalPauseResumeButton.Content = goal.Status == WorkplaceGoalStatus.Active ? "Pause" : "Resume";
            System.Windows.Automation.AutomationProperties.SetName(GoalPauseResumeButton,
                goal.Status == WorkplaceGoalStatus.Active ? "Pause goal" : "Resume goal");
        }
    }
}
