using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Malx_AI
{
    /// <summary>
    /// Axiom's own message dialog, in the app's theme, with the same calls and results as
    /// <see cref="MessageBox.Show(string)"/>. The stock Windows box (grey, system font, native
    /// caption) was the most "generic desktop app" moment in Axiom. Falls back to the stock
    /// box if the app's resources are not there yet (startup and crash paths keep using it).
    /// </summary>
    internal static class AxiomDialog
    {
        public static MessageBoxResult Show(string text) =>
            Show(null, text, "Axiom", MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);

        public static MessageBoxResult Show(string text, string caption) =>
            Show(null, text, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None);

        public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons) =>
            Show(null, text, caption, buttons, MessageBoxImage.None, MessageBoxResult.None);

        public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons, MessageBoxImage image) =>
            Show(null, text, caption, buttons, image, MessageBoxResult.None);

        public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult) =>
            Show(null, text, caption, buttons, image, defaultResult);

        public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image) =>
            Show(owner, text, caption, buttons, image, MessageBoxResult.None);

        public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
        {
            Application? app = Application.Current;
            if (app == null)
                return Stock(owner, text, caption, buttons, image, defaultResult);
            if (!app.Dispatcher.CheckAccess())
                return app.Dispatcher.Invoke(() => Show(owner, text, caption, buttons, image, defaultResult));
            try
            {
                if (app.TryFindResource("NotebookBackgroundBrush") is not Brush)
                    return Stock(owner, text, caption, buttons, image, defaultResult);
                return ShowThemed(owner, text ?? string.Empty, caption ?? "Axiom", buttons, image, defaultResult);
            }
            catch (Exception)
            {
                return Stock(owner, text, caption, buttons, image, defaultResult);
            }
        }

        private static MessageBoxResult Stock(Window? owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult) =>
            owner != null
                ? MessageBox.Show(owner, text, caption, buttons, image, defaultResult)
                : MessageBox.Show(text, caption, buttons, image, defaultResult);

        /// <summary>The buttons, left to right, and which result each gives.</summary>
        internal static IReadOnlyList<(string Label, MessageBoxResult Result)> ButtonsFor(MessageBoxButton buttons) => buttons switch
        {
            MessageBoxButton.OKCancel => [("Cancel", MessageBoxResult.Cancel), ("OK", MessageBoxResult.OK)],
            MessageBoxButton.YesNo => [("No", MessageBoxResult.No), ("Yes", MessageBoxResult.Yes)],
            MessageBoxButton.YesNoCancel => [("Cancel", MessageBoxResult.Cancel), ("No", MessageBoxResult.No), ("Yes", MessageBoxResult.Yes)],
            _ => [("OK", MessageBoxResult.OK)]
        };

        /// <summary>What closing the dialog without a button means, like the stock box.</summary>
        internal static MessageBoxResult DismissResult(MessageBoxButton buttons) => buttons switch
        {
            MessageBoxButton.OK => MessageBoxResult.OK,
            MessageBoxButton.YesNo => MessageBoxResult.No,
            _ => MessageBoxResult.Cancel
        };

        private static MessageBoxResult ShowThemed(Window? owner, string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
        {
            owner ??= Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                ?? (Application.Current.MainWindow is { IsVisible: true } main ? main : null);

            var window = new Window
            {
                Title = caption,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight,
                ShowInTaskbar = owner == null,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                FontFamily = AppFonts.Ui,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };
            if (owner != null && !ReferenceEquals(owner, window))
                window.Owner = owner;
            window.SetResourceReference(Control.BackgroundProperty, "NotebookSurfaceBrush");
            window.SetResourceReference(Control.ForegroundProperty, "NotebookTextBrush");
            window.SourceInitialized += (_, _) => RoundCorners(window);

            var frame = new Border { BorderThickness = new Thickness(1), Padding = new Thickness(24, 20, 24, 18), MinWidth = 380, MaxWidth = 520 };
            frame.SetResourceReference(Border.BorderBrushProperty, "BorderStrongBrush");
            frame.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) try { window.DragMove(); } catch { } };

            var root = new StackPanel();
            var head = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 10) };
            (string glyph, string brush)? icon = image switch
            {
                MessageBoxImage.Error => ("", "DangerBrush"),
                MessageBoxImage.Warning => ("", "WarningBrush"),
                MessageBoxImage.Question => ("", "PrimaryAccentBrush"),
                MessageBoxImage.Information => ("", "PrimaryAccentBrush"),
                _ => null
            };
            if (icon is { } i)
            {
                var mark = new TextBlock { Text = i.glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 16, Margin = new Thickness(0, 2, 10, 0), VerticalAlignment = VerticalAlignment.Top };
                mark.SetResourceReference(TextBlock.ForegroundProperty, i.brush);
                DockPanel.SetDock(mark, Dock.Left);
                head.Children.Add(mark);
            }
            var title = new TextBlock { Text = CleanCaption(caption), FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            head.Children.Add(title);
            root.Children.Add(head);

            var body = new TextBox
            {
                Text = text.Trim(),
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Padding = new Thickness(0),
                FontSize = 13,
                MaxHeight = 360,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Focusable = true,
                IsTabStop = false,
                Cursor = Cursors.Arrow
            };
            body.SetResourceReference(Control.ForegroundProperty, "DarkSecondaryBrush");
            body.Template = PlainTextBoxTemplate();
            AutomationProperties.SetName(body, "Message");
            root.Children.Add(body);

            MessageBoxResult result = DismissResult(buttons);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
            IReadOnlyList<(string Label, MessageBoxResult Result)> choices = ButtonsFor(buttons);
            MessageBoxResult primary = choices.Any(c => c.Result == defaultResult) ? defaultResult : choices[^1].Result;
            Button? focus = null;
            foreach ((string label, MessageBoxResult value) in choices)
            {
                bool isPrimary = value == primary;
                var button = new Button
                {
                    Content = label,
                    MinWidth = 84,
                    Height = 32,
                    Padding = new Thickness(16, 0, 16, 0),
                    Margin = new Thickness(8, 0, 0, 0),
                    IsDefault = isPrimary,
                    IsCancel = value == DismissResult(buttons) && choices.Count > 1
                };
                // A destructive yes (a warning asking to go ahead) is not painted as the inviting choice.
                bool accent = isPrimary && !(image == MessageBoxImage.Warning && value is MessageBoxResult.Yes or MessageBoxResult.OK && choices.Count > 1);
                button.SetResourceReference(FrameworkElement.StyleProperty, accent ? "PremiumButtonStyle" : "SubtleButtonStyle");
                AutomationProperties.SetName(button, label);
                button.Click += (_, _) => { result = value; window.Close(); };
                row.Children.Add(button);
                if (isPrimary)
                    focus = button;
            }
            root.Children.Add(row);
            frame.Child = root;
            window.Content = frame;
            window.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    result = DismissResult(buttons);
                    window.Close();
                    e.Handled = true;
                }
                else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && !body.IsKeyboardFocusWithin)
                {
                    try { Clipboard.SetText(caption + Environment.NewLine + Environment.NewLine + text); } catch { }
                    e.Handled = true;
                }
            };
            window.Loaded += (_, _) => focus?.Focus();
            window.ShowDialog();
            return result;
        }

        /// <summary>"Axiom — Error" reads as a window title; the dialog says "Error".</summary>
        internal static string CleanCaption(string caption)
        {
            string c = (caption ?? string.Empty).Trim();
            foreach (string prefix in new[] { "Axiom — ", "Axiom - ", "Axiom: " })
                if (c.StartsWith(prefix, StringComparison.Ordinal) && c.Length > prefix.Length)
                    return c[prefix.Length..];
            return c.Length == 0 ? "Axiom" : c;
        }

        private static ControlTemplate PlainTextBoxTemplate()
        {
            var template = new ControlTemplate(typeof(TextBox));
            var host = new FrameworkElementFactory(typeof(ScrollViewer)) { Name = "PART_ContentHost" };
            host.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
            template.VisualTree = host;
            return template;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private static void RoundCorners(Window window)
        {
            try
            {
                IntPtr handle = new WindowInteropHelper(window).Handle;
                int round = 2; // DWMWCP_ROUND, Windows 11; ignored on Windows 10
                DwmSetWindowAttribute(handle, 33, ref round, sizeof(int));
            }
            catch
            {
            }
        }
    }
}
