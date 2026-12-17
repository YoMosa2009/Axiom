namespace Malx_AI
{
    /// <summary>
    /// When a chat keeps itself scrolled to the newest text. It follows while the reader is at the
    /// bottom; scrolling up stops it, and scrolling back to the bottom (or sending a message)
    /// starts it again. No WPF here so it can be tested.
    /// </summary>
    internal static class ChatFollowRule
    {
        /// <summary>How close to the end (in pixels) still counts as "at the bottom".</summary>
        public const double BottomSlack = 24;

        public static bool IsAtBottom(double offset, double scrollableHeight)
            => scrollableHeight <= 0 || offset >= scrollableHeight - BottomSlack;

        /// <summary>A scroll by the reader (not one caused by new content): follow only if it ended at the bottom.</summary>
        public static bool AfterUserScroll(double offset, double scrollableHeight) => IsAtBottom(offset, scrollableHeight);

        /// <summary>A wheel turn: up stops following at once, before any new text can pull the view back down.</summary>
        public static bool AfterWheel(bool following, int delta) => delta > 0 ? false : following;
    }
}
