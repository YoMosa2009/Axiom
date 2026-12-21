using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Malx_AI
{
    /// <summary>
    /// The rules a user has set earlier in a conversation ("don't use tables", "keep it under
    /// 200 words", "only use Python"), gathered into one short block sent with every turn.
    /// History selection and compaction drop old turns, and with them those rules, so a model
    /// that followed them for ten turns forgets them on the eleventh. The paper this follows
    /// (arXiv 2612.13801, section 3.4) keeps a ledger of corrections and constraints, newest
    /// wins, capped near 500 tokens. Pure, so the test project can link it.
    /// </summary>
    public static class ConstraintLedger
    {
        public const int DefaultMaxChars = 1600;
        public const int MaxItemChars = 220;

        // Words that make a sentence a standing instruction rather than a request for this turn.
        private static readonly Regex RuleMarker = new(
            @"\b(don'?t|do not|never|always|must|mustn'?t|only|make sure|ensure|keep|without|avoid|stop|no more than|at most|at least|instead of|rather than|from now on|going forward|every time|each time|remember|prefer|i want you to|please use|use only|not allowed)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Turn-specific phrasing ("make sure this compiles") that is not a standing rule.
        private static readonly Regex OneOffMarker = new(
            @"^\s*(can you|could you|would you|what|why|how|when|where|who|is it|are there|did you)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SentenceSplit = new(@"(?<=[.!?;])\s+|\r?\n+", RegexOptions.Compiled);
        private static readonly Regex Words = new(@"[a-z0-9']+", RegexOptions.Compiled);
        private static readonly Regex CodeBlock = new(@"```[\s\S]*?```", RegexOptions.Compiled);

        private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
        {
            "the", "a", "an", "to", "of", "and", "or", "in", "on", "for", "it", "is", "be", "you", "your", "me", "my",
            "i", "please", "this", "that", "with", "any", "use", "do", "don't", "dont", "not", "never", "always", "only",
            "must", "keep", "make", "sure", "no", "avoid", "stop", "without",
            "actually", "instead", "now", "from", "also", "just", "really", "still", "again", "anymore", "all", "ok", "okay"
        };

        /// <summary>The standing-rule sentences in one user message, in order.</summary>
        public static List<string> Extract(string? userMessage)
        {
            var rules = new List<string>();
            if (string.IsNullOrWhiteSpace(userMessage))
                return rules;

            string text = CodeBlock.Replace(userMessage, " ");
            foreach (string raw in SentenceSplit.Split(text))
            {
                string sentence = Regex.Replace(raw, @"\s+", " ").Trim().TrimStart('-', '*', '•', ' ');
                if (sentence.Length < 8 || sentence.EndsWith('?'))
                    continue;
                if (!RuleMarker.IsMatch(sentence) || OneOffMarker.IsMatch(sentence))
                    continue;
                if (sentence.Length > MaxItemChars)
                    sentence = sentence[..(MaxItemChars - 1)].TrimEnd() + "…";
                rules.Add(sentence);
            }
            return rules;
        }

        /// <summary>
        /// The ledger for a conversation: rules from every earlier user message, oldest first,
        /// with repeats dropped and a later rule on the same subject replacing an earlier one.
        /// When over <paramref name="maxChars"/>, the oldest rules go first.
        /// </summary>
        public static List<string> Build(IEnumerable<string?> userMessagesOldestFirst, int maxChars = DefaultMaxChars)
        {
            var ledger = new List<(string Text, HashSet<string> Topic)>();
            foreach (string? message in userMessagesOldestFirst ?? [])
            {
                foreach (string rule in Extract(message))
                {
                    HashSet<string> topic = TopicWords(rule);
                    // A newer statement on the same subject supersedes the older one, whichever
                    // way it points: "use tables" after "don't use tables" means tables again.
                    ledger.RemoveAll(existing => Similar(existing.Topic, topic)
                        || string.Equals(Normalize(existing.Text), Normalize(rule), StringComparison.Ordinal));
                    ledger.Add((rule, topic));
                }
            }

            var kept = new List<string>();
            int used = 0;
            for (int i = ledger.Count - 1; i >= 0; i--)
            {
                int cost = ledger[i].Text.Length + 3;
                if (used + cost > maxChars)
                    break;
                used += cost;
                kept.Add(ledger[i].Text);
            }
            kept.Reverse();
            return kept;
        }

        /// <summary>The block sent with a turn, or an empty string when there are no rules.</summary>
        public static string Render(IReadOnlyList<string> rules)
        {
            if (rules == null || rules.Count == 0)
                return string.Empty;
            var builder = new StringBuilder();
            builder.AppendLine("[USER'S STANDING INSTRUCTIONS] Rules the user gave earlier in this conversation. Keep following them unless the current message changes them:");
            foreach (string rule in rules)
                builder.Append("- ").AppendLine(rule);
            return builder.ToString().TrimEnd();
        }

        public static string BuildBlock(IEnumerable<string?> earlierUserMessagesOldestFirst, int maxChars = DefaultMaxChars)
            => Render(Build(earlierUserMessagesOldestFirst, maxChars));

        private static HashSet<string> TopicWords(string rule) =>
            Words.Matches(rule.ToLowerInvariant())
                .Select(m => m.Value)
                .Where(w => w.Length > 2 && !StopWords.Contains(w))
                .ToHashSet(StringComparer.Ordinal);

        private static bool Similar(HashSet<string> a, HashSet<string> b)
        {
            if (a.Count == 0 || b.Count == 0)
                return false;
            int shared = a.Count(b.Contains);
            int union = a.Count + b.Count - shared;
            // Short rules ("no tables" / "use tables") share one word out of one; long ones
            // need most of their subject in common before one replaces the other.
            return shared > 0 && (double)shared / union >= 0.6;
        }

        private static string Normalize(string text) =>
            string.Join(' ', Words.Matches(text.ToLowerInvariant()).Select(m => m.Value));
    }
}
