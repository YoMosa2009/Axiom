using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Malx_AI
{
    /// <summary>
    /// Decides whether connector tools are sent with every request or loaded only when needed,
    /// and finds the ones that fit a request. With every connector connected the tool list can
    /// outgrow what a small-window model has room for, and every request pays for all of it.
    /// Following arXiv 2612.13801 (section 3.1): send tools inline while they fit in a share of
    /// the window, otherwise send a short catalog plus a search tool and one call tool, so the
    /// list stays the same on every request and the prompt cache keeps working. Pure.
    /// </summary>
    public static class ConnectorToolCatalog
    {
        public sealed record Tool(string Name, string Description, string ParametersJson, string Group);

        public sealed record Match(Tool Tool, double Score);

        public const string SearchToolName = "connector_tool_search";
        public const string CallToolName = "connector_call";

        /// <summary>Hard ceilings from the paper: past either, tools load on demand.</summary>
        public const int MaxInlineTokens = 27_500;
        public const int MaxInlineTools = 64;

        /// <summary>Share of the context window connector tools may take when sent inline.</summary>
        public const double InlineWindowShare = 0.15;

        public const int DefaultSearchResults = 5;

        public static int EstimateTokens(Tool tool) =>
            (tool.Name.Length + tool.Description.Length + tool.ParametersJson.Length + 30 + 2) / 3;

        /// <summary>True when the connector tools are too many or too large to send every time.</summary>
        public static bool ShouldDefer(IReadOnlyCollection<Tool> tools, int contextWindowTokens)
        {
            if (tools == null || tools.Count == 0)
                return false;
            if (tools.Count > MaxInlineTools)
                return true;

            int budget = MaxInlineTokens;
            if (contextWindowTokens > 0)
                budget = Math.Min(budget, (int)(contextWindowTokens * InlineWindowShare));
            return tools.Sum(EstimateTokens) > budget;
        }

        /// <summary>Tools in a fixed order, so the same set always produces the same request.</summary>
        public static List<Tool> Stable(IEnumerable<Tool> tools) =>
            (tools ?? []).OrderBy(t => t.Group, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>
        /// A short list of what is available, grouped by connector, for the turn's context:
        /// enough for the model to know a search will find something.
        /// </summary>
        public static string BuildCatalog(IEnumerable<Tool> tools, int maxChars = 6000)
        {
            var builder = new StringBuilder();
            builder.AppendLine("[CONNECTOR TOOLS] Your connected apps have more tools than are listed directly. "
                + $"Call {SearchToolName} with what you want to do to get the exact tool and its arguments, "
                + $"then run it with {CallToolName}. Available by app:");
            foreach (IGrouping<string, Tool> group in Stable(tools).GroupBy(t => t.Group, StringComparer.OrdinalIgnoreCase))
            {
                string line = "- " + group.Key + ": " + string.Join(", ", group.Select(t => t.Name));
                if (builder.Length + line.Length > maxChars)
                {
                    builder.AppendLine("- (more: search to find them)");
                    break;
                }
                builder.AppendLine(line);
            }
            return builder.ToString().TrimEnd();
        }

        private static readonly Regex TokenRegex = new(@"[a-z0-9]+", RegexOptions.Compiled);

        internal static List<string> Tokenize(string? text) =>
            TokenRegex.Matches((text ?? string.Empty).ToLowerInvariant())
                .Select(m => Stem(m.Value))
                .Where(t => t.Length > 1)
                .ToList();

        // Enough stemming that "emails" finds "email" and "drafting" finds "draft".
        private static string Stem(string word)
        {
            if (word.Length > 5 && word.EndsWith("ing", StringComparison.Ordinal)) return word[..^3];
            if (word.Length > 4 && word.EndsWith("es", StringComparison.Ordinal) && !word.EndsWith("ses", StringComparison.Ordinal)) return word[..^1];
            if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal)) return word[..^1];
            if (word.Length > 4 && word.EndsWith("ed", StringComparison.Ordinal)) return word[..^2];
            return word;
        }

        /// <summary>
        /// BM25 over each tool's name (counted three times, since names are the strongest
        /// signal), connector, description and parameters. Returns the best matches first.
        /// </summary>
        public static List<Match> Search(IReadOnlyList<Tool> tools, string? query, int maxResults = DefaultSearchResults)
        {
            List<string> queryTerms = Tokenize(query).Distinct(StringComparer.Ordinal).ToList();
            if (tools == null || tools.Count == 0 || queryTerms.Count == 0)
                return [];

            var docs = tools.Select(tool =>
            {
                var terms = new List<string>();
                List<string> nameTerms = Tokenize(tool.Name.Replace('_', ' '));
                for (int i = 0; i < 3; i++)
                    terms.AddRange(nameTerms);
                terms.AddRange(Tokenize(tool.Group));
                terms.AddRange(Tokenize(tool.Description));
                terms.AddRange(Tokenize(tool.ParametersJson));
                return (Tool: tool, Terms: terms);
            }).ToList();

            double avgLength = docs.Average(d => (double)d.Terms.Count);
            int n = docs.Count;
            var documentFrequency = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var doc in docs)
                foreach (string term in doc.Terms.Distinct(StringComparer.Ordinal))
                    documentFrequency[term] = documentFrequency.GetValueOrDefault(term) + 1;

            const double k1 = 1.2, b = 0.75;
            var matches = new List<Match>();
            foreach (var doc in docs)
            {
                var frequencies = doc.Terms.GroupBy(t => t, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                double score = 0;
                foreach (string term in queryTerms)
                {
                    if (!frequencies.TryGetValue(term, out int tf))
                        continue;
                    int df = documentFrequency[term];
                    double idf = Math.Log(1 + (n - df + 0.5) / (df + 0.5));
                    score += idf * tf * (k1 + 1) / (tf + k1 * (1 - b + b * doc.Terms.Count / Math.Max(1, avgLength)));
                }
                if (score > 0)
                    matches.Add(new Match(doc.Tool, score));
            }

            return matches
                .OrderByDescending(m => m.Score)
                .ThenBy(m => m.Tool.Name, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Max(1, maxResults))
                .ToList();
        }

        /// <summary>What the search tool returns to the model: each match with its full schema.</summary>
        public static string FormatSearchResult(IReadOnlyList<Match> matches, string? query)
        {
            if (matches.Count == 0)
                return $"No connector tool matched \"{query}\". Try other words (for example the app's name and the action), or answer without one.";

            var builder = new StringBuilder();
            builder.AppendLine($"Connector tools for \"{query}\", best first. Run one with {CallToolName}, passing its name and an arguments object that follows its parameters:");
            foreach (Match match in matches)
            {
                builder.AppendLine();
                builder.Append("name: ").AppendLine(match.Tool.Name);
                builder.Append("app: ").AppendLine(match.Tool.Group);
                builder.Append("does: ").AppendLine(match.Tool.Description);
                builder.Append("parameters: ").AppendLine(match.Tool.ParametersJson);
            }
            return builder.ToString().TrimEnd();
        }
    }
}
