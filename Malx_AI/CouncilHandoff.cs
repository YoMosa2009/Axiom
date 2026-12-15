using System;
using System.Collections.Generic;
using System.Text;

namespace Malx_AI
{
    /// <summary>
    /// The fixed parts of what one council stage hands the next, following the subtask contract
    /// of arXiv 2612.13801 (section 3.4): the goal, when the work counts as done, the user's own
    /// words, the user's standing rules, and the previous stage's report capped so one long
    /// plan or review cannot crowd out everything else. Pure, so the test project can link it.
    /// </summary>
    public static class CouncilHandoff
    {
        /// <summary>About 4,000 tokens: the paper's cap for a report handed between stages.</summary>
        public const int MaxReportChars = 12_000;

        /// <summary>About 800 tokens kept from each end of a report that is over the cap.</summary>
        public const int ReportKeepEachEndChars = 2_400;

        public const int MaxExactWordsChars = 6_000;

        /// <summary>
        /// A report short enough to pass whole, or its start and end with a note of what was
        /// left out. Plans put the steps first and reviews put the verdict last, so both ends
        /// carry the parts the next stage needs most.
        /// </summary>
        public static string CapReport(string? report, int maxChars = MaxReportChars, int keepEachEnd = ReportKeepEachEndChars)
        {
            string text = report ?? string.Empty;
            if (text.Length <= maxChars)
                return text;

            keepEachEnd = Math.Max(1, Math.Min(keepEachEnd, maxChars / 2));
            string head = text[..keepEachEnd];
            string tail = text[^keepEachEnd..];
            int omitted = text.Length - head.Length - tail.Length;
            return head.TrimEnd()
                + $"\n\n[... {omitted:N0} characters from the middle of this report left out to keep the handoff short ...]\n\n"
                + tail.TrimStart();
        }

        /// <summary>When the stage's work counts as finished, in one line.</summary>
        public static string DoneWhen(int acceptanceCheckCount, string deliverable)
        {
            string what = string.IsNullOrWhiteSpace(deliverable) ? "the deliverable" : "the deliverable above";
            return acceptanceCheckCount > 0
                ? $"DONE WHEN: {what} is complete and every acceptance check (A1-A{acceptanceCheckCount}) passes. Not before; and stop once it is."
                : $"DONE WHEN: {what} is complete and answers the user's request in full.";
        }

        /// <summary>
        /// The user's request word for word, when the GOAL line is not already that: the goal is
        /// shortened and can have the objective added, and a stage that only sees the paraphrase
        /// loses details the user spelled out. Empty when the goal already is the request.
        /// </summary>
        public static string ExactWords(string? userPrompt, string? goal, int maxChars = MaxExactWordsChars)
        {
            string words = (userPrompt ?? string.Empty).Trim();
            if (words.Length == 0)
                return string.Empty;
            if (string.Equals(Collapse(words), Collapse(goal), StringComparison.Ordinal))
                return string.Empty;

            string body = words.Length <= maxChars ? words : CapReport(words, maxChars, maxChars / 2 - 100);
            return "USER'S EXACT WORDS (these win over any summary above):\n<<<\n" + body + "\n>>>";
        }

        private static string Collapse(string? text)
        {
            var builder = new StringBuilder();
            bool space = false;
            foreach (char c in text ?? string.Empty)
            {
                if (char.IsWhiteSpace(c))
                {
                    space = builder.Length > 0;
                    continue;
                }
                if (space)
                    builder.Append(' ');
                builder.Append(c);
                space = false;
            }
            return builder.ToString();
        }
    }
}
