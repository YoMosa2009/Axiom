using System;
using System.Windows.Controls;

namespace Malx_AI
{
    /// <summary>
    /// Keeps a chat's ScrollViewer on the newest text while a reply streams, unless the reader
    /// has scrolled up to read something (see <see cref="ChatFollowRule"/>). The host forwards
    /// wheel turns to <see cref="NoteWheel"/>, because both chats handle the wheel themselves.
    /// </summary>
    internal sealed class ChatScrollFollower
    {
        private readonly ScrollViewer _viewer;

        public bool Following { get; private set; } = true;

        public ChatScrollFollower(ScrollViewer viewer)
        {
            _viewer = viewer ?? throw new ArgumentNullException(nameof(viewer));
            _viewer.ScrollChanged += OnScrollChanged;
        }

        /// <summary>A wheel turn: up stops following at once, before new text can pull the view back down.</summary>
        public void NoteWheel(int delta) => Following = ChatFollowRule.AfterWheel(Following, delta);

        /// <summary>Scrolls to the end only if the reader has not scrolled away.</summary>
        public void FollowIfFollowing()
        {
            if (Following)
                _viewer.ScrollToEnd();
        }

        /// <summary>The reader sent something or opened a chat: show the end and follow again.</summary>
        public void Resume()
        {
            Following = true;
            _viewer.ScrollToEnd();
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            // The position moved: by the reader (wheel, scrollbar, keys) or by a jump to the end.
            // Either way, following now means "ended at the bottom".
            if (e.VerticalChange != 0)
            {
                Following = ChatFollowRule.AfterUserScroll(_viewer.VerticalOffset, _viewer.ScrollableHeight);
                return;
            }

            // Only the content grew (a streamed token, a new card): stay on it while following.
            if ((e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0) && Following)
                _viewer.ScrollToEnd();
        }
    }
}
