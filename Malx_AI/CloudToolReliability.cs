using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Malx_AI
{
    public enum CloudToolOutcome
    {
        Ok,
        InvalidArguments,
        MissingArgument,
        UnknownTool,
        Failed
    }

    /// <summary>
    /// How often each cloud model gets each tool wrong, kept across sessions, and the short
    /// reminders that come from it. The local ledger (<see cref="ToolReliabilityLedger"/>)
    /// gates local models; cloud models had nothing, so a model that kept sending broken
    /// arguments to the same tool was never told. Pure apart from an optional JSON file, so the
    /// test project can link it. Every method is exception-safe.
    /// </summary>
    public static class CloudToolReliability
    {
        public sealed class ToolStats
        {
            public int Calls { get; set; }
            public int InvalidArguments { get; set; }
            public int MissingArguments { get; set; }
            public int UnknownTool { get; set; }
            public int Failed { get; set; }
            public string? LastUnknownName { get; set; }
        }

        /// <summary>Calls on record before a model's habits produce a reminder.</summary>
        public const int MinCallsForHint = 4;

        /// <summary>Share of calls with a formation error (bad JSON, missing argument) that earns a reminder.</summary>
        public const double HintErrorRate = 0.25;

        public const int MaxHints = 3;

        private static readonly object Gate = new();
        private static Dictionary<string, ToolStats> _stats = new(StringComparer.Ordinal);
        private static string? _path;
        private static bool _loaded;

        /// <summary>Where the record is kept. Without a path it lives in memory only.</summary>
        public static void UseStoragePath(string? path)
        {
            lock (Gate)
            {
                _path = path;
                _loaded = false;
                _stats = new Dictionary<string, ToolStats>(StringComparer.Ordinal);
            }
        }

        /// <summary>Reads an outcome from the text a tool call returned to the model.</summary>
        public static CloudToolOutcome Classify(string? toolResult)
        {
            string text = (toolResult ?? string.Empty).TrimStart();
            if (text.StartsWith("ERROR: the arguments for", StringComparison.Ordinal))
                return CloudToolOutcome.InvalidArguments;
            if (text.StartsWith("ERROR: there is no tool named", StringComparison.Ordinal))
                return CloudToolOutcome.UnknownTool;
            if (text.StartsWith("ERROR:", StringComparison.Ordinal) && text.Contains(" needs '", StringComparison.Ordinal))
                return CloudToolOutcome.MissingArgument;
            if (text.StartsWith("Tool execution failed", StringComparison.OrdinalIgnoreCase))
                return CloudToolOutcome.Failed;
            return CloudToolOutcome.Ok;
        }

        public static void Record(string? modelId, string? toolName, CloudToolOutcome outcome)
        {
            try
            {
                string model = Normalize(modelId);
                string tool = Normalize(toolName);
                if (model.Length == 0 || tool.Length == 0)
                    return;

                lock (Gate)
                {
                    EnsureLoaded();
                    // An invented tool name is filed under the model, not the made-up name, so
                    // one model cannot grow the file without limit.
                    string key = model + "|" + (outcome == CloudToolOutcome.UnknownTool ? "(unknown)" : tool);
                    if (!_stats.TryGetValue(key, out ToolStats? stats))
                        _stats[key] = stats = new ToolStats();

                    stats.Calls++;
                    switch (outcome)
                    {
                        case CloudToolOutcome.InvalidArguments: stats.InvalidArguments++; break;
                        case CloudToolOutcome.MissingArgument: stats.MissingArguments++; break;
                        case CloudToolOutcome.UnknownTool: stats.UnknownTool++; stats.LastUnknownName = Clip(toolName, 60); break;
                        case CloudToolOutcome.Failed: stats.Failed++; break;
                    }
                    Save();
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Up to <see cref="MaxHints"/> one-line reminders about tools this model often calls
        /// wrongly, or an empty string. Only formation errors count: a failure the tool itself
        /// reports (a site that is down) is not the model's habit.
        /// </summary>
        public static string BuildHints(string? modelId, IReadOnlyCollection<string>? offeredTools = null)
        {
            try
            {
                string model = Normalize(modelId);
                if (model.Length == 0)
                    return string.Empty;

                List<(string Tool, ToolStats Stats)> rows;
                lock (Gate)
                {
                    EnsureLoaded();
                    rows = _stats
                        .Where(pair => pair.Key.StartsWith(model + "|", StringComparison.Ordinal))
                        .Select(pair => (pair.Key[(model.Length + 1)..], pair.Value))
                        .ToList();
                }

                var hints = new List<(double Rate, string Line)>();
                foreach ((string tool, ToolStats stats) in rows)
                {
                    if (stats.Calls < MinCallsForHint)
                        continue;

                    if (tool == "(unknown)")
                    {
                        hints.Add((1.0, $"- You have called tools that do not exist (last: '{stats.LastUnknownName}'). Use only the tools listed for this turn, exactly as named."));
                        continue;
                    }

                    if (offeredTools != null && !offeredTools.Contains(tool, StringComparer.OrdinalIgnoreCase))
                        continue;

                    int formation = stats.InvalidArguments + stats.MissingArguments;
                    double rate = (double)formation / stats.Calls;
                    if (rate < HintErrorRate)
                        continue;

                    string what = stats.InvalidArguments >= stats.MissingArguments
                        ? "send its arguments as one complete JSON object, with every required field, and keep long text short enough to fit"
                        : "fill in every required argument; none of them may be empty";
                    hints.Add((rate, $"- {tool}: {Math.Round(rate * 100)}% of your past calls were malformed. When you call it, {what}."));
                }

                if (hints.Count == 0)
                    return string.Empty;

                var builder = new StringBuilder("[TOOL HABITS] From your earlier calls in this app:\n");
                foreach ((_, string line) in hints.OrderByDescending(h => h.Rate).Take(MaxHints))
                    builder.AppendLine(line);
                return builder.ToString().TrimEnd();
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>The stats on record for one model and tool, for tests and diagnostics.</summary>
        public static ToolStats? Get(string modelId, string toolName)
        {
            lock (Gate)
            {
                EnsureLoaded();
                return _stats.TryGetValue(Normalize(modelId) + "|" + Normalize(toolName), out ToolStats? stats) ? stats : null;
            }
        }

        private static string Normalize(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();

        private static string Clip(string? value, int max)
        {
            string text = (value ?? string.Empty).Trim();
            return text.Length <= max ? text : text[..max];
        }

        private static void EnsureLoaded()
        {
            if (_loaded)
                return;
            _loaded = true;
            if (string.IsNullOrWhiteSpace(_path) || !File.Exists(_path))
                return;
            try
            {
                Dictionary<string, ToolStats>? stored = JsonSerializer.Deserialize<Dictionary<string, ToolStats>>(File.ReadAllText(_path));
                if (stored != null)
                    _stats = new Dictionary<string, ToolStats>(stored, StringComparer.Ordinal);
            }
            catch
            {
                // A damaged file starts the record again rather than breaking a turn.
            }
        }

        private static void Save()
        {
            if (string.IsNullOrWhiteSpace(_path))
                return;
            try
            {
                string directory = Path.GetDirectoryName(_path)!;
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                string temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(_stats));
                File.Move(temp, _path, overwrite: true);
            }
            catch
            {
            }
        }
    }
}
