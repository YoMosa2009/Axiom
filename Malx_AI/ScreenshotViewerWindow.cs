using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace Malx_AI
{
    /// <summary>
    /// A model's screenshot, up close, over the app. A pencil under it opens three pens (red,
    /// yellow, blue) to mark it up; once something is drawn, Done saves the marked-up picture and
    /// hands it to <see cref="Attach"/> (Workplace adds it to the message being written).
    /// </summary>
    /// <remarks>Owner request, 2026-12-20.</remarks>
    internal sealed class ScreenshotViewerWindow : Window
    {
        private static readonly (string Name, Color Color)[] Pens =
        [
            ("Red", Color.FromRgb(0xE5, 0x48, 0x4D)),
            ("Yellow", Color.FromRgb(0xF5, 0xC2, 0x3B)),
            ("Blue", Color.FromRgb(0x3B, 0x82, 0xF6)),
        ];

        private readonly BitmapSource _image;
        private readonly Grid _surface;
        private readonly InkCanvas _ink;
        private readonly StackPanel _penRow;
        private readonly Button _doneButton;
        private readonly Button _pencilButton;
        private readonly Button _undoButton;
        private readonly Button _redoButton;
        private readonly StrokeCollection _redo = new();
        private bool _drawing;
        private readonly double _strokeWidth;

        /// <summary>Called with the saved PNG of the marked-up screenshot when the user presses Done.</summary>
        public Action<string>? Attach { get; set; }

        /// <summary>Where Done saves the marked-up picture.</summary>
        public string SaveFolder { get; set; } = System.IO.Path.GetTempPath();

        private ScreenshotViewerWindow(BitmapSource image)
        {
            _image = image;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Background = new SolidColorBrush(Color.FromArgb(0xD9, 0, 0, 0));
            Title = "Screenshot";
            // Pens scale with the picture so a mark looks the same on a small or a 4K capture.
            _strokeWidth = Math.Max(3, Math.Max(image.PixelWidth, image.PixelHeight) / 260.0);

            // The picture and the ink share one surface the size of the picture's pixels, scaled
            // to fit together, so what is drawn lands on the same pixels when it is saved.
            _ink = new InkCanvas
            {
                Background = Brushes.Transparent,
                EditingMode = InkCanvasEditingMode.None,
                Cursor = Cursors.Arrow,
                Width = image.PixelWidth,
                Height = image.PixelHeight
            };
            _ink.StrokeCollected += (_, _) =>
            {
                // A new mark ends what Redo could bring back.
                _redo.Clear();
                RefreshDrawingButtons();
            };
            _surface = new Grid { Width = image.PixelWidth, Height = image.PixelHeight };
            _surface.Children.Add(new Image { Source = image, Stretch = Stretch.Fill });
            _surface.Children.Add(_ink);
            var frame = new Border
            {
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Child = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.Both, Child = _surface }
            };

            _penRow = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, Margin = new Thickness(6, 0, 0, 0) };
            foreach ((string name, Color color) in Pens)
                _penRow.Children.Add(PenButton(name, color));
            _undoButton = GlyphButton("\uE7A7", "Undo (Ctrl+Z)", Undo);
            _redoButton = GlyphButton("\uE7A6", "Redo (Ctrl+Y)", Redo);
            _undoButton.Margin = new Thickness(8, 0, 4, 0);
            _penRow.Children.Add(_undoButton);
            _penRow.Children.Add(_redoButton);

            _doneButton = new Button
            {
                Content = "Done",
                Visibility = Visibility.Collapsed,
                Height = 32,
                Padding = new Thickness(16, 0, 16, 0),
                Margin = new Thickness(10, 0, 0, 0),
                ToolTip = "Attach the marked-up screenshot to your message"
            };
            _doneButton.SetResourceReference(StyleProperty, "PremiumButtonStyle");
            _doneButton.Click += (_, _) => Finish();

            // Labelled, not a bare icon: the owner had to hunt for an icon-only button.
            var pencilContent = new StackPanel { Orientation = Orientation.Horizontal };
            pencilContent.Children.Add(PencilIcon(null));
            var drawLabel = new TextBlock { Text = "Draw", FontSize = 13, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            drawLabel.SetResourceReference(TextBlock.ForegroundProperty, "NotebookTextBrush");
            pencilContent.Children.Add(drawLabel);
            _pencilButton = new Button
            {
                // The shared button style fixes Width at 24, which squeezed "pencil + Draw" to a dot.
                Width = double.NaN,
                MinWidth = 32,
                Height = 32,
                Padding = new Thickness(10, 0, 12, 0),
                ToolTip = "Draw on the screenshot",
                Content = pencilContent,
                Cursor = Cursors.Hand
            };
            _pencilButton.SetResourceReference(StyleProperty, "PanelToggleButtonStyle");
            AutomationProperties_SetName(_pencilButton, "Draw on the screenshot");
            _pencilButton.Click += (_, _) =>
            {
                _drawing = !_drawing;
                drawLabel.Text = _drawing ? "Stop drawing" : "Draw";
                _penRow.Visibility = _drawing ? Visibility.Visible : Visibility.Collapsed;
                if (_drawing)
                {
                    UsePen(_lastColor);
                }
                else
                {
                    _ink.EditingMode = InkCanvasEditingMode.None;
                    _ink.Cursor = Cursors.Arrow;
                }
            };

            // One toolbar, centred under the picture: Draw, then the pens, Undo and Redo once
            // drawing, then Done once there is something to attach.
            var toolRow = new StackPanel { Orientation = Orientation.Horizontal };
            toolRow.Children.Add(_pencilButton);
            toolRow.Children.Add(_penRow);
            toolRow.Children.Add(_doneButton);
            var tools = new Border
            {
                Child = toolRow,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 12, 0, 0),
                Padding = new Thickness(6),
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1)
            };
            tools.SetResourceReference(Border.BackgroundProperty, "NotebookSurfaceBrush");
            tools.SetResourceReference(Border.BorderBrushProperty, "NotebookBorderBrush");

            var column = new Grid { Margin = new Thickness(48, 40, 48, 32) };
            column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            column.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            column.Children.Add(frame);
            Grid.SetRow(tools, 1);
            column.Children.Add(tools);
            // Clicking the dark backdrop closes; clicks on the picture or the buttons do not.
            frame.MouseLeftButtonDown += (_, e) => e.Handled = true;
            tools.MouseLeftButtonDown += (_, e) => e.Handled = true;

            var close = new Button
            {
                Content = "\u2715",
                Width = 32,
                Height = 32,
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 6, 8, 0),
                ToolTip = "Close (Esc)"
            };
            close.SetResourceReference(StyleProperty, "PanelToggleButtonStyle");
            close.Click += (_, _) => Close();

            var root = new Grid();
            root.Children.Add(column);
            root.Children.Add(close);
            Content = root;

            MouseLeftButtonDown += (_, _) => Close();
            KeyDown += (_, e) =>
            {
                bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                if (e.Key == Key.Escape)
                    Close();
                else if (ctrl && e.Key == Key.Z && !shift)
                    Undo();
                else if (ctrl && (e.Key == Key.Y || (e.Key == Key.Z && shift)))
                    Redo();
            };
            RefreshDrawingButtons();
        }

        /// <summary>Opens the screenshot at <paramref name="source"/> (a file path or data: URL) over <paramref name="owner"/>.</summary>
        public static ScreenshotViewerWindow? TryCreate(string source, Window? owner)
        {
            BitmapSource? image = Load(source);
            if (image == null)
                return null;
            var window = new ScreenshotViewerWindow(image);
            if (owner != null)
            {
                window.Owner = owner;
                // Cover the app window, maximised or not.
                if (owner.WindowState == WindowState.Maximized)
                {
                    window.WindowState = WindowState.Maximized;
                }
                else
                {
                    window.WindowStartupLocation = WindowStartupLocation.Manual;
                    window.Left = owner.Left;
                    window.Top = owner.Top;
                    window.Width = owner.ActualWidth;
                    window.Height = owner.ActualHeight;
                }
            }
            else
            {
                window.WindowState = WindowState.Maximized;
            }
            return window;
        }

        private static BitmapSource? Load(string source)
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                if (source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    int comma = source.IndexOf(',');
                    if (comma < 0)
                        return null;
                    bitmap.StreamSource = new MemoryStream(Convert.FromBase64String(source[(comma + 1)..]));
                }
                else if (File.Exists(source))
                {
                    bitmap.UriSource = new Uri(source, UriKind.Absolute);
                }
                else
                {
                    return null;
                }
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private Button PenButton(string name, Color color)
        {
            var button = new Button
            {
                Width = 32,
                Height = 32,
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = name + " pen",
                Content = PencilIcon(new SolidColorBrush(color)),
                Tag = color,
                BorderThickness = new Thickness(1.5),
                Cursor = Cursors.Hand
            };
            button.SetResourceReference(StyleProperty, "PanelToggleButtonStyle");
            AutomationProperties_SetName(button, name + " pen");
            button.Click += (_, _) => UsePen(color);
            return button;
        }

        private void Undo()
        {
            if (_ink.Strokes.Count == 0)
                return;
            Stroke last = _ink.Strokes[^1];
            _ink.Strokes.Remove(last);
            _redo.Add(last);
            RefreshDrawingButtons();
        }

        private void Redo()
        {
            if (_redo.Count == 0)
                return;
            Stroke next = _redo[^1];
            _redo.Remove(next);
            _ink.Strokes.Add(next);
            RefreshDrawingButtons();
        }

        private void RefreshDrawingButtons()
        {
            _undoButton.IsEnabled = _ink.Strokes.Count > 0;
            _redoButton.IsEnabled = _redo.Count > 0;
            // Unavailable (nothing to undo or redo yet) reads as dimmed, not as a blank grey tile.
            _undoButton.Opacity = _undoButton.IsEnabled ? 1 : 0.55;
            _redoButton.Opacity = _redoButton.IsEnabled ? 1 : 0.55;
            _undoButton.ToolTip = _undoButton.IsEnabled ? "Undo (Ctrl+Z)" : "Undo (nothing to undo yet)";
            _redoButton.ToolTip = _redoButton.IsEnabled ? "Redo (Ctrl+Y)" : "Redo (available after you undo)";
            _doneButton.Visibility = _ink.Strokes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private Button GlyphButton(string glyph, string tip, Action action)
        {
            var icon = new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.SetResourceReference(TextBlock.ForegroundProperty, "NotebookTextBrush");
            var button = new Button { Width = 32, Height = 32, Margin = new Thickness(0, 0, 4, 0), ToolTip = tip, Content = icon, Cursor = Cursors.Hand };
            button.SetResourceReference(StyleProperty, "PanelToggleButtonStyle");
            AutomationProperties_SetName(button, tip);
            button.Click += (_, _) => action();
            return button;
        }

        private Color _lastColor = Pens[0].Color;

        private void UsePen(Color color)
        {
            _lastColor = color;
            _ink.DefaultDrawingAttributes = new DrawingAttributes
            {
                Color = color,
                Width = _strokeWidth,
                Height = _strokeWidth,
                FitToCurve = true,
                IgnorePressure = true
            };
            _ink.EditingMode = InkCanvasEditingMode.Ink;
            _ink.Cursor = Cursors.Pen;
            foreach (UIElement child in _penRow.Children)
                if (child is Button { Tag: Color penColor } pen)
                {
                    bool chosen = penColor == color;
                    pen.Opacity = chosen ? 1 : 0.6;
                    pen.BorderBrush = chosen ? new SolidColorBrush(penColor) : null;
                }
        }

        /// <summary>A pencil drawn in strokes; theme-coloured when <paramref name="brush"/> is null.</summary>
        /// <summary>
        /// Windows' own pencil ("Edit" in Segoe Fluent Icons / MDL2), so it reads as a pencil at any
        /// size; theme-coloured when <paramref name="brush"/> is null.
        /// </summary>
        private static TextBlock PencilIcon(Brush? brush)
        {
            var icon = new TextBlock
            {
                Text = "\uE70F",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (brush != null)
                icon.Foreground = brush;
            else
                icon.SetResourceReference(TextBlock.ForegroundProperty, "NotebookTextBrush");
            return icon;
        }

        private static void AutomationProperties_SetName(DependencyObject element, string name)
            => System.Windows.Automation.AutomationProperties.SetName(element, name);

        private void Finish()
        {
            if (_ink.Strokes.Count == 0)
                return;
            try
            {
                // Full size: the picture's own pixels with the ink drawn on them.
                var target = new RenderTargetBitmap(_image.PixelWidth, _image.PixelHeight, 96, 96, PixelFormats.Pbgra32);
                var visual = new DrawingVisual();
                using (DrawingContext context = visual.RenderOpen())
                {
                    context.DrawImage(_image, new Rect(0, 0, _image.PixelWidth, _image.PixelHeight));
                    _ink.Strokes.Draw(context);
                }
                target.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(target));
                Directory.CreateDirectory(SaveFolder);
                string path = System.IO.Path.Combine(SaveFolder, $"marked_screenshot_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}.png");
                using (var file = new FileStream(path, FileMode.Create))
                    encoder.Save(file);
                Attach?.Invoke(path);
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogErrorAsync("ScreenshotViewer.Save", ex);
            }
            Close();
        }
    }
}
