using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Malx_AI.ComputerUse
{
    public partial class ComputerUsePointerWindow : Window
    {
        private const int GwlExStyle = -20;
        private const int WsExTransparent = 0x00000020;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;

        public ComputerUsePointerWindow()
        {
            InitializeComponent();
            SourceInitialized += ComputerUsePointerWindow_SourceInitialized;
            ApplyThemeFill();
            Loaded += (_, _) => StartHaloPulse();
        }

        private void ApplyThemeFill()
        {
            Color bright = (Application.Current?.TryFindResource("AccentBrightBrush") as SolidColorBrush)?.Color
                ?? Color.FromRgb(0xF5, 0xD5, 0x91);
            Color deep = (Application.Current?.TryFindResource("PrimaryAccentBrush") as SolidColorBrush)?.Color
                ?? Color.FromRgb(0xB8, 0x92, 0x4A);
            var fill = new LinearGradientBrush(bright, deep, new Point(0, 0), new Point(1, 1));
            fill.Freeze();
            Arrow.Fill = fill;
        }

        private void StartHaloPulse()
        {
            if (!SystemParameters.ClientAreaAnimation)
                return;
            var grow = new DoubleAnimation(0.8, 1.35, TimeSpan.FromSeconds(1.1))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            HaloScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            HaloScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        }

        public void PlaceAtScreen(int screenX, int screenY)
        {
            System.Windows.Point dip = ComputerUseScreenCapture.DipFromScreen(this, screenX, screenY);
            Left = dip.X - 10;
            Top = dip.Y - 10;
        }

        private void ComputerUsePointerWindow_SourceInitialized(object? sender, EventArgs e)
        {
            var helper = new WindowInteropHelper(this);
            IntPtr hwnd = helper.Handle;
            if (hwnd == IntPtr.Zero)
                return;

            int style = GetWindowLong(hwnd, GwlExStyle);
            SetWindowLong(hwnd, GwlExStyle, style | WsExTransparent | WsExToolWindow | WsExNoActivate);
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    }
}
