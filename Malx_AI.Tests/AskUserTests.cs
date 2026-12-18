using System.Collections.Generic;
using System.Linq;
using Malx_AI.Agent;
using Xunit;

namespace Malx_AI.Tests
{
    public sealed class AskUserTests
    {
        private static AskUserRequest Parse(params (string Key, string Value)[] args)
        {
            Assert.True(AskUserRequest.TryParse(args.ToDictionary(a => a.Key, a => a.Value), out AskUserRequest? request, out string error), error);
            return request!;
        }

        [Fact]
        public void TheFullFormKeepsHeadersOptionsDescriptionsAndMultiSelect()
        {
            AskUserRequest request = Parse(("questions",
                "[{\"header\":\"Stack\",\"question\":\"Which stack?\",\"options\":[{\"label\":\"HTML (Recommended)\",\"description\":\"One file.\"},{\"label\":\"React\"}]},"
                + "{\"question\":\"Which charts?\",\"multi_select\":true,\"options\":[\"Revenue\",\"Churn\"]}]"));

            Assert.Equal(2, request.Questions.Count);
            Assert.Equal("Stack", request.Questions[0].Header);
            Assert.Equal("One file.", request.Questions[0].Options[0].Description);
            Assert.False(request.Questions[0].MultiSelect);
            Assert.True(request.Questions[1].MultiSelect);
            Assert.Equal(new[] { "Revenue", "Churn" }, request.Questions[1].Options.Select(o => o.Label));
        }

        [Fact]
        public void TheSimpleFormSmallerModelsWriteIsAccepted()
        {
            AskUserRequest request = Parse(("question", "Which folder should I use?"), ("options", "src | app | lib"));
            Assert.Single(request.Questions);
            Assert.Equal(new[] { "src", "app", "lib" }, request.Questions[0].Options.Select(o => o.Label));
        }

        [Fact]
        public void ExtrasAreTrimmedAndAModelWrittenOtherIsDropped()
        {
            string question(int i) => $"{{\"question\":\"Q{i}?\",\"options\":[\"a\",\"b\",\"c\",\"d\",\"e\",\"Other\"]}}";
            AskUserRequest request = Parse(("questions", "[" + string.Join(",", Enumerable.Range(1, 5).Select(question)) + "]"));
            Assert.Equal(AskUserRequest.MaxQuestions, request.Questions.Count);
            Assert.All(request.Questions, q => Assert.Equal(new[] { "a", "b", "c", "d" }, q.Options.Select(o => o.Label)));
        }

        [Fact]
        public void AQuestionWithNoOptionsIsAFreeTextQuestion()
        {
            AskUserRequest request = Parse(("questions", "[{\"question\":\"What is the app called?\"}]"));
            Assert.Empty(request.Questions[0].Options);
        }

        [Theory]
        [InlineData("questions", "not json")]
        [InlineData("questions", "[]")]
        [InlineData("question", "  ")]
        public void ArgumentsWithNoUsableQuestionAreRefusedWithHowToFixIt(string key, string value)
        {
            Assert.False(AskUserRequest.TryParse(new Dictionary<string, string> { [key] = value }, out _, out string error));
            Assert.Contains("question", error);
        }

        [Theory]
        [InlineData(EffortLevel.Light, 1)]
        [InlineData(EffortLevel.Medium, 1)]
        [InlineData(EffortLevel.High, 2)]
        [InlineData(EffortLevel.ExtraHigh, 2)]
        [InlineData(EffortLevel.Ultra, 3)]
        public void TheBudgetGrowsWithEffort(EffortLevel effort, int expected)
        {
            Assert.Equal(expected, AskUserPolicy.Budget(effort, capableModel: true));
            Assert.Equal(0, AskUserPolicy.Budget(effort, capableModel: false));
        }

