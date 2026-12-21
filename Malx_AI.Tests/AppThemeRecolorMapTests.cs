using System.Collections.Generic;
using Xunit;

namespace Malx_AI.Tests
{
    public sealed class AppThemeRecolorMapTests
    {
        private static readonly string[] Dark = ["#171615", "#211F1D", "#B8924A"];
        private static readonly string[] Nord = ["#2E3440", "#3B4252", "#88C0D0"];
        private static readonly string[] Ember = ["#1A1412", "#241B18", "#E07A3F"];

        private static uint Argb(string hex)
        {
            Assert.True(AppThemeRecolorMap.TryParseArgb(hex, out uint value));
            return value;
        }

        [Fact]
        public void OldPaletteColoursMoveToTheSameSlotInTheNewOne()
        {
            Dictionary<uint, uint> map = AppThemeRecolorMap.Build(Nord, Ember, Dark);

            Assert.Equal(Argb("#E07A3F"), map[Argb("#88C0D0")]);
            Assert.Equal(Argb("#1A1412"), map[Argb("#2E3440")]);
        }

        [Fact]
        public void HardCodedDefaultColoursAreHealedToo()
        {
            Dictionary<uint, uint> map = AppThemeRecolorMap.Build(Nord, Ember, Dark,
                [new KeyValuePair<string, int>("#2A241B", 2)]);

            Assert.Equal(Argb("#E07A3F"), map[Argb("#B8924A")]);
            Assert.Equal(Argb("#E07A3F"), map[Argb("#2A241B")]);
        }

        [Fact]
        public void TheOldPaletteWinsOverTheDefaultWhenAColourIsInBoth()
        {
            string[] old = ["#171615", "#B8924A", "#000000"];
            Dictionary<uint, uint> map = AppThemeRecolorMap.Build(old, Ember, Dark);

            // #B8924A is slot 1 in the old palette but slot 2 in the default one.
            Assert.Equal(Argb("#241B18"), map[Argb("#B8924A")]);
        }

        [Fact]
        public void SwitchingToTheSameColoursChangesNothing()
        {
            Assert.Empty(AppThemeRecolorMap.Build(Dark, Dark, Dark));
        }

        [Theory]
        [InlineData("#abc", 0xFFAABBCCu)]
        [InlineData("#171615", 0xFF171615u)]
        [InlineData("#80171615", 0x80171615u)]
        public void ParsesHexForms(string hex, uint expected)
        {
            Assert.Equal(expected, Argb(hex));
        }

        [Theory]
        [InlineData("Transparent")]
        [InlineData("171615")]
        [InlineData("#12345")]
        [InlineData("")]
        public void RefusesAnythingElse(string text)
        {
            Assert.False(AppThemeRecolorMap.TryParseArgb(text, out _));
        }
    }
}
