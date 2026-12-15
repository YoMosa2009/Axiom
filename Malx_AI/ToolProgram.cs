using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Malx_AI
{
    /// <summary>
    /// Several tool calls sent as one short program: a list of steps that run in order, where a
    /// later step can use an earlier step's result. One model request instead of one per call,
    /// following the programmatic tool calls of arXiv 2612.13801 (section 3.3: 23% fewer
    /// tokens, 28% fewer requests). A list of steps rather than code, so nothing new can run:
    /// each step is an ordinary tool call, only tools that look things up are allowed, and the
    /// program stops at the first step that fails, reporting what ran. Pure.
    /// </summary>
    public static class ToolProgram
    {
        public const string ToolName = "run_tool_steps";
        public const int MaxSteps = 6;
        public const int DefaultMaxCharsPerStep = 4000;
        public const int MaxSubstitutedChars = 1500;

        public sealed record Step(string Tool, string ArgumentsJson);

        public sealed record StepResult(bool Ok, string Text);

        public static string Description(IEnumerable<string> allowedTools) =>
            "Run up to " + MaxSteps + " look-up tool calls in one go, in order, and get all their results back at once. "
            + "Use it when you already know several calls you need, including when a later call needs an earlier result: "
            + "write {{step1}} in an argument for step 1's whole result, or {{step1.line1}} for its first line. "
            + "It stops at the first step that fails. Allowed tools: " + string.Join(", ", allowedTools) + ".";

        /// <summary>The JSON schema of the tool's single argument, a list of steps.</summary>
        public static JsonObject Schema(IEnumerable<string> allowedTools) => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["steps"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "The calls to make, in order (at most " + MaxSteps + ").",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["tool"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JsonArray(allowedTools.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray())
                            },
                            ["arguments"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["description"] = "That tool's own arguments."
                            }
                        },
                        ["required"] = new JsonArray("tool", "arguments")
                    }
                }
            },
            ["required"] = new JsonArray("steps"),
            ["additionalProperties"] = false
        };

        /// <summary>
        /// Reads the steps from the tool's arguments: either the whole arguments object
        /// (<c>{"steps":[...]}</c>) or the steps array itself, which some models send as a string.
        /// </summary>
        public static bool TryParse(string? argumentsJson, IReadOnlyCollection<string> allowedTools, out List<Step> steps, out string error)
        {
            steps = new List<Step>();
            error = string.Empty;
            string json = (argumentsJson ?? string.Empty).Trim();
            if (json.Length == 0)
            {
                error = $"ERROR: {ToolName} needs 'steps', a list of {{\"tool\", \"arguments\"}} objects.";
                return false;
            }

            try
            {
                JsonNode? root = JsonNode.Parse(json);
                JsonNode? list = root is JsonObject obj ? obj["steps"] : root;
                if (list is JsonValue value && value.TryGetValue(out string? nested))
                    list = JsonNode.Parse(nested);
                if (list is not JsonArray array || array.Count == 0)
                {
                    error = $"ERROR: {ToolName} needs 'steps', a non-empty list of {{\"tool\", \"arguments\"}} objects.";
                    return false;
                }
                if (array.Count > MaxSteps)
                {
                    error = $"ERROR: {ToolName} takes at most {MaxSteps} steps; split the rest into another call.";
                    return false;
                }

                for (int i = 0; i < array.Count; i++)
                {
                    if (array[i] is not JsonObject step)
                    {
                        error = $"ERROR: step {i + 1} of {ToolName} is not an object with 'tool' and 'arguments'.";
                        return false;
                    }

                    string tool = (step["tool"] ?? step["name"])?.GetValue<string>()?.Trim() ?? string.Empty;
                    if (!allowedTools.Contains(tool, StringComparer.OrdinalIgnoreCase))
                    {
                        error = tool == ToolName
                            ? $"ERROR: step {i + 1} calls {ToolName} itself; list the calls directly."
                            : $"ERROR: step {i + 1} uses '{tool}', which {ToolName} cannot run. Allowed: {string.Join(", ", allowedTools)}. Call other tools on their own.";
                        return false;
                    }

                    JsonNode? args = step["arguments"] ?? step["args"] ?? new JsonObject();
                    if (args is JsonValue argText && argText.TryGetValue(out string? argString))
                        args = JsonNode.Parse(string.IsNullOrWhiteSpace(argString) ? "{}" : argString);
                    if (args is not JsonObject)
                    {
                        error = $"ERROR: the arguments of step {i + 1} must be an object.";
                        return false;
                    }

                    steps.Add(new Step(allowedTools.First(t => string.Equals(t, tool, StringComparison.OrdinalIgnoreCase)), args.ToJsonString()));
                }
                return true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                error = $"ERROR: the arguments for {ToolName} were not valid JSON (possibly cut off). Send {{\"steps\": [{{\"tool\": ..., \"arguments\": {{...}}}}]}}.";
                return false;
            }
        }

        /// <summary>How many steps call one tool, for limits such as searches per turn.</summary>
        public static int CountSteps(string? argumentsJson, string tool, IReadOnlyCollection<string> allowedTools) =>
            TryParse(argumentsJson, allowedTools, out List<Step> steps, out _)
                ? steps.Count(s => string.Equals(s.Tool, tool, StringComparison.OrdinalIgnoreCase))
                : 0;

        private static readonly Regex Reference = new(@"\{\{\s*step\s*(?<n>\d+)(?:\.(?<part>line\d+))?\s*\}\}", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Fills {{stepN}} and {{stepN.lineK}} in a step's string arguments from earlier results.</summary>
        public static string Substitute(string argumentsJson, IReadOnlyList<string> earlierResults)
        {
            JsonNode? node = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (node is not JsonObject obj)
                return argumentsJson;

            foreach (string key in obj.Select(p => p.Key).ToList())
            {
                if (obj[key] is JsonValue value && value.TryGetValue(out string? text) && text.Contains("{{", StringComparison.Ordinal))
                    obj[key] = Reference.Replace(text, match => Resolve(match, earlierResults));
            }
            return obj.ToJsonString();
        }

        private static string Resolve(Match match, IReadOnlyList<string> results)
        {
            int index = int.Parse(match.Groups["n"].Value) - 1;
            if (index < 0 || index >= results.Count)
                return match.Value;

            string result = results[index];
            if (match.Groups["part"].Success)
            {
                int line = int.Parse(match.Groups["part"].Value[4..]);
                return result.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ElementAtOrDefault(line - 1) ?? string.Empty;
            }
            return result.Length <= MaxSubstitutedChars ? result : result[..MaxSubstitutedChars];
        }

        /// <summary>
        /// Runs the steps in order through <paramref name="execute"/> and returns one combined
        /// result. Stops at the first failure and says which steps did not run.
        /// </summary>
        public static async Task<(string Text, int Ran, bool AllOk)> RunAsync(
            IReadOnlyList<Step> steps,
            Func<Step, Task<StepResult>> execute,
            int maxCharsPerStep = DefaultMaxCharsPerStep)
        {
            var results = new List<string>();
            var builder = new StringBuilder();
            for (int i = 0; i < steps.Count; i++)
            {
                Step step = steps[i];
                string args;
                try
                {
                    args = Substitute(step.ArgumentsJson, results);
                }
                catch (JsonException)
                {
                    args = step.ArgumentsJson;
                }

                StepResult result = await execute(step with { ArgumentsJson = args }).ConfigureAwait(false);
                string text = result.Text ?? string.Empty;
                results.Add(text);

                string shown = text.Length <= maxCharsPerStep
                    ? text
                    : text[..maxCharsPerStep] + $"\n[... {text.Length - maxCharsPerStep:N0} more characters; call {step.Tool} on its own for the rest]";
                builder.Append("### Step ").Append(i + 1).Append(": ").Append(step.Tool).Append(' ').AppendLine(Clip(args, 200));
                builder.AppendLine(shown.TrimEnd());
                builder.AppendLine();

                if (!result.Ok)
                {
                    int notRun = steps.Count - i - 1;
                    builder.Append($"Stopped at step {i + 1} because it failed.");
                    if (notRun > 0)
                        builder.Append($" Steps {i + 2}-{steps.Count} did not run.");
                    return (builder.ToString().TrimEnd(), i + 1, false);
                }
            }
            return (builder.ToString().TrimEnd(), steps.Count, true);
        }

        private static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
    }
}
