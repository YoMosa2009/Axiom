using System;
using System.Collections.Generic;
using System.Globalization;

namespace Malx_AI
{
    /// <summary>
    /// Which painted colour becomes which when the theme changes. Pure (no WPF), so the test
    /// project can link it.
    /// </summary>
    /// <remarks>
    /// Many controls are coloured from code (a selected segment, a mode button, a status label)
    /// with a brush taken from the theme at that moment. Those brushes never followed a theme
    /// change, so the control kept the old colour until a click re-ran its code. The refresh
    /// walks the open windows and swaps each such colour for the same slot in the new theme.
    /// </remarks>
    public static class AppThemeRecolorMap
    {
        /// <summary>
        /// Maps ARGB colours of the old palette (and of the default palette, which hard-coded
        /// colours in the code are written in) to the same slot in the new palette.
        /// </summary>
        /// <param name="oldSlots">The old palette's colours, one per slot, in slot order.</param>
        /// <param name="newSlots">The new palette's colours, in the same slot order.</param>
        /// <param name="defaultSlots">The default palette's colours, in the same slot order.</param>
        /// <param name="defaultAliases">Extra default-palette hexes and the slot index each stands for.</param>
        public static Dictionary<uint, uint> Build(
            IReadOnlyList<string> oldSlots,
            IReadOnlyList<string> newSlots,
            IReadOnlyList<string> defaultSlots,
            IEnumerable<KeyValuePair<string, int>>? defaultAliases = null)
        {
            ArgumentNullException.ThrowIfNull(oldSlots);
            ArgumentNullException.ThrowIfNull(newSlots);
            ArgumentNullException.ThrowIfNull(defaultSlots);
            if (oldSlots.Count != newSlots.Count || defaultSlots.Count != newSlots.Count)
                throw new ArgumentException("Every palette must list the same slots.");

            var map = new Dictionary<uint, uint>();

            // The old palette first: what is on screen now was painted in it. Where two slots
            // share a colour, the first slot wins, which keeps the result stable.
            for (int i = 0; i < oldSlots.Count; i++)
                TryAdd(map, oldSlots[i], newSlots[i]);

            // Then the default palette and its aliases: code that hard-codes Axiom Dark hexes
            // left those colours on screen whatever theme was active.
            for (int i = 0; i < defaultSlots.Count; i++)
                TryAdd(map, defaultSlots[i], newSlots[i]);
            if (defaultAliases != null)
            {
                foreach (KeyValuePair<string, int> alias in defaultAliases)
                {
                    if (alias.Value >= 0 && alias.Value < newSlots.Count)
                        TryAdd(map, alias.Key, newSlots[alias.Value]);
                }
            }

            // Nothing maps to itself: those entries would only cost a lookup and a write.
            var identity = new List<uint>();
            foreach (KeyValuePair<uint, uint> pair in map)
            {
                if (pair.Key == pair.Value)
                    identity.Add(pair.Key);
            }
            foreach (uint key in identity)
                map.Remove(key);

            return map;
        }

        private static void TryAdd(Dictionary<uint, uint> map, string from, string to)
        {
            if (TryParseArgb(from, out uint fromArgb) && TryParseArgb(to, out uint toArgb))
                map.TryAdd(fromArgb, toArgb);
        }

        /// <summary>Parses #RGB, #RRGGBB or #AARRGGBB into ARGB. Anything else is refused.</summary>
        public static bool TryParseArgb(string? text, out uint argb)
        {
            argb = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string hex = text.Trim();
            if (!hex.StartsWith('#'))
                return false;
            hex = hex[1..];
            if (hex.Length == 3)
                hex = string.Concat(hex[0], hex[0], hex[1], hex[1], hex[2], hex[2]);
            if (hex.Length == 6)
                hex = "FF" + hex;
            if (hex.Length != 8)
                return false;

            return uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out argb);
        }
    }
}
