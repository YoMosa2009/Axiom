using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Malx_AI.ComputerUse
{
    /// <summary>
    /// Which named controls the model is shown each turn. The window can expose far more than fit
    /// in a prompt (Paint has 125), and a fixed cut by control type dropped exactly what tasks ask
    /// for: Paint's colour swatches and its File menu never reached the model, which then guessed
    /// coordinates or zoomed the canvas instead (measured across models, 2026-12-16). Controls
    /// named in the task come first; the rest fill the remaining room in the catalog's own order.
    /// Pure: testable without a desktop.
    /// </summary>
    public static class ComputerUseTargetSelection
    {
        public const int DefaultMax = 48;

        private static readonly Dictionary<string, string> Synonyms = new(StringComparer.OrdinalIgnoreCase)
        {
            ["colour"] = "color",
            ["colours"] = "color",
            ["colors"] = "color",
            ["grey"] = "gray",
            ["bin"] = "delete",
            ["trash"] = "delete",
        };

        private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "for", "with", "into", "onto", "then", "that", "this", "from", "click", "select", "choose",
            "pick", "open", "press", "use", "tool", "button", "menu", "turn", "set", "make", "draw", "type", "write",
            "app", "window", "page", "screen", "please", "now", "on", "off", "a", "an", "to", "of", "in", "it", "its"
        };

        public static IReadOnlyList<ComputerUseUiTarget> Select(IReadOnlyList<ComputerUseUiTarget> targets, string? taskText, int max = DefaultMax)
        {
            if (targets.Count <= max)
                return targets;

            HashSet<string> wanted = Words(taskText).Where(w => !StopWords.Contains(w)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var relevant = new List<(ComputerUseUiTarget Target, int Score, int Order)>();
            for (int i = 0; i < targets.Count; i++)
            {
                int score = Score(targets[i], wanted);
                if (score > 0)
                    relevant.Add((targets[i], score, i));
            }

            var chosen = relevant
                .OrderByDescending(r => r.Score)
                .ThenBy(r => r.Order)
                .Take(max / 2)
                .Select(r => r.Target)
                .ToList();
            var taken = new HashSet<ComputerUseUiTarget>(chosen);
            foreach (ComputerUseUiTarget target in targets)
            {
                if (chosen.Count >= max)
                    break;
                if (taken.Add(target))
                    chosen.Add(target);
            }

            // Back in the catalog's order, so the list still reads top to bottom.
            var order = targets.Select((t, i) => (t, i)).ToDictionary(p => p.t, p => p.i);
            return chosen.OrderBy(t => order[t]).ToList();
        }

        private static int Score(ComputerUseUiTarget target, HashSet<string> wanted)
        {
            if (wanted.Count == 0)
                return 0;
            var nameWords = Words(target.Name).ToList();
            if (nameWords.Count == 0)
                return 0;
            int hits = nameWords.Count(wanted.Contains);
            if (hits == 0)
                return 0;
            // "Red" for "choose red" beats "Dark red"; a name made only of wanted words is exact.
            return hits * 10 + (hits == nameWords.Count ? 5 : 0);
        }

        private static IEnumerable<string> Words(string? text)
        {
            foreach (Match match in Regex.Matches(text ?? string.Empty, @"[\p{L}\p{N}]+"))
            {
                string word = match.Value.ToLowerInvariant();
                if (Synonyms.TryGetValue(word, out string? canonical))
                    word = canonical;
                if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal))
                    word = word[..^1];
                yield return word;
            }
        }
    }
}
