using Malx_AI.Agent;
using Xunit;

namespace Malx_AI.Tests
{
    public class PartialFileWriteTests
    {
        private static string Lines(int n) => string.Concat(System.Linq.Enumerable.Range(1, n).Select(i => $"line {i} \"quoted\" \\ tab\t\n"));

        [Fact]
        public void KeepsOnlyCompleteLinesOfACutOffWrite()
        {
            string full = System.Text.Json.JsonSerializer.Serialize(new { path = @"F:\Sim\app.js", content = Lines(30) + "half a li" });
            string cut = full[..^2]; // no closing quote or brace

            Assert.True(PartialFileWrite.TryExtract(cut, out string path, out string content, out int lines, out string last));
            Assert.Equal(@"F:\Sim\app.js", path);
            Assert.Equal(30, lines);
            Assert.Equal(Lines(30), content);
            Assert.Equal("line 30 \"quoted\" \\ tab\t", last);
        }

        [Fact]
        public void StopsBeforeAHalfWrittenEscape()
        {
            string json = "{\"path\":\"a.txt\",\"content\":\"" + string.Concat(System.Linq.Enumerable.Repeat("x\\n", 25)) + "y\\";
            Assert.True(PartialFileWrite.TryExtract(json, out _, out string content, out int lines, out _));
            Assert.Equal(25, lines);
            Assert.Equal(string.Concat(System.Linq.Enumerable.Repeat("x\n", 25)), content);
        }

        [Theory]
        [InlineData("{\"content\":\"a\\nb\\n")]                         // no path
        [InlineData("{\"path\":\"F:\\\\Sim\\\\ap")]                       // path itself cut off
        [InlineData("{\"path\":\"a.txt\",\"content\":\"one\\ntwo\\n")]    // too few lines to keep
        public void RefusesWhatCannotBeKeptSafely(string json)
            => Assert.False(PartialFileWrite.TryExtract(json, out _, out _, out _, out _));
    }
}
