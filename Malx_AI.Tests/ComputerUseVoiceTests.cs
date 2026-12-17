using Malx_AI.ComputerUse;
using Xunit;

namespace Malx_AI.Tests
{
    public sealed class ComputerUseVoiceTests
    {
        [Theory]
        [InlineData("Stop.", true)]
        [InlineData("stop it", true)]
        [InlineData("Cancel!", true)]
        [InlineData("Stop using the red brush", false)]
        [InlineData("don't stop", false)]
        public void OnlyAPlainStopEndsTheSession(string said, bool stop)
        {
            Assert.Equal(stop, ComputerUseVoiceText.IsStopCommand(said));
        }

        [Theory]
        [InlineData("What are you doing right now?", true)]
        [InlineData("how far along are you", true)]
        [InlineData("Is it saved", true)]
        [InlineData("Also open Notepad and type hello.", false)]
        [InlineData("Make the head bigger", false)]
        [InlineData("Do this in Edge instead", false)]
        public void QuestionsAreToldApartFromNewWork(string said, bool question)
        {
            Assert.Equal(question, ComputerUseVoiceText.IsQuestion(said));
        }

        [Fact]
        public void TheModelsReplyIsReadFromItsTurn()
        {
            ComputerUseTurn turn = ComputerUseActionParser.Parse("{\"thinking\":\"t\",\"reply\":\"I'm on step two.\",\"action\":{\"type\":\"wait\",\"ms\":200}}");
            Assert.True(turn.Parsed);
            Assert.Equal("I'm on step two.", turn.Reply);
            Assert.Equal("", ComputerUseActionParser.Parse("{\"action\":{\"type\":\"wait\"}}").Reply);
        }

        [Fact]
        public void SpokenRepliesAreShortAndPlain()
        {
            string reply = ComputerUseVoiceText.Speakable("**Done.** I opened https://example.com/page and saved `notes.txt`. " + new string('x', 400));
            Assert.StartsWith("Done. I opened a link and saved notes.txt.", reply);
            Assert.True(reply.Length <= 281);
        }
    }
}
