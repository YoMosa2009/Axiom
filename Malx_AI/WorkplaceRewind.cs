using System;
using System.Collections.Generic;
using System.Linq;
using Malx_AI.Agent;

namespace Malx_AI
{
    /// <summary>What a rewind puts back: the conversation, the files, or both.</summary>
    public enum RewindScope
    {
        FilesAndConversation,
        ConversationOnly,
        FilesOnly
    }

    /// <summary>What undoing several runs did, newest first.</summary>
    public sealed record RewindFileResult(
        IReadOnlyList<string> Restored,
        IReadOnlyList<string> Removed,
        IReadOnlyList<string> Skipped,
        IReadOnlyList<string> MissingCheckpoints,
        int RunsUndone);

    /// <summary>
    /// Checkpoints and rewind for Workplace: every user message that started an Agent Access run
    /// carries that run's undo record. Rewinding to a message undoes that run and every later one,
    /// newest first, so each record finds the files as it left them (Claude Code's per-file
    /// backups, with Copilot CLI's rule that a file the user changed since is left alone). Pure.
    /// </summary>
    public static class WorkplaceRewind
    {
        /// <summary>
        /// The run records to undo, newest first, for a rewind to the message at
        /// <paramref name="targetIndex"/> (it and everything after it).
        /// </summary>
        public static IReadOnlyList<string> JournalsToUndo(IReadOnlyList<string?> checkpointRootsInChatOrder, int targetIndex)
        {
            var roots = new List<string>();
            if (targetIndex < 0)
                return roots;
            for (int i = checkpointRootsInChatOrder.Count - 1; i >= targetIndex; i--)
            {
                string? root = checkpointRootsInChatOrder[i];
                if (!string.IsNullOrWhiteSpace(root) && !roots.Contains(root, StringComparer.OrdinalIgnoreCase))
                    roots.Add(root);
            }
            return roots;
        }

        /// <summary>
        /// Undoes the runs newest first. A record that is gone (pruned after two weeks) or already
        /// undone is reported, not guessed at.
        /// </summary>
        public static RewindFileResult UndoNewestFirst(IReadOnlyList<string> rootsNewestFirst, Func<string, AgentRunJournal?> load)
        {
            var restored = new List<string>();
            var removed = new List<string>();
            var skipped = new List<string>();
            var missing = new List<string>();
            int runs = 0;
            foreach (string root in rootsNewestFirst)
            {
                AgentRunJournal? journal = load(root);
                if (journal == null)
                {
                    missing.Add(root);
                    continue;
                }
                if (journal.IsUndone || !journal.IsSealed)
                    continue;

                AgentUndoResult result = journal.Undo();
                runs++;
                restored.AddRange(result.Restored.Where(p => !restored.Contains(p, StringComparer.OrdinalIgnoreCase)));
                removed.AddRange(result.Removed);
                skipped.AddRange(result.Skipped);
            }

            // A file an older run created and a newer one edited is "restored" then "removed":
            // report where it ended up.
            restored.RemoveAll(p => removed.Contains(p, StringComparer.OrdinalIgnoreCase));
            return new RewindFileResult(restored, removed, skipped, missing, runs);
        }

        /// <summary>The note the user sees after a rewind, and the model reads in the history.</summary>
        public static string Describe(RewindScope scope, RewindFileResult? files, string? messagePreview)
        {
            var parts = new List<string>();
            string where = string.IsNullOrWhiteSpace(messagePreview) ? "an earlier message" : $"before \"{Preview(messagePreview, 60)}\"";
            if (scope == RewindScope.ConversationOnly)
                return $"Rewound the conversation to {where}. Files were left as they are.";

            if (files == null || files.RunsUndone == 0 && files.MissingCheckpoints.Count == 0)
            {
                parts.Add(scope == RewindScope.FilesOnly
                    ? "No agent file changes after that message to put back."
                    : $"Rewound the conversation to {where}. No agent file changes after it to put back.");
                return string.Join(" ", parts);
            }

            var done = new List<string>();
            if (files.Restored.Count > 0)
                done.Add($"put back {files.Restored.Count} file{(files.Restored.Count == 1 ? "" : "s")}");
            if (files.Removed.Count > 0)
                done.Add($"removed {files.Removed.Count} file{(files.Removed.Count == 1 ? "" : "s")} the agent created");
            string head = scope == RewindScope.FilesOnly
                ? $"Restored files to {where}"
                : $"Rewound to {where}";
            var text = new System.Text.StringBuilder(head);
            text.Append(done.Count > 0 ? ": " + string.Join(" and ", done) + "." : ": nothing needed changing.");
            if (scope == RewindScope.FilesOnly)
                text.Append(" The conversation is unchanged.");
            if (files.Skipped.Count > 0)
            {
                text.Append("\n\nLeft as they are:");
                foreach (string s in files.Skipped.Take(8))
                    text.Append("\n- ").Append(s);
                if (files.Skipped.Count > 8)
                    text.Append($"\n- and {files.Skipped.Count - 8} more");
            }
            if (files.MissingCheckpoints.Count > 0)
                text.Append($"\n\n{files.MissingCheckpoints.Count} older run{(files.MissingCheckpoints.Count == 1 ? "'s" : "s'")} backups were already cleaned up (Axiom keeps them for two weeks), so those files were not changed.");
            text.Append("\n\nThe versions the agent wrote are kept in each run's \"undone\" folder under AgentBackups.");
            return text.ToString();
        }

        public static string Preview(string text, int max)
        {
            string clean = System.Text.RegularExpressions.Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
            return clean.Length <= max ? clean : clean[..(max - 1)].TrimEnd() + "…";
        }
    }
}
