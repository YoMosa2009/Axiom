using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Malx_AI.Agent
{
    /// <summary>
    /// Creates, updates, and reads each Workplace session's persistent personal <c>.md</c>
    /// tracker file, kept in Axiom's profile folder (never in the user's folders),
    /// ensuring all models across all parameter sizes retain task state, modified files, and
    /// progress even after context compaction.
    /// </summary>
    public static class WorkplaceTaskTrackerFileService
    {
        public const string DefaultProjectTrackerFileName = "AXIOM_TASK_TRACKER.md";

        /// <summary>
        /// Where a session's tracker lives: always in Axiom's own profile folder, never in the user's
        /// folders. It used to be written into the working folder, so a session working on "This
        /// computer" or a drive put AXIOM_TASK_TRACKER.md and a .bak copy loose in the root of F:\
        /// (owner, 2026-12-17), and project folders and their git commits picked it up too.
        /// The name is stable across restarts for the same folder and session.
        /// </summary>
        public static string ResolveTrackerPath(string? projectFolder, string sessionKey, string profileRoot)
        {
            string folder = string.IsNullOrWhiteSpace(projectFolder) ? string.Empty : SafeFullPath(projectFolder).TrimEnd('\\', '/');
            string key = (folder + "|" + (sessionKey ?? string.Empty)).ToUpperInvariant();
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
            string label = folder.Length == 0 ? "workplace" : Path.GetFileName(folder);
            label = new string((string.IsNullOrEmpty(label) ? "drive" : label)
                .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').Take(40).ToArray());
            return Path.Combine(profileRoot, "WorkplaceTrackers", $"{label}_{hash}_tracker.md");
        }

        /// <summary>
        /// Moves a tracker an earlier version left in the user's folder into Axiom's profile, and
        /// removes it and its .bak copy from there. Only Axiom's own files (they start with the
        /// tracker heading) are touched.
        /// </summary>
        public static void AdoptLegacyTracker(string? projectFolder, string trackerPath)
        {
            if (string.IsNullOrWhiteSpace(projectFolder) || string.IsNullOrWhiteSpace(trackerPath))
                return;
            try
            {
                string legacy = Path.Combine(SafeFullPath(projectFolder), DefaultProjectTrackerFileName);
                if (!File.Exists(legacy))
                    return;
                string text = File.ReadAllText(legacy);
                if (!text.StartsWith(TrackerHeading, StringComparison.Ordinal))
                    return;
                if (!File.Exists(trackerPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(trackerPath)!);
                    File.WriteAllText(trackerPath, text);
                }
                File.Delete(legacy);
                string backup = legacy + ".bak";
                if (File.Exists(backup) && File.ReadAllText(backup).StartsWith(TrackerHeading, StringComparison.Ordinal))
                    File.Delete(backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Left where it was; the new tracker still works.
            }
        }

        private const string TrackerHeading = "# Task Tracker:";

        private static string SafeFullPath(string path)
        {
            try { return Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
        }

        private const string FailedMark = "[FAILED]";
        private const string BlockedMark = "[BLOCKED]";

        private static bool IsMarked(string line) =>
            line.StartsWith("[x]", StringComparison.Ordinal)
            || line.StartsWith(FailedMark, StringComparison.Ordinal)
            || line.StartsWith(BlockedMark, StringComparison.Ordinal);

        /// <summary>
        /// One step's tracker line with what really happened. Every step used to be written as
        /// done, and a model read "[x] Ran ssh root@..." for a command that had timed out.
        /// </summary>
        public static string StepLine(AgentStep step)
        {
            string label = step.Call.DescribeShort();
            if (step.Result is { Succeeded: true })
                return "[x] " + label;
            string error = step.Result?.Error ?? step.Note ?? string.Empty;
            bool blocked = step.Result == null
                || error.StartsWith("Blocked", StringComparison.Ordinal)
                || error.StartsWith("Repetitive action blocked", StringComparison.Ordinal);
            // A command's error starts with its exit-code line; the line after it says more.
            string why = error.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => !line.StartsWith("[Exit code:", StringComparison.Ordinal) && line != "[stderr]")
                ?? error;
            if (why.Length > 140)
                why = why[..140] + "…";
            return $"{(blocked ? BlockedMark : FailedMark)} {label}" + (why.Length > 0 ? $" - {why.Trim()}" : string.Empty);
        }

        public static void InitializeOrUpdateTracker(
            string trackerPath,
            string sessionTitle,
            string userGoal,
            IReadOnlyList<string>? completedSteps = null,
            IReadOnlyCollection<string>? touchedFiles = null,
            IReadOnlyList<AgentBackgroundTaskSnapshot>? backgroundTasks = null,
            string? latestTurnSummary = null,
            string? originalTask = null,
            IReadOnlyList<AgentTurnRecord>? earlierTurns = null,
            AgentPlan? plan = null)
        {
            if (string.IsNullOrWhiteSpace(trackerPath))
                return;

            string? dir = Path.GetDirectoryName(trackerPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            string cleanTitle = string.IsNullOrWhiteSpace(sessionTitle) ? "Workplace Session" : sessionTitle.Trim();
            sb.AppendLine($"{TrackerHeading} {cleanTitle}");
            sb.AppendLine();
            sb.AppendLine($"- **Last Updated:** {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            if (!string.IsNullOrEmpty(dir))
                sb.AppendLine($"- **Workspace:** `{dir}`");
            sb.AppendLine();

            // A follow-up such as "Is it done?" used to replace the objective outright, so the
            // tracker forgot what the task was the moment the user asked about it.
            if (!string.IsNullOrWhiteSpace(originalTask)
                && !string.Equals(originalTask.Trim(), (userGoal ?? string.Empty).Trim(), StringComparison.Ordinal))
            {
                sb.AppendLine("## Task");
                sb.AppendLine(originalTask.Trim());
                sb.AppendLine();
            }

            sb.AppendLine("## Current Objective");
            sb.AppendLine(string.IsNullOrWhiteSpace(userGoal) ? "_Pending user objective._" : userGoal.Trim());
            sb.AppendLine();

            if (earlierTurns != null && earlierTurns.Count > 0)
            {
                sb.AppendLine("## Earlier Turns");
                int number = Math.Max(0, earlierTurns.Count - 6);
                foreach (AgentTurnRecord turn in earlierTurns.TakeLast(6))
                {
                    number++;
                    string request = OneLine(turn.Request, 160);
                    string summary = (turn.Summary ?? string.Empty).Trim();
                    if (summary.Length > 700)
                        summary = summary[..700] + "…";
                    sb.AppendLine($"### Turn {number}: {request}");
                    sb.AppendLine($"_{turn.Steps} step(s){(turn.StoppedOnStepLimit ? ", stopped at the step limit" : "")}_");
                    sb.AppendLine();
                    sb.AppendLine(summary.Length == 0 ? "_No summary recorded._" : summary);
                    sb.AppendLine();
                }
            }

            // The agent's own checklist (update_plan), as it stands now.
            if (plan is { IsEmpty: false })
            {
                sb.AppendLine($"## Plan ({plan.CompletedCount}/{plan.Items.Count} done)");
                sb.AppendLine(plan.RenderMarkdown());
                sb.AppendLine();
            }

            sb.AppendLine("## Progress & Steps");
            if (completedSteps != null && completedSteps.Count > 0)
            {
                sb.AppendLine("`[x]` ran and succeeded. `[FAILED]` and `[BLOCKED]` did NOT happen.");
                foreach (string step in completedSteps.TakeLast(40))
                {
                    string clean = (step ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                    if (clean.Length > 0)
                        sb.AppendLine(IsMarked(clean) ? $"- {clean}" : $"- [x] {clean}");
                }
            }
            else
            {
                sb.AppendLine("- [ ] Initialized task tracker for this session.");
            }
            sb.AppendLine();

            sb.AppendLine("## Relevant & Modified Files");
            if (touchedFiles != null && touchedFiles.Count > 0)
            {
                foreach (string file in touchedFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    sb.AppendLine($"- `{file}`");
            }
            else
            {
                sb.AppendLine("- _None recorded yet._");
            }
            sb.AppendLine();

            if (backgroundTasks != null && backgroundTasks.Count > 0)
            {
                sb.AppendLine("## Background Tasks");
                foreach (AgentBackgroundTaskSnapshot task in backgroundTasks.Take(12))
                {
                    string status = task.IsRunning
                        ? $"running ({(int)Math.Round(task.Elapsed.TotalSeconds)}s, wake={task.WakeAfterSeconds}s)"
                        : task.WasStoppedByUser
                            ? "stopped"
                            : $"finished (exit={task.ExitCode?.ToString() ?? "0"})";
                    sb.AppendLine($"- `{task.Id}` **{task.Title}** — {status}");
                }
                sb.AppendLine();
            }

            sb.AppendLine("## Latest Turn Summary & Memory");
            sb.AppendLine(string.IsNullOrWhiteSpace(latestTurnSummary)
                ? "_Run in progress or awaiting model completion._"
                : latestTurnSummary.Trim());

            AtomicFileWriter.WriteAllText(trackerPath, sb.ToString());
        }

        private static string OneLine(string? text, int max)
        {
            string flat = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return flat.Length <= max ? flat : flat[..max] + "…";
        }

        public static string ReadTrackerForCompactionContext(string? trackerPath, int maxChars = 4000)
        {
            if (string.IsNullOrWhiteSpace(trackerPath) || !File.Exists(trackerPath))
                return string.Empty;

            try
            {
                string content = File.ReadAllText(trackerPath).Trim();
                if (content.Length == 0)
                    return string.Empty;

                if (content.Length > maxChars)
                    content = content[..maxChars] + "\n… [tracker truncated]";

                return $"[PERSISTENT TASK TRACKER (.md): {trackerPath}]\n{content}\n[/PERSISTENT TASK TRACKER]";
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
