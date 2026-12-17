using System.Collections.Generic;
using System.Linq;
using Malx_AI.ComputerUse;
using Xunit;

namespace Malx_AI.Tests
{
    public sealed class ComputerUseTargetSelectionTests
    {
        private static List<ComputerUseUiTarget> Paint()
        {
            // Paint's real order: window chrome and tools first, colour swatches far down.
            var names = new List<string> { "Minimize", "Restore", "Close", "Save", "Share" };
            for (int i = 0; i < 60; i++) names.Add("Shape " + i);
            names.AddRange(new[] { "Black", "Gray", "Dark red", "Red", "Orange", "Green", "Light gray", "File", "Zoom in" });
            return names.Select((n, i) => new ComputerUseUiTarget { Id = "ui" + (i + 1), Name = n, Role = "Button", ImageX = i, ImageY = i }).ToList();
        }

        [Fact]
        public void AControlTheTaskNamesIsShownEvenWhenTheListIsLong()
        {
            var shown = ComputerUseTargetSelection.Select(Paint(), "Choose the red colour", max: 20);
            Assert.Equal(20, shown.Count);
            Assert.Contains(shown, t => t.Name == "Red");
            Assert.Contains(shown, t => t.Name == "Dark red");
        }

        [Fact]
        public void BritishAndPluralSpellingsMatch()
        {
            var targets = Paint();
            targets.Add(new ComputerUseUiTarget { Id = "uix", Name = "Edit colors", Role = "Button" });
            var shown = ComputerUseTargetSelection.Select(targets, "open the colour editor", max: 10);
            Assert.Contains(shown, t => t.Name == "Edit colors");
        }

        [Fact]
        public void TheShownListKeepsTheWindowsOwnOrderAndIds()
        {
            var shown = ComputerUseTargetSelection.Select(Paint(), "Open the File menu then zoom in", max: 12);
            Assert.Equal(shown.OrderBy(t => t.ImageY).Select(t => t.Id), shown.Select(t => t.Id));
            Assert.Contains(shown, t => t.Name == "File");
            Assert.Contains(shown, t => t.Name == "Zoom in");
            Assert.Equal("ui1", shown[0].Id);
        }

        [Fact]
        public void AShortListIsPassedThroughUnchanged()
        {
            var few = Paint().Take(5).ToList();
            Assert.Same(few, ComputerUseTargetSelection.Select(few, "anything"));
        }

        [Fact]
        public void WithNoMatchingWordsTheFirstControlsAreKept()
        {
            var shown = ComputerUseTargetSelection.Select(Paint(), "do the thing", max: 8);
            Assert.Equal(Paint().Take(8).Select(t => t.Id), shown.Select(t => t.Id));
        }
    }
}
