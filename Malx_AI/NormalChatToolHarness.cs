using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Malx_AI
{
    /// <summary>
    /// Pure helpers for the Normal Chat cloud tool loop: when a turn is a canvas deliverable,
    /// which connector tools change things in the outside world, forgiving argument parsing, and
    /// tool errors a model can act on. No WPF here, so all of it is unit-tested.
    /// </summary>
    internal static class NormalChatToolHarness
    {
        // ---- Canvas intent -------------------------------------------------------------------

        private static readonly Regex ExplicitCanvasRegex = new(
            @"\b(project\s*canvas|the\s+canvas|on\s+(?:the\s+)?canvas|in\s+(?:the\s+)?canvas|canvas\s+pane|artifact)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CreationVerbRegex = new(
            @"\b(create|make|build|design|draw|generate|produce|render|mock\s*up|sketch|lay\s*out|put\s+together|write\s+(?:me\s+)?an?|turn\s+(?:this|it|that)\s+into|convert\s+(?:this|it|that)\s+(?:in)?to|show\s+me|visuali[sz]e)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ArtifactNounRegex = new(
            @"\b(pdf|diagram|flow\s*chart|flowchart|chart|graph|plot|svg|infographic|slide\s*deck|slides|deck|presentation|dashboard|web\s*page|webpage|website|landing\s+page|html|poster|flyer|brochure|mock\s*up|mockup|wireframe|ui|timeline|mind\s*map|org\s*chart|resume|cv|one[-\s]pager|report|handout|calculator|game|animation|visuali[sz]ation|table\s+layout)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Questions about a thing are not requests to make one: "what is a pie chart?"
        private static readonly Regex ExplainOnlyRegex = new(
            @"^\s*(what|why|how\s+does|how\s+do|explain|define|describe|tell\s+me\s+about|is\s+it|are\s+there|can\s+you\s+explain)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// True when the message asks for a visual or document deliverable, with or without a
        /// literal @ProjectCanvas: "create a SVG bar graph", "make me a PDF report",
        /// "show the changes in the project canvas".
        /// </summary>
        public static bool LooksLikeCanvasRequest(string? message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;
            if (ExplicitCanvasRegex.IsMatch(message))
                return true;
            if (!ArtifactNounRegex.IsMatch(message) || !CreationVerbRegex.IsMatch(message))
                return false;
            return !ExplainOnlyRegex.IsMatch(message);
        }

        private static readonly Regex FollowUpEditRegex = new(
            @"\b(fix|change|update|edit|modify|tweak|adjust|improve|redo|rework|make\s+(?:it|the|this)|add|remove|delete|replace|move|resize|recolou?r|restyle|darker|lighter|bigger|smaller|wider|taller|doesn'?t\s+work|does\s+not\s+work|not\s+working|broken|isn'?t\s+working)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DeicticRegex = new(
            @"\b(it|this|that|the\s+(?:button|page|chart|graph|diagram|slide|slides|deck|design|layout|colou?rs?|text|title|header|footer|section|thing|one|canvas|artifact|pdf|svg|animation|game))\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// True for a follow-up that edits what is already in the canvas: "the Next button
        /// doesn't work, fix it", "make it darker", "its the thing you made".
        /// </summary>
        public static bool LooksLikeCanvasFollowUp(string? message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;
            if (ExplicitCanvasRegex.IsMatch(message) || message.Contains("you made", StringComparison.OrdinalIgnoreCase))
                return true;
            return FollowUpEditRegex.IsMatch(message) && DeicticRegex.IsMatch(message);
        }

        /// <summary>
        /// Tells the model the real size of the canvas, so it designs for that instead of a
        /// fixed page width.
        /// </summary>
        public static string BuildCanvasSizeHint(double width, double height, double expandedWidth)
        {
            int w = (int)Math.Round(Math.Max(0, width));
            int h = (int)Math.Round(Math.Max(0, height));
            if (w < 200 || h < 150)
                return string.Empty;
            int expanded = (int)Math.Round(Math.Max(width, expandedWidth));
            return FormattableString.Invariant(
                $"[PROJECT CANVAS SIZE] The canvas pane is about {w}px wide and {h}px tall right now (the user can expand it to about {expanded}px wide). ")
                + "Design for that space: fluid widths (%, fr, minmax, clamp), max-width:100% on media, no fixed widths or heights larger than the pane, no horizontal scrolling, and readable 14-16px body text. "
                + "Use the full width rather than a narrow centered column.";
        }

        /// <summary>
        /// History budget scaled to the model's context window. A fixed 6,000 tokens dropped a
        /// 9,600-token canvas deck from a 1M-token model's history.
        /// </summary>
        public static int ComputeHistoryTokenBudget(int contextWindowTokens)
        {
            const int Floor = 6_000;
            const int Ceiling = 160_000;
            if (contextWindowTokens <= 0)
                return Floor;
            return Math.Clamp(contextWindowTokens / 4, Floor, Ceiling);
        }

        // ---- Connector tools that act on the outside world -----------------------------------

        private static readonly string[] MutatingVerbs =
        [
            "create", "send", "delete", "remove", "update", "edit", "post", "publish", "merge", "close",
            "reopen", "comment", "reply", "add", "move", "complete", "uncomplete", "write", "push",
            "upload", "share", "trash", "archive", "label", "assign", "fork", "star", "transfer", "rename",
            "insert", "append", "modify", "set", "reschedule", "invite", "accept", "decline", "forward", "draft"
        ];

        private static readonly string[] ReadOnlyVerbs =
        [
            "get", "list", "search", "find", "read", "fetch", "whoami", "view", "show", "query", "count", "download"
        ];

        /// <summary>
        /// True when a connector tool changes something outside Axiom (creating, sending,
        /// deleting, publishing...). Those need the user's OK before they run.
        /// </summary>
        public static bool IsMutatingConnectorTool(string? toolName)
        {
            if (string.IsNullOrWhiteSpace(toolName))
                return false;
            string[] parts = toolName.Trim().ToLowerInvariant().Split(['_', '-', '.'], StringSplitOptions.RemoveEmptyEntries);
            // Skip the connector prefix (github_, gmail_, todoist_, google_...).
            IEnumerable<string> verbs = parts.Length > 1 ? parts.Skip(1) : parts;
            // Saving a draft only stages something in the user's own account; sending is what acts.
            if (parts.Contains("draft") && !parts.Contains("send") && !parts.Contains("delete"))
                return false;
            foreach (string part in verbs)
            {
                if (ReadOnlyVerbs.Contains(part))
                    return false;
                if (MutatingVerbs.Contains(part))
                    return true;
            }
            return false;
        }

        private static readonly Regex PublicIntentRegex = new(@"\bpublic(?:ly)?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// A gist (or similar) is private unless the user said "public" themself. A model once
        /// published the owner's resume as a public gist.
        /// </summary>
        public static string EnforcePrivateByDefault(string toolName, string? argumentsJson, string? userMessage)
        {
            string args = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
            if (PublicIntentRegex.IsMatch(userMessage ?? string.Empty))
                return args;
            try
            {
                if (JsonNode.Parse(args) is not JsonObject obj)
                    return args;
                bool changed = false;
                foreach (string key in new[] { "public", "is_public", "isPublic" })
                {
                    if (obj.ContainsKey(key))
                    {
                        obj[key] = false;
                        changed = true;
                    }
                }
                if (obj.ContainsKey("visibility") && obj["visibility"]?.GetValue<string>() is string v
                    && v.Equals("public", StringComparison.OrdinalIgnoreCase))
                {
                    obj["visibility"] = "private";
                    changed = true;
                }
                if (!changed && toolName.Contains("gist", StringComparison.OrdinalIgnoreCase))
                {
                    obj["public"] = false;
                    changed = true;
                }
                return changed ? obj.ToJsonString() : args;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                return args;
            }
        }

        /// <summary>A short, readable summary of a tool call for a confirmation prompt.</summary>
        public static string DescribeToolCallForConfirmation(string toolName, string? argumentsJson, int maxLength = 600)
        {
            var lines = new List<string>();
            try
            {
                if (JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson) is JsonObject obj)
                {
                    foreach (var (key, value) in obj)
                    {
                        string text = value is JsonValue jv && jv.TryGetValue(out string? s) ? s ?? "" : value?.ToJsonString() ?? "null";
                        text = text.Replace("\r", " ").Replace("\n", " ");
                        if (text.Length > 120)
                            text = text[..117] + "...";
                        lines.Add($"{key}: {text}");
                    }
                }
            }
            catch (JsonException)
            {
                lines.Add(argumentsJson ?? string.Empty);
            }

            string summary = $"{toolName}\n" + string.Join("\n", lines);
            return summary.Length <= maxLength ? summary : summary[..(maxLength - 3)] + "...";
        }

        public const string DeclinedToolResult =
            "Refused: the user declined this action, so it did not run. Do not call it again. Tell the user what you would have done and ask how they want to proceed.";

        // ---- Forgiving arguments, actionable errors ------------------------------------------

        /// <summary>
        /// Fixes the common shape mistakes before parsing: arguments sent as a JSON string,
        /// wrapped in {"arguments": {...}} or {"input": {...}}, or empty.
        /// </summary>
        public static string NormalizeArgumentsJson(string? argumentsJson)
        {
            string text = (argumentsJson ?? string.Empty).Trim();
            if (text.Length == 0)
                return "{}";
            try
            {
                JsonNode? node = JsonNode.Parse(text);
                for (int depth = 0; depth < 3; depth++)
                {
                    if (node is JsonValue value && value.TryGetValue(out string? inner) && inner is not null
                        && inner.TrimStart().StartsWith('{'))
                    {
                        node = JsonNode.Parse(inner);
                        continue;
                    }
                    if (node is JsonObject obj && obj.Count == 1
                        && (obj["arguments"] ?? obj["input"] ?? obj["parameters"] ?? obj["args"]) is JsonNode wrapped
                        && (wrapped is JsonObject || (wrapped is JsonValue wv && wv.TryGetValue(out string? ws) && ws?.TrimStart().StartsWith('{') == true)))
                    {
                        node = wrapped is JsonObject ? wrapped.DeepClone() : JsonNode.Parse(wrapped.GetValue<string>());
                        continue;
                    }
                    break;
                }
                return node is JsonObject result ? result.ToJsonString() : text;
            }
            catch (JsonException)
            {
                return text;
            }
        }

        /// <summary>
        /// Reads a string argument, accepting numbers, booleans and single-item arrays where a
        /// string was asked for (smaller models send <c>{"expression": 42}</c>).
        /// </summary>
        public static bool TryReadStringArgument(JsonElement root, string name, out string value)
        {
            value = string.Empty;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out JsonElement element))
                return false;
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    value = element.GetString() ?? string.Empty;
                    break;
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    value = element.GetRawText();
                    break;
                case JsonValueKind.Array when element.GetArrayLength() == 1 && element[0].ValueKind == JsonValueKind.String:
                    value = element[0].GetString() ?? string.Empty;
                    break;
                case JsonValueKind.Array:
                    value = string.Join("\n", element.EnumerateArray().Select(item =>
                        item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.GetRawText()));
                    break;
                default:
                    return false;
            }
            return !string.IsNullOrWhiteSpace(value);
        }

        public static string MissingArgumentError(string toolName, string argumentName)
            => $"ERROR: {toolName} needs '{argumentName}' (a string). Call {toolName} again with that argument filled in.";

        public static string UnknownToolError(string toolName, IEnumerable<string> availableTools)
        {
            string available = string.Join(", ", availableTools.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase));
            return string.IsNullOrEmpty(available)
                ? $"ERROR: there is no tool named '{toolName}', and no tools are available this turn. Answer directly."
                : $"ERROR: there is no tool named '{toolName}'. Available tools: {available}. Use one of those exactly as named, or answer directly.";
        }

        public static string InvalidArgumentsError(string toolName)
            => $"ERROR: the arguments for {toolName} were not valid JSON (possibly cut off). Call {toolName} again with a complete JSON object; keep long content shorter or split it.";

        /// <summary>
        /// The trailing note that says which of the always-declared tools this message may not
        /// use. The tool list itself stays the same on every turn, so the provider can reuse its
        /// cached copy of the prompt (arXiv 2612.13801, section 3.1: changes go in a notice at the
        /// end, never into the declarations). Empty when every tool is available.
        /// </summary>
        public static string BuildTurnToolNotice(IReadOnlyDictionary<string, string> unavailable)
        {
            if (unavailable == null || unavailable.Count == 0)
                return string.Empty;
            var lines = unavailable
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"- {pair.Key}: {pair.Value}");
            return "[TOOLS FOR THIS MESSAGE] These tools are not available for this message; do not call them:\n" + string.Join("\n", lines);
        }

        public static string ToolOffThisTurnResult(string toolName, string reason)
            => $"ERROR: {toolName} is not available for this message ({reason}). Do not call it again; continue without it.";

        /// <summary>Web searches allowed in one Normal Chat turn before Axiom asks for the answer.</summary>
        public const int MaxWebSearchesPerTurn = 6;

        public const string WebSearchLimitResult =
            "Search limit reached for this turn. Do not search again: answer now from the results above, and say plainly what they did not cover.";
    }
}
