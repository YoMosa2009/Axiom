using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Malx_AI.ComputerUse
{
    /// <summary>
    /// How Computer Use's voice mode reads what the user says and what it says back. Pure: no
    /// audio, no windows, so the rules are testable.
    /// </summary>
    public static class ComputerUseVoiceText
    {
        private static readonly string[] StopPhrases =
        {
            "stop", "stop it", "stop now", "stop stop", "cancel", "cancel it", "stop computer use", "stop working", "halt"
        };

        private static readonly string[] QuestionStarts =
        {
            "what", "why", "how", "where", "when", "which", "who", "is", "are", "was", "were", "do", "does", "did",
            "can you tell", "could you tell", "have you", "has it", "will you", "are you"
        };

        /// <summary>The words alone, lower case, no punctuation.</summary>
        public static string Normalize(string? text)
        {
            string letters = Regex.Replace((text ?? string.Empty).ToLowerInvariant(), @"[^\p{L}\p{N}\s]", " ");
            return Regex.Replace(letters, @"\s+", " ").Trim();
        }

        /// <summary>The user said "stop" (or the like) and nothing else: end the session at once.</summary>
        public static bool IsStopCommand(string? text)
        {
            string words = Normalize(text);
            return words.Length > 0 && StopPhrases.Contains(words);
        }

        /// <summary>
        /// A question about the work rather than more work. It is answered in the model's reply and
        /// never becomes a follow-up task of its own.
        /// </summary>
        public static bool IsQuestion(string? text)
        {
            string trimmed = (text ?? string.Empty).Trim();
            if (trimmed.EndsWith('?'))
                return true;
            string words = Normalize(trimmed);
            return words.Length > 0 && QuestionStarts.Any(start => words == start || words.StartsWith(start + " ", StringComparison.Ordinal))
                && !words.StartsWith("do this", StringComparison.Ordinal) && !words.StartsWith("do that", StringComparison.Ordinal);
        }

        /// <summary>What is read aloud: the first sentence or two, without markdown, capped for speech.</summary>
        public static string Speakable(string? text, int maxChars = 280)
        {
            string plain = Regex.Replace(text ?? string.Empty, @"[*_`#>\[\]]", string.Empty);
            plain = Regex.Replace(plain, @"https?://\S+", "a link");
            plain = Regex.Replace(plain, @"\s+", " ").Trim();
            if (plain.Length <= maxChars)
                return plain;
            int cut = plain.LastIndexOfAny(new[] { '.', '!', '?' }, maxChars);
            return cut > 40 ? plain[..(cut + 1)] : plain[..maxChars].TrimEnd() + "…";
        }
    }
}
