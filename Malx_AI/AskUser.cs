using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Malx_AI
{
    /// <summary>One choice offered with a question.</summary>
    public sealed record AskOption(string Label, string Description);

    /// <summary>One question: a short header chip, the question, its choices (may be none).</summary>
    public sealed record AskQuestion(string Header, string Text, IReadOnlyList<AskOption> Options, bool MultiSelect);

    /// <summary>What the user chose for one question: picked labels and/or their own words.</summary>
    public sealed record AskAnswer(IReadOnlyList<string> Selected, string FreeText, bool Skipped)
    {
        public static AskAnswer Skip { get; } = new([], string.Empty, true);
    }

    /// <summary>
    /// A model's ask_user call, read and tidied. The shape follows the tools other harnesses
    /// settled on (Claude Code's AskUserQuestion, Gemini CLI's ask_user, Cline/Roo Code's
    /// ask_followup_question): 1-3 questions per call, 2-4 options each with the recommended
    /// one first, multi-select when several can apply, and the user's own words always
    /// allowed. Lenient on purpose: extra questions or options are trimmed, not refused, and
    /// the simple form {question, options} that smaller models write is accepted. Pure.
    /// </summary>
    public sealed class AskUserRequest
    {
        public const string ToolName = "ask_user";
        public const int MaxQuestions = 3;
        public const int MaxOptions = 4;
        public const int MaxHeaderChars = 16;

        public IReadOnlyList<AskQuestion> Questions { get; }

        private AskUserRequest(IReadOnlyList<AskQuestion> questions) => Questions = questions;

        public static bool TryParse(IReadOnlyDictionary<string, string> arguments, out AskUserRequest? request, out string error)
        {
            request = null;
            error = string.Empty;
            var questions = new List<AskQuestion>();
            try
            {
                if (arguments.TryGetValue("questions", out string? raw) && !string.IsNullOrWhiteSpace(raw))
                {
                    JsonNode? node = JsonNode.Parse(raw);
                    if (node is JsonValue value && value.TryGetValue(out string? nested))
                        node = JsonNode.Parse(nested);
                    if (node is JsonObject single)
                        node = new JsonArray(single.DeepClone());
                    if (node is JsonArray array)
                    {
                        foreach (JsonNode? item in array)
                        {
                            if (item is JsonObject obj && ReadQuestion(obj) is { } parsed)
                                questions.Add(parsed);
                        }
                    }
                }
                else if (arguments.TryGetValue("question", out string? text) && !string.IsNullOrWhiteSpace(text))
                {
                    arguments.TryGetValue("options", out string? options);
                    arguments.TryGetValue("header", out string? header);
                    arguments.TryGetValue("multi_select", out string? multi);
                    questions.Add(new AskQuestion(
                        CleanHeader(header),
                        CleanText(text, 400),
                        ReadOptions(options),
                        IsTrue(multi)));
                }
            }
            catch (JsonException)
            {
                error = "The arguments for ask_user were not valid JSON. Send {\"questions\": [{\"question\": \"...\", \"options\": [{\"label\": \"...\"}]}]}.";
                return false;
            }

            questions = questions.Where(q => q.Text.Length > 0).Take(MaxQuestions).ToList();
            if (questions.Count == 0)
            {
                error = "ask_user needs at least one question: {\"questions\": [{\"question\": \"...\", \"options\": [{\"label\": \"...\"}]}]}.";
                return false;
            }

            request = new AskUserRequest(questions);
            return true;
        }

        private static AskQuestion? ReadQuestion(JsonObject obj)
        {
            string text = CleanText(Str(obj["question"]) ?? Str(obj["text"]), 400);
            if (text.Length == 0)
                return null;
            JsonNode? options = obj["options"] ?? obj["choices"] ?? obj["suggestions"];
            bool multi = obj["multiSelect"] is JsonValue m1 && m1.TryGetValue(out bool b1) ? b1
                : obj["multi_select"] is JsonValue m2 && m2.TryGetValue(out bool b2) && b2;
            return new AskQuestion(CleanHeader(Str(obj["header"])), text, ReadOptions(options?.ToJsonString()), multi);
        }

        private static List<AskOption> ReadOptions(string? raw)
        {
            var options = new List<AskOption>();
            string text = (raw ?? string.Empty).Trim();
            if (text.Length == 0)
                return options;

            if (text.StartsWith('['))
            {
                try
                {
                    if (JsonNode.Parse(text) is JsonArray array)
                    {
                        foreach (JsonNode? item in array)
                        {
                            if (item is JsonObject obj)
                                options.Add(new AskOption(CleanText(Str(obj["label"]) ?? Str(obj["text"]) ?? Str(obj["value"]), 80),
                                    CleanText(Str(obj["description"]), 200)));
                            else if (Str(item) is { } plain)
                                options.Add(new AskOption(CleanText(plain, 80), string.Empty));
                        }
                    }
                }
                catch (JsonException)
                {
                    options.Clear();
                }
            }
            if (options.Count == 0)
            {
                // Text form from local models: "a | b | c" or one option per line.
                foreach (string part in text.Split(text.Contains('|') ? '|' : '\n'))
                    options.Add(new AskOption(CleanText(part.Trim().TrimStart('-', '*', ' '), 80), string.Empty));
            }

            return options
                .Where(o => o.Label.Length > 0)
                .GroupBy(o => o.Label, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                // "Other" is always offered by Axiom itself; a model-written one would be a dead end.
                .Where(o => !Regex.IsMatch(o.Label, @"^(other|something else)\b", RegexOptions.IgnoreCase))
                .Take(MaxOptions)
                .ToList();
        }

        private static string? Str(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue(out string? text) ? text : node is null ? null : node.ToString();

        private static bool IsTrue(string? value) =>
            string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        private static string CleanText(string? text, int max)
        {
            string clean = Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
            return clean.Length <= max ? clean : clean[..(max - 1)].TrimEnd() + "…";
        }

        private static string CleanHeader(string? header)
        {
            string clean = CleanText(header, 40);
            return clean.Length <= MaxHeaderChars ? clean : clean[..MaxHeaderChars].TrimEnd();
        }

        /// <summary>The tool's JSON schema, shared by every transport that offers it.</summary>
        public static JsonObject Schema() => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["questions"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "1 to 3 related questions, asked together.",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["question"] = new JsonObject { ["type"] = "string", ["description"] = "The complete question, ending with '?'. It must make sense on its own." },
                            ["header"] = new JsonObject { ["type"] = "string", ["description"] = "A 1-3 word label shown as a chip, e.g. 'Framework'." },
                            ["options"] = new JsonObject
                            {
                                ["type"] = "array",
                                ["description"] = "2 to 4 distinct choices. Put your recommended one first and add ' (Recommended)' to its label. Do not add an 'Other' choice: the user can always type their own answer.",
                                ["items"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["properties"] = new JsonObject
                                    {
                                        ["label"] = new JsonObject { ["type"] = "string", ["description"] = "1-5 words." },
                                        ["description"] = new JsonObject { ["type"] = "string", ["description"] = "What choosing it means, one sentence." }
                                    },
                                    ["required"] = new JsonArray("label")
                                }
                            },
                            ["multi_select"] = new JsonObject { ["type"] = "boolean", ["description"] = "True when several options can apply together." }
                        },
                        ["required"] = new JsonArray("question")
                    }
                }
            },
            ["required"] = new JsonArray("questions")
        };

        public const string Description =
            "Ask the user up to 3 questions at once and wait for the answers, shown as a question card with choices. "
            + "Only for information you cannot find yourself that changes what you do, or a choice between approaches "
            + "with clearly different results. Never to ask permission to continue, to confirm a plan, or to report progress.";
    }

    /// <summary>
    /// When and how often a Workplace run may ask the user. The research behind the numbers:
    /// "Ask or Assume?" (arXiv 2603.26233) found asking recovered most of what an underspecified
    /// task loses (54.8% resolved without asking, 69.4% with, 70.8% with the full task) and that
    /// a good asker asks more on hard tasks and less on easy ones; Claude Code, Gemini CLI and
    /// LangChain's deep agents all say to ask sparingly, never for what the agent can look up,
    /// and to group questions in one call; Vercel's harness found models ignore the tool unless
    /// the prompt says when to use it. So: a small per-run budget that grows with the effort
    /// level, none for small local models (they cannot judge it), one card holding up to three
    /// questions, and refusals for the questions that should never be asked. Pure.
    /// </summary>
    public static class AskUserPolicy
    {
        /// <summary>
        /// Question cards one run may show. Light and Medium: one, for the run's one real
        /// unknown; High and Extra High: two; Ultra: three. Models that cannot route tools
        /// reliably (the flat protocol for local models under 4B) get none and say what they
        /// need at the end instead.
        /// </summary>
        public static int Budget(EffortLevel effort, bool capableModel)
        {
            if (!capableModel)
                return 0;
            return effort switch
            {
                EffortLevel.Light or EffortLevel.Medium => 1,
                EffortLevel.High or EffortLevel.ExtraHigh => 2,
                _ => 3
            };
        }

        public static string Instructions(int budget)
        {
            if (budget <= 0)
            {
                return "[ASKING THE USER]\nYou cannot ask questions during this run. For anything unclear, make the most sensible choice and say which you chose. "
                    + "Only when you are truly blocked on something only the user knows, finish what you can and end with a line starting \""
                    + AgentNeedsUserMarker + "\" and the one question.\n[/ASKING THE USER]";
            }

            return "[ASKING THE USER]\n"
                + $"You can ask the user with ask_user, at most {budget} time{(budget == 1 ? "" : "s")} in this run. It shows them a question card and waits for the answer.\n"
                + "Ask only when ALL of these hold:\n"
                + "1. The answer changes what you build or do (which of several valid approaches, a missing name, target, account, audience, format or scope).\n"
                + "2. You cannot find it yourself: look first (read the files, list the folder, check the conversation and attachments, search), then ask.\n"
                + "3. A wrong guess would waste real work or be hard to undo.\n"
                + "Do NOT ask: for anything you can look up or infer; for small choices with an obvious default (pick it and say so in your summary); "
                + "for permission to continue, to confirm a plan, or \"is this OK?\" (just do the work); to report progress; or again about something already answered.\n"
                + "A clear, specific request needs no question. A vague request for something large usually needs one, early.\n"
                + "How: ask early, before you change anything; put all your questions in ONE call (up to 3); give each 2-4 short options with your recommended one first, "
                + "marked \"(Recommended)\"; do not add an \"Other\" option (the user can always type their own). If the user skips, use your recommended option.\n"
                + "[/ASKING THE USER]";
        }

        public const string AgentNeedsUserMarker = "NEEDS YOU:";

        private static readonly Regex PermissionQuestion = new(
            @"^(?:(?:shall|should|may|can)\s+i\s+(?:now\s+)?(?:continue|proceed|go\s+ahead|carry\s+on|start|begin|move\s+on)"
            + @"|(?:do\s+you\s+want|would\s+you\s+like)\s+me\s+to\s+(?:continue|proceed|go\s+ahead|carry\s+on|start|begin)"
            + @"|(?:is|does)\s+(?:this|that|the\s+plan|it)\s+(?:look\s+)?(?:ok|okay|good|fine|right|correct|alright)"
            + @"|(?:are\s+you\s+)?(?:happy|ok|okay)\s+with\s+(?:this|that|the\s+plan)"
            + @"|ready\s+(?:for\s+me\s+)?to\s+(?:start|proceed|continue)"
            + @"|(?:is\s+)?the\s+plan\s+(?:ok|okay|good|ready))\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>True for "should I continue?"-style questions, which harnesses agree must not be asked.</summary>
        public static bool IsPermissionQuestion(string question) =>
            PermissionQuestion.IsMatch((question ?? string.Empty).Trim());

        public static string Normalize(string question) =>
            Regex.Replace((question ?? string.Empty).ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
    }

    /// <summary>
    /// The questions of one run: how many cards were shown, and what the user already answered,
    /// so a question is never asked twice and the budget holds. Refusals do not use up budget.
    /// </summary>
    public sealed class AskUserSession
    {
        private readonly Dictionary<string, string> _answered = new(StringComparer.Ordinal);

        public AskUserSession(int budget) => Budget = Math.Max(0, budget);

        public int Budget { get; }
        public int Asked { get; private set; }
        public int Remaining => Math.Max(0, Budget - Asked);

        /// <summary>
        /// What to tell the model instead of asking, or null when the card may be shown. Already
        /// answered questions are answered from memory; permission questions and an empty budget
        /// are refused with what to do instead.
        /// </summary>
        public string? Refuse(AskUserRequest request)
        {
            var known = request.Questions
                .Select(q => _answered.TryGetValue(AskUserPolicy.Normalize(q.Text), out string? a) ? (q.Text, a) : (q.Text, (string?)null))
                .ToList();
            if (known.All(k => k.Item2 != null))
                return "You already asked this. The user answered:\n" + string.Join("\n", known.Select(k => $"- {k.Text} -> {k.Item2}"))
                    + "\nUse those answers and carry on.";

            if (request.Questions.All(q => AskUserPolicy.IsPermissionQuestion(q.Text)))
                return "Do not ask permission to continue or to confirm a plan: carry on with the work. Ask only for information you need and cannot find yourself.";

            if (Remaining <= 0)
            {
                return Budget == 0
                    ? "Questions are off for this run. Make the most sensible choice, say which you chose in your summary, and carry on."
                    : $"You have used your {Budget} question{(Budget == 1 ? "" : "s")} for this run. Make the most sensible choice, say which you chose in your summary, and carry on.";
            }

            return null;
        }

        /// <summary>Counts a shown card and returns the answer text for the model.</summary>
        public string RecordAnswers(AskUserRequest request, IReadOnlyList<AskAnswer> answers)
        {
            Asked++;
            var builder = new StringBuilder();
            bool anySkipped = false;
            builder.AppendLine("The user answered:");
            for (int i = 0; i < request.Questions.Count; i++)
            {
                AskQuestion question = request.Questions[i];
                AskAnswer answer = i < answers.Count ? answers[i] : AskAnswer.Skip;
                string text = Describe(question, answer);
                anySkipped |= answer.Skipped;
                _answered[AskUserPolicy.Normalize(question.Text)] = text;
                builder.Append("- ").Append(question.Text).Append(" -> ").AppendLine(text);
            }

            if (anySkipped)
                builder.AppendLine("For a skipped question, use the option you recommended (or the most sensible choice) and say which you used.");
            builder.Append(Remaining > 0
                ? $"Carry on now. You may ask {Remaining} more time{(Remaining == 1 ? "" : "s")} in this run if something else truly needs the user."
                : "Carry on now. You cannot ask more questions in this run.");
            return builder.ToString();
        }

        private static string Describe(AskQuestion question, AskAnswer answer)
        {
            if (answer.Skipped)
                return "(skipped: the user left it to you)";
            var parts = new List<string>();
            parts.AddRange(answer.Selected.Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => Regex.Replace(s, @"\s*\(recommended\)\s*$", string.Empty, RegexOptions.IgnoreCase)));
            if (!string.IsNullOrWhiteSpace(answer.FreeText))
                parts.Add($"\"{answer.FreeText.Trim()}\"");
            return parts.Count == 0 ? "(no answer: the user left it to you)" : string.Join(", ", parts);
        }
    }
}
