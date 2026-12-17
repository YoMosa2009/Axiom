using Malx_AI;
using Xunit;

namespace Malx_AI.Tests
{
    public class ChatFollowRuleTests
    {
        [Theory]
        [InlineData(1000, 1000, true)]   // exactly at the end
        [InlineData(980, 1000, true)]    // within the slack (a line still rendering)
        [InlineData(900, 1000, false)]   // the reader scrolled up a few lines
        [InlineData(0, 0, true)]         // nothing to scroll yet
        public void AtTheBottomMeansWithinASmallSlackOfTheEnd(double offset, double scrollable, bool expected)
            => Assert.Equal(expected, ChatFollowRule.IsAtBottom(offset, scrollable));

        [Fact]
        public void ScrollingUpWithTheWheelStopsFollowingAtOnce()
        {
            Assert.False(ChatFollowRule.AfterWheel(following: true, delta: 120));
            Assert.True(ChatFollowRule.AfterWheel(following: true, delta: -120));
            Assert.False(ChatFollowRule.AfterWheel(following: false, delta: -120));
        }

        [Fact]
        public void ScrollingBackDownToTheEndFollowsAgain()
        {
            Assert.False(ChatFollowRule.AfterUserScroll(400, 1000));
            Assert.True(ChatFollowRule.AfterUserScroll(1000, 1000));
        }
    }
}
