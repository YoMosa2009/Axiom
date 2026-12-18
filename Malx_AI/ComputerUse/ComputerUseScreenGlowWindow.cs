using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Malx_AI.ComputerUse
{
    /// <summary>
    /// A faint glow around the edges of the screen Computer Use is working on, in the theme's
    /// accent (gold by default), so it is obvious the AI is in control.
    /// </summary>
    /// <remarks>
    /// The window is click-through, never activates, and is excluded from screen capture
    /// (<c>WDA_EXCLUDEFROMCAPTURE</c>, Windows 10 2004+), so the model's screenshots never show it.
    /// If exclusion is unavailable the glow is not shown at all rather than polluting screenshots.
    /// </remarks>
    internal sealed class ComputerUseScreenGlowWindow : Window
    {
        private const int GwlExStyle = -20;
        private const int WsExTransparent = 0x00000020;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;
        private const uint WdaExcludeFromCapture = 0x00000011;
        private const double EdgeDip = 22;

        private readonly Grid _edges = new() { IsHitTestVisible = false };

        private ComputerUseScreenGlowWindow()
        {
            Title = "Computer Use glow";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;
            Content = _edges;

            Color accent = Application.Current?.TryFindResource("PrimaryAccentBrush") is SolidColorBrush brush
                ? brush.Color
                : Color.FromRgb(0xB8, 0x92, 0x4A);
            BuildEdges(accent);

            Left = 0;
            Top = 0;
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
        }

        /// <summary>Shows the glow, or returns null if it cannot be kept out of screenshots.</summary>
        public static ComputerUseScreenGlowWindow? TryShow()
        {
            try
            {
                var window = new ComputerUseScreenGlowWindow();
                var helper = new WindowInteropHelper(window);
                IntPtr hwnd = helper.EnsureHandle();
                int style = GetWindowLong(hwnd, GwlExStyle);
                SetWindowLong(hwnd, GwlExStyle, style | WsExTransparent | WsExToolWindow | WsExNoActivate);
                if (!SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture))
                {
                    window.Close();
                    return null;
                }

                window.Show();
                window.StartBreathing();
                return window;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                or DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }

        /// <summary>Moves the glow to the monitor in a capture (physical pixels).</summary>
        public void CoverScreen(int screenX, int screenY, int width, int height)
        {
            if (width <= 0 || height <= 0)
                return;
            Point topLeft = ComputerUseScreenCapture.DipFromScreen(this, screenX, screenY);
            Point bottomRight = ComputerUseScreenCapture.DipFromScreen(this, screenX + width, screenY + height);
            Left = topLeft.X;
            Top = topLeft.Y;
            Width = Math.Max(1, bottomRight.X - topLeft.X);
            Height = Math.Max(1, bottomRight.Y - topLeft.Y);
        }

        private void BuildEdges(Color accent)
        {
            Color strong = Color.FromArgb(150, accent.R, accent.G, accent.B);
            Color clear = Color.FromArgb(0, accent.R, accent.G, accent.B);

            Rectangle Edge(Point start, Point end, HorizontalAlignment h, VerticalAlignment v, bool horizontal)
                => new()
                {
                    IsHitTestVisible = false,
                    HorizontalAlignment = h,
                    VerticalAlignment = v,
                    Width = horizontal ? double.NaN : EdgeDip,
                    Height = horizontal ? EdgeDip : double.NaN,
                    Fill = new LinearGradientBrush(strong, clear, start, end)
                };

            _edges.Children.Add(Edge(new Point(0, 0), new Point(0, 1), HorizontalAlignment.Stretch, VerticalAlignment.Top, true));
            _edges.Children.Add(Edge(new Point(0, 1), new Point(0, 0), HorizontalAlignment.Stretch, VerticalAlignment.Bottom, true));
            _edges.Children.Add(Edge(new Point(0, 0), new Point(1, 0), HorizontalAlignment.Left, VerticalAlignment.Stretch, false));
            _edges.Children.Add(Edge(new Point(1, 0), new Point(0, 0), HorizontalAlignment.Right, VerticalAlignment.Stretch, false));
            // A hairline at the very edge reads as a crisp frame under the soft glow.
            _edges.Children.Add(new Border
            {
                IsHitTestVisible = false,
                BorderThickness = new Thickness(1.5),
                BorderBrush = new SolidColorBrush(Color.FromArgb(170, accent.R, accent.G, accent.B))
            });
        }

        private void StartBreathing()
        {
            if (!SystemParameters.ClientAreaAnimation)
            {
                _edges.Opacity = 0.75;
                return;
            }

            var breathe = new DoubleAnimation(0.55, 0.95, TimeSpan.FromSeconds(2.2))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            _edges.BeginAnimation(OpacityProperty, breathe);
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    }
}