        [Fact]
        public void TheInstructionsSayWhenToAskAndWhenNot()
        {
            string text = AskUserPolicy.Instructions(2);
            Assert.Contains("at most 2 times", text);
            Assert.Contains("look first", text);
            Assert.Contains("permission to continue", text);
            Assert.Contains("ONE call", text);
            Assert.Contains("(Recommended)", text);
            Assert.Contains(AskUserPolicy.AgentNeedsUserMarker, AskUserPolicy.Instructions(0));
            Assert.DoesNotContain("ask_user", AskUserPolicy.Instructions(0));
        }

        [Theory]
        [InlineData("Should I continue?")]
        [InlineData("Shall I proceed with the plan?")]
        [InlineData("Do you want me to go ahead?")]
        [InlineData("Does this look OK?")]
        [InlineData("Is the plan good?")]
        public void PermissionQuestionsAreRecognised(string question) =>
            Assert.True(AskUserPolicy.IsPermissionQuestion(question));

        [Theory]
        [InlineData("Which database should the app use?")]
        [InlineData("Should the report cover 2025 or 2026?")]
        public void RealQuestionsAreNotPermissionQuestions(string question) =>
            Assert.False(AskUserPolicy.IsPermissionQuestion(question));

        [Fact]
        public void ASessionRefusesPermissionQuestionsWithoutUsingItsBudget()
        {
            var session = new AskUserSession(1);
            string? refusal = session.Refuse(Parse(("question", "Should I continue?")));
            Assert.Contains("carry on", refusal);
            Assert.Equal(1, session.Remaining);
        }

        [Fact]
        public void ASessionStopsAtItsBudgetAndAnswersRepeatsFromMemory()
        {
            var session = new AskUserSession(1);
            AskUserRequest first = Parse(("question", "Which stack?"), ("options", "HTML|React"));
            Assert.Null(session.Refuse(first));
            string result = session.RecordAnswers(first, [new AskAnswer(["React"], "", false)]);
            Assert.Contains("Which stack? -> React", result);
            Assert.Contains("cannot ask more", result);

            string? repeat = session.Refuse(Parse(("question", "which stack")));
            Assert.Contains("already asked", repeat);
            Assert.Contains("React", repeat);

            string? overBudget = session.Refuse(Parse(("question", "Which colour?"), ("options", "Red|Blue")));
            Assert.Contains("used your 1 question", overBudget);
        }

        [Fact]
        public void AZeroBudgetSessionRefusesEverything()
        {
            Assert.Contains("Questions are off", new AskUserSession(0).Refuse(Parse(("question", "Which stack?"))));
        }

        [Fact]
        public void AnswersCarrySelectionsOwnWordsAndSkips()
        {
            var session = new AskUserSession(2);
            AskUserRequest request = Parse(("questions",
                "[{\"question\":\"Which stack?\",\"options\":[\"HTML (Recommended)\",\"React\"]},{\"question\":\"Which charts?\",\"options\":[\"Revenue\",\"Churn\"]},{\"question\":\"Name?\"}]"));
            string result = session.RecordAnswers(request,
                [new AskAnswer(["HTML (Recommended)"], "", false), new AskAnswer(["Revenue", "Churn"], "and a date filter", false), AskAnswer.Skip]);

            Assert.Contains("Which stack? -> HTML", result);
            Assert.DoesNotContain("HTML (Recommended)", result);
            Assert.Contains("Revenue, Churn, \"and a date filter\"", result);
            Assert.Contains("Name? -> (skipped", result);
            Assert.Contains("use the option you recommended", result);
            Assert.Contains("1 more time", result);
        }

        [Fact]
        public void TheToolIsOfferedAndRoutedAsAReadOnlyWorkplaceTool()
        {
            Assert.Contains(AgentToolSchemas.All(), tool => tool.Name == AgentToolNames.AskUser);
            Assert.Contains(AgentToolNames.AskUser, AgentToolNames.All);
            Assert.True(AgentToolNames.IsReadOnly(AgentToolNames.AskUser));
        }
    }
}
