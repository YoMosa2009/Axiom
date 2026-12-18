using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using ShapePath = System.Windows.Shapes.Path;

namespace Malx_AI.Controls
{
    /// <summary>
    /// A compact, expandable trace of what the model is doing or did: a header with a sparkle,
    /// a label (a shimmering active label while working, a faded-in settled label once done)
    /// and a rotating chevron, over a body of rows in one of four variants
    /// (<see cref="ThinkingTraceVariant"/>). All colours are theme resources.
    /// </summary>
    public partial class ThinkingTrace : UserControl
    {
        private static readonly Duration ChevronDuration = TimeSpan.FromMilliseconds(300);
        private static readonly Duration SettleFadeDuration = TimeSpan.FromMilliseconds(350);
        private static readonly Duration BodyDuration = TimeSpan.FromMilliseconds(400);
        private static readonly Duration GuideDuration = TimeSpan.FromMilliseconds(500);
        private static readonly Duration RowDuration = TimeSpan.FromMilliseconds(320);
        private static readonly Duration SpinnerTurn = TimeSpan.FromMilliseconds(700);
        private static readonly Duration ShimmerLoop = TimeSpan.FromMilliseconds(1400);
        private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");
        private static readonly string[] GlobeBrushKeys = ["PrimaryAccentBrush", "WarningBrush", "SuccessBrush"];

        // cubic-bezier(0.23, 1, 0.32, 1) is a strong ease-out; QuinticEase EaseOut is the closest built-in.
        private static readonly IEasingFunction BodyEase = Freeze(new QuinticEase { EasingMode = EasingMode.EaseOut });
        private static readonly IEasingFunction RowEase = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });

        public static readonly DependencyProperty IsWorkingProperty = DependencyProperty.Register(
            nameof(IsWorking), typeof(bool), typeof(ThinkingTrace),
            new PropertyMetadata(false, (d, e) => ((ThinkingTrace)d).OnIsWorkingChanged((bool)e.NewValue)));

        public static readonly DependencyProperty ActiveLabelProperty = DependencyProperty.Register(
            nameof(ActiveLabel), typeof(string), typeof(ThinkingTrace),
            new PropertyMetadata(ThinkingTraceModel.DefaultActiveLabel, (d, _) => ((ThinkingTrace)d).UpdateLabels(animateSettle: false)));

        public static readonly DependencyProperty SettledLabelProperty = DependencyProperty.Register(
            nameof(SettledLabel), typeof(string), typeof(ThinkingTrace),
            new PropertyMetadata(string.Empty, (d, _) => ((ThinkingTrace)d).UpdateLabels(animateSettle: false)));

        public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
            nameof(IsExpanded), typeof(bool), typeof(ThinkingTrace),
            new FrameworkPropertyMetadata(
                false,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                (d, _) => ((ThinkingTrace)d).ApplyExpanded(animate: true),
                CoerceIsExpanded));

        public static readonly DependencyProperty VariantProperty = DependencyProperty.Register(
            nameof(Variant), typeof(ThinkingTraceVariant), typeof(ThinkingTrace),
            new PropertyMetadata(ThinkingTraceVariant.Steps, (d, _) => ((ThinkingTrace)d).RebuildRows(fullRebuild: true)));

        public static readonly DependencyProperty ReasoningTextProperty = DependencyProperty.Register(
            nameof(ReasoningText), typeof(string), typeof(ThinkingTrace),
            new PropertyMetadata(string.Empty, (d, _) => ((ThinkingTrace)d).RebuildRows(fullRebuild: false)));

        public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(
            nameof(Rows), typeof(IEnumerable), typeof(ThinkingTrace),
            new PropertyMetadata(null, (d, e) => ((ThinkingTrace)d).OnRowsChanged(e.OldValue as IEnumerable, e.NewValue as IEnumerable)));

        public static readonly DependencyProperty SearchQueryProperty = DependencyProperty.Register(
            nameof(SearchQuery), typeof(string), typeof(ThinkingTrace),
            new PropertyMetadata(string.Empty, (d, _) => ((ThinkingTrace)d).RebuildRows(fullRebuild: false)));

        public static readonly DependencyProperty MoreCountProperty = DependencyProperty.Register(
            nameof(MoreCount), typeof(int), typeof(ThinkingTrace),
            new PropertyMetadata(0, (d, _) => ((ThinkingTrace)d).RebuildRows(fullRebuild: false)));

        // Theme inks for the shimmer gradient, kept current through resource references.
        private static readonly DependencyProperty InkProperty = DependencyProperty.Register(
            "Ink", typeof(Brush), typeof(ThinkingTrace),
            new PropertyMetadata(null, (d, _) => ((ThinkingTrace)d).UpdateShimmerColors()));

        private static readonly DependencyProperty MutedInkProperty = DependencyProperty.Register(
            "MutedInk", typeof(Brush), typeof(ThinkingTrace),
            new PropertyMetadata(null, (d, _) => ((ThinkingTrace)d).UpdateShimmerColors()));

        private readonly TranslateTransform _shimmerShift = new(-1, 0);
        private readonly LinearGradientBrush _shimmerBrush;
        private readonly HashSet<int> _selectedRows = new();
        private INotifyCollectionChanged? _observedRows;
        private DateTime? _workStartedUtc;
        private TimeSpan? _workElapsed;
        private bool _userToggled;
        private bool _userExpandedChoice;
        private bool _shimmerRunning;
        private int _renderedRowCount;
        private int _expandGeneration;

        public ThinkingTrace()
        {
            InitializeComponent();

            _shimmerBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                SpreadMethod = GradientSpreadMethod.Pad,
                RelativeTransform = _shimmerShift
            };
            // ink-3 35% -> ink 50% -> ink-3 65%
            _shimmerBrush.GradientStops.Add(new GradientStop(Colors.Gray, 0.0));
            _shimmerBrush.GradientStops.Add(new GradientStop(Colors.Gray, 0.35));
            _shimmerBrush.GradientStops.Add(new GradientStop(Colors.White, 0.5));
            _shimmerBrush.GradientStops.Add(new GradientStop(Colors.Gray, 0.65));
            _shimmerBrush.GradientStops.Add(new GradientStop(Colors.Gray, 1.0));

            SetResourceReference(InkProperty, "NotebookTextBrush");
            SetResourceReference(MutedInkProperty, "MutedTextBrush");

            RowsPanel.SizeChanged += RowsPanel_SizeChanged;
            RowsPanel.ContextMenu = BuildCopyMenu();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            IsVisibleChanged += (_, _) => RefreshShimmer();

            UpdateLabels(animateSettle: false);
            UpdateChevronVisibility();
        }

        /// <summary>True while the model is still working: the header shimmers the active label.</summary>
        public bool IsWorking
        {
            get => (bool)GetValue(IsWorkingProperty);
            set => SetValue(IsWorkingProperty, value);
        }

        /// <summary>What the header says while working, e.g. "Thinking" or "Searching the web".</summary>
        public string ActiveLabel
        {
            get => (string)GetValue(ActiveLabelProperty);
            set => SetValue(ActiveLabelProperty, value);
        }

        /// <summary>
        /// What the header says once done, e.g. "Thought for 4 seconds". Empty uses a default for
        /// the variant (measured time for reasoning, "Ran 3 tools" for coding, ...).
        /// </summary>
        public string SettledLabel
        {
            get => (string)GetValue(SettledLabelProperty);
            set => SetValue(SettledLabelProperty, value);
        }

        /// <summary>
        /// Whether the body is open. Opens while working and closes when done, unless the user
        /// toggled it: from then on their choice wins.
        /// </summary>
        public bool IsExpanded
        {
            get => (bool)GetValue(IsExpandedProperty);
            set => SetValue(IsExpandedProperty, value);
        }

        public ThinkingTraceVariant Variant
        {
            get => (ThinkingTraceVariant)GetValue(VariantProperty);
            set => SetValue(VariantProperty, value);
        }

        /// <summary>The reasoning shown as paragraphs by the <see cref="ThinkingTraceVariant.Reasoning"/> variant.</summary>
        public string ReasoningText
        {
            get => (string)GetValue(ReasoningTextProperty);
            set => SetValue(ReasoningTextProperty, value);
        }

        /// <summary><see cref="ThinkingTraceRow"/> items for the Steps, Search and Coding variants.</summary>
        public IEnumerable? Rows
        {
            get => (IEnumerable?)GetValue(RowsProperty);
            set => SetValue(RowsProperty, value);
        }

        /// <summary>The query row of the <see cref="ThinkingTraceVariant.Search"/> variant (optional).</summary>
        public string SearchQuery
        {
            get => (string)GetValue(SearchQueryProperty);
            set => SetValue(SearchQueryProperty, value);
        }

        /// <summary>The "+N more" footer of the <see cref="ThinkingTraceVariant.Search"/> variant.</summary>
        public int MoreCount
        {
            get => (int)GetValue(MoreCountProperty);
            set => SetValue(MoreCountProperty, value);
        }

        private static bool MotionEnabled => SystemParameters.ClientAreaAnimation;

        // ───────────────────────────────── lifecycle

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_observedRows == null && Rows is INotifyCollectionChanged observable)
            {
                _observedRows = observable;
                _observedRows.CollectionChanged += Rows_CollectionChanged;
            }

            if (IsWorking && !_userToggled && !IsExpanded)
                SetCurrentValue(IsExpandedProperty, true);

            RebuildRows(fullRebuild: true);
            UpdateLabels(animateSettle: false);
            ApplyExpanded(animate: false);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            StopShimmer();
            if (_observedRows != null)
            {
                _observedRows.CollectionChanged -= Rows_CollectionChanged;
                _observedRows = null;
            }
        }

        // ───────────────────────────────── state changes

        private void OnIsWorkingChanged(bool working)
        {
            if (working)
            {
                _workStartedUtc = DateTime.UtcNow;
                _workElapsed = null;
            }
            else if (_workStartedUtc is DateTime started)
            {
                _workElapsed = DateTime.UtcNow - started;
                _workStartedUtc = null;
            }

            if (!_userToggled)
                SetCurrentValue(IsExpandedProperty, working);

            UpdateLabels(animateSettle: !working && IsLoaded);
            RebuildRows(fullRebuild: true);
        }

        private static object CoerceIsExpanded(DependencyObject d, object baseValue)
        {
            var trace = (ThinkingTrace)d;
            return trace._userToggled ? trace._userExpandedChoice : baseValue;
        }

        private void HeaderButton_Click(object sender, RoutedEventArgs e)
        {
            _userToggled = true;
            _userExpandedChoice = !IsExpanded;
            SetCurrentValue(IsExpandedProperty, _userExpandedChoice);
            e.Handled = true;
        }

        private void OnRowsChanged(IEnumerable? oldRows, IEnumerable? newRows)
        {
            if (oldRows is INotifyCollectionChanged oldObservable && ReferenceEquals(oldObservable, _observedRows))
            {
                oldObservable.CollectionChanged -= Rows_CollectionChanged;
                _observedRows = null;
            }

            if (newRows is INotifyCollectionChanged newObservable && IsLoaded)
            {
                _observedRows = newObservable;
                _observedRows.CollectionChanged += Rows_CollectionChanged;
            }

            _selectedRows.Clear();
            _renderedRowCount = 0;
            RebuildRows(fullRebuild: true);
        }

        private void Rows_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (Dispatcher.CheckAccess())
                RebuildRows(fullRebuild: false);
            else
                Dispatcher.BeginInvoke(() => RebuildRows(fullRebuild: false));
        }

        // ───────────────────────────────── header

        private string EffectiveSettledLabel()
        {
            string settled = SettledLabel;
            if (!string.IsNullOrWhiteSpace(settled))
                return settled.Trim();
            return ThinkingTraceModel.DefaultSettledLabel(Variant, _workElapsed, CurrentRows());
        }

        private void UpdateLabels(bool animateSettle)
        {
            if (ActiveLabelText == null)
                return;

            string active = string.IsNullOrWhiteSpace(ActiveLabel) ? ThinkingTraceModel.DefaultActiveLabel : ActiveLabel.Trim();
            string settled = EffectiveSettledLabel();
            ActiveLabelText.Text = active;
            SettledLabelText.Text = settled;

            if (IsWorking)
            {
                SettledLabelText.BeginAnimation(OpacityProperty, null);
                SettledLabelText.Visibility = Visibility.Collapsed;
                ActiveLabelText.Visibility = Visibility.Visible;
                AutomationProperties.SetName(HeaderButton, active);
                RefreshShimmer();
                return;
            }

            StopShimmer();
            bool wasHidden = SettledLabelText.Visibility != Visibility.Visible;
            ActiveLabelText.Visibility = Visibility.Collapsed;
            SettledLabelText.Visibility = Visibility.Visible;
            AutomationProperties.SetName(HeaderButton, settled);

            if (animateSettle && wasHidden && MotionEnabled)
            {
                SettledLabelText.Opacity = 0;
                SettledLabelText.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, SettleFadeDuration) { EasingFunction = RowEase });
            }
            else if (wasHidden)
            {
                SettledLabelText.BeginAnimation(OpacityProperty, null);
                SettledLabelText.Opacity = 1;
            }
        }

        private void RefreshShimmer()
        {
            if (IsWorking && IsLoaded && IsVisible)
                StartShimmer();
            else
                StopShimmer();
        }

        private void StartShimmer()
        {
            if (!MotionEnabled)
            {
                StopShimmer();
                return;
            }

            if (_shimmerRunning)
                return;

            UpdateShimmerColors();
            ActiveLabelText.Foreground = _shimmerBrush;
            _shimmerShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-1, 1, ShimmerLoop)
            {
                RepeatBehavior = RepeatBehavior.Forever
            });
            _shimmerRunning = true;
        }

        private void StopShimmer()
        {
            _shimmerShift.BeginAnimation(TranslateTransform.XProperty, null);
            _shimmerShift.X = -1;
            if (ActiveLabelText != null)
                ActiveLabelText.SetResourceReference(TextBlock.ForegroundProperty, "DarkSecondaryBrush");
            _shimmerRunning = false;
        }

        private void UpdateShimmerColors()
        {
            if (_shimmerBrush == null)
                return;
            Color ink = (GetValue(InkProperty) as SolidColorBrush)?.Color ?? Color.FromRgb(0xED, 0xE8, 0xE3);
            Color muted = (GetValue(MutedInkProperty) as SolidColorBrush)?.Color ?? Color.FromRgb(0x8A, 0x82, 0x79);
            GradientStopCollection stops = _shimmerBrush.GradientStops;
            stops[0].Color = muted;
            stops[1].Color = muted;
            stops[2].Color = ink;
            stops[3].Color = muted;
            stops[4].Color = muted;
        }

        // ───────────────────────────────── expand / collapse

        private void ApplyExpanded(bool animate)
        {
            if (BodyHost == null)
                return;

            animate = animate && IsLoaded && MotionEnabled;
            bool expanded = IsExpanded;
            int generation = ++_expandGeneration;

            double angle = expanded ? 180 : 0;
            if (animate)
                ChevronRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(angle, ChevronDuration) { EasingFunction = BodyEase });
            else
            {
                ChevronRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                ChevronRotate.Angle = angle;
            }

            AutomationProperties.SetHelpText(HeaderButton, expanded ? "Expanded" : "Collapsed");

            if (expanded)
            {
                BodyHost.Visibility = Visibility.Visible;
                if (!animate)
                {
                    BodyHost.BeginAnimation(HeightProperty, null);
                    BodyHost.BeginAnimation(OpacityProperty, null);
                    BodyHost.Height = double.NaN;
                    BodyHost.Opacity = 1;
                    SetGuideHeight(RowsPanel.ActualHeight, animate: false);
                    return;
                }

                double from = BodyHost.ActualHeight;
                double target = MeasureBodyHeight();
                var grow = new DoubleAnimation(from, target, BodyDuration) { EasingFunction = BodyEase };
                grow.Completed += (_, _) =>
                {
                    if (generation != _expandGeneration)
                        return;
                    BodyHost.Height = double.NaN;
                    BodyHost.BeginAnimation(HeightProperty, null);
                };
                BodyHost.BeginAnimation(HeightProperty, grow);
                BodyHost.BeginAnimation(OpacityProperty, new DoubleAnimation(1, BodyDuration) { EasingFunction = BodyEase });

                GuideLine.BeginAnimation(HeightProperty, new DoubleAnimation(0, Math.Max(0, target - RowsPanel.Margin.Top - RowsPanel.Margin.Bottom), GuideDuration) { EasingFunction = BodyEase });

                int index = 0;
                foreach (UIElement child in RowsPanel.Children)
                {
                    if (child is FrameworkElement element)
                        AnimateRowIn(element, index++);
                }
                return;
            }

            if (!animate || BodyHost.Visibility != Visibility.Visible)
            {
                BodyHost.BeginAnimation(HeightProperty, null);
                BodyHost.BeginAnimation(OpacityProperty, null);
                BodyHost.Height = 0;
                BodyHost.Opacity = 0;
                BodyHost.Visibility = Visibility.Collapsed;
                return;
            }

            var shrink = new DoubleAnimation(BodyHost.ActualHeight, 0, BodyDuration) { EasingFunction = BodyEase };
            shrink.Completed += (_, _) =>
            {
                if (generation != _expandGeneration)
                    return;
                BodyHost.Height = 0;
                BodyHost.BeginAnimation(HeightProperty, null);
                BodyHost.Visibility = Visibility.Collapsed;
            };
            BodyHost.BeginAnimation(HeightProperty, shrink);
            BodyHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, BodyDuration) { EasingFunction = BodyEase });
        }

        private double MeasureBodyHeight()
        {
            if (RowsPanel.Children.Count == 0)
                return 0;

            double width = BodyHost.ActualWidth > 0 ? BodyHost.ActualWidth : ActualWidth;
            if (width <= 0 || double.IsNaN(width))
                width = 600;
            BodyContent.Measure(new Size(width, double.PositiveInfinity));
            return BodyContent.DesiredSize.Height;
        }

        private void RowsPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!e.HeightChanged)
                return;
            SetGuideHeight(e.NewSize.Height, animate: IsExpanded && IsLoaded);
        }

        private void SetGuideHeight(double height, bool animate)
        {
            height = Math.Max(0, height);
            if (animate && MotionEnabled)
            {
                GuideLine.BeginAnimation(HeightProperty, new DoubleAnimation(height, GuideDuration) { EasingFunction = BodyEase });
                return;
            }
            GuideLine.BeginAnimation(HeightProperty, null);
            GuideLine.Height = height;
        }

        private void UpdateChevronVisibility()
        {
            if (Chevron != null)
                Chevron.Visibility = RowsPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // ───────────────────────────────── rows

        private IReadOnlyList<ThinkingTraceRow> CurrentRows()
            => Rows == null ? Array.Empty<ThinkingTraceRow>() : (IReadOnlyList<ThinkingTraceRow>)Rows.OfType<ThinkingTraceRow>().ToList();

        private bool CanAnimateNewRows => IsLoaded && IsExpanded && MotionEnabled;

        private void RebuildRows(bool fullRebuild)
        {
            if (RowsPanel == null)
                return;

            if (Variant == ThinkingTraceVariant.Reasoning)
                SyncParagraphs(fullRebuild);
            else
                RebuildDataRows();

            UpdateChevronVisibility();
            if (!IsWorking)
                UpdateLabels(animateSettle: false);
        }

        private void SyncParagraphs(bool fullRebuild)
        {
            IReadOnlyList<string> paragraphs = ThinkingTraceModel.SplitParagraphs(ReasoningText);
            if (fullRebuild || RowsPanel.Children.OfType<TextBlock>().Count() != RowsPanel.Children.Count)
                RowsPanel.Children.Clear();

            int newIndex = 0;
            for (int i = 0; i < paragraphs.Count; i++)
            {
                if (i < RowsPanel.Children.Count && RowsPanel.Children[i] is TextBlock existing)
                {
                    if (!string.Equals(existing.Text, paragraphs[i], StringComparison.Ordinal))
                        existing.Text = paragraphs[i];
                    continue;
                }

                TextBlock paragraph = CreateText(paragraphs[i], 13, FontWeights.Normal, "DarkSecondaryBrush", lineHeight: 21);
                paragraph.Margin = new Thickness(0, 1, 0, 9);
                RowsPanel.Children.Add(paragraph);
                if (CanAnimateNewRows && !fullRebuild)
                    AnimateRowIn(paragraph, newIndex++);
            }

            while (RowsPanel.Children.Count > paragraphs.Count)
                RowsPanel.Children.RemoveAt(RowsPanel.Children.Count - 1);
        }

        private void RebuildDataRows()
        {
            IReadOnlyList<ThinkingTraceRow> rows = CurrentRows();
            int previousCount = _renderedRowCount;
            RowsPanel.Children.Clear();

            int activeIndex = ThinkingTraceModel.ActiveStepIndex(rows, IsWorking);
            int resultIndex = 0;
            int newIndex = 0;

            if (Variant == ThinkingTraceVariant.Search && !string.IsNullOrWhiteSpace(SearchQuery))
                RowsPanel.Children.Add(CreateSearchQueryRow(SearchQuery.Trim()));

            for (int i = 0; i < rows.Count; i++)
            {
                ThinkingTraceRow row = rows[i];
                FrameworkElement element = row.Kind switch
                {
                    ThinkingTraceRowKind.SearchQuery => CreateSearchQueryRow(row.Text),
                    ThinkingTraceRowKind.SearchResult => CreateSearchResultRow(row, resultIndex++),
                    ThinkingTraceRowKind.Paragraph => CreateParagraphRow(row.Text),
                    ThinkingTraceRowKind.Read or ThinkingTraceRowKind.Edit or ThinkingTraceRowKind.Run => CreateCodingRow(row, i),
                    _ when Variant == ThinkingTraceVariant.Coding => CreateCodingRow(row, i),
                    _ => CreateStepRow(row, i == activeIndex)
                };
                RowsPanel.Children.Add(element);
                if (i >= previousCount && CanAnimateNewRows)
                    AnimateRowIn(element, newIndex++);
            }

            if (Variant == ThinkingTraceVariant.Search && MoreCount > 0)
            {
                TextBlock more = CreateText(ThinkingTraceModel.FormatMoreCount(MoreCount), 12, FontWeights.Normal, "MutedTextBrush", lineHeight: 18);
                more.Margin = new Thickness(6, 4, 0, 0);
                RowsPanel.Children.Add(more);
            }

            _renderedRowCount = rows.Count;
        }

        private static void AnimateRowIn(FrameworkElement element, int indexAmongNew)
        {
            if (!MotionEnabled)
            {
                element.BeginAnimation(OpacityProperty, null);
                element.Opacity = 1;
                element.RenderTransform = Transform.Identity;
                return;
            }

            TimeSpan begin = ThinkingTraceModel.StaggerDelay(indexAmongNew);
            var shift = new TranslateTransform(0, 8);
            element.RenderTransform = shift;
            element.Opacity = 0;
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, RowDuration) { BeginTime = begin, EasingFunction = RowEase });
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, RowDuration) { BeginTime = begin, EasingFunction = RowEase });
        }

        private static TextBlock CreateText(string text, double fontSize, FontWeight weight, string brushKey, double lineHeight, bool mono = false)
        {
            var block = new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = weight,
                LineHeight = lineHeight,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (mono)
                block.FontFamily = MonoFont;
            else
                block.SetResourceReference(TextBlock.FontFamilyProperty, "AppUiFont");
            block.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            return block;
        }

        private static ShapePath CreateStrokeIcon(string data, double size, string brushKey, double thickness = 1.6)
        {
            var path = new ShapePath
            {
                Data = Geometry.Parse(data),
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            path.SetResourceReference(Shape.StrokeProperty, brushKey);
            return path;
        }

        private static FrameworkElement CreateSpinner()
        {
            var host = new Grid
            {
                Width = 11,
                Height = 11,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            var track = new Ellipse { StrokeThickness = 1.5 };
            track.SetResourceReference(Shape.StrokeProperty, "NotebookBorderBrush");
            var arc = new ShapePath
            {
                Data = Geometry.Parse("M5.5,0.75 A4.75,4.75 0 0 1 10.25,5.5"),
                StrokeThickness = 1.5,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            arc.SetResourceReference(Shape.StrokeProperty, "PrimaryAccentBrush");
            host.Children.Add(track);
            host.Children.Add(arc);

            if (MotionEnabled)
            {
                var rotate = new RotateTransform(0, 5.5, 5.5);
                host.RenderTransform = rotate;
                rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, SpinnerTurn) { RepeatBehavior = RepeatBehavior.Forever });
            }
            return host;
        }

        private static FrameworkElement CreateStepRow(ThinkingTraceRow row, bool isActive)
        {
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            FrameworkElement icon;
            if (isActive)
                icon = CreateSpinner();
            else if (row.IsDone)
                icon = CreateStrokeIcon("M20 6L9 17l-5-5", 12, "MutedTextBrush");
            else
            {
                var dot = new Ellipse { Width = 5, Height = 5, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3, 0, 0, 0) };
                dot.SetResourceReference(Shape.FillProperty, "MutedTextBrush");
                icon = dot;
            }
            icon.VerticalAlignment = VerticalAlignment.Top;
            icon.Margin = new Thickness(icon.Margin.Left, 4, 0, 0);
            grid.Children.Add(icon);

            TextBlock text = CreateText(row.Text, 12.5, FontWeights.Medium, isActive || !row.IsDone ? "NotebookTextBrush" : "DarkSecondaryBrush", lineHeight: 18);
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            return grid;
        }

        private static FrameworkElement CreateParagraphRow(string text)
        {
            TextBlock paragraph = CreateText(text, 13, FontWeights.Normal, "DarkSecondaryBrush", lineHeight: 21);
            paragraph.Margin = new Thickness(0, 1, 0, 9);
            return paragraph;
        }

        private static FrameworkElement CreateSearchQueryRow(string query)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 2, 0, 4) };
            ShapePath magnifier = CreateStrokeIcon("M4 10.5a6.5 6.5 0 1 0 13 0a6.5 6.5 0 1 0 -13 0 M20 20l-4.9-4.9", 12, "MutedTextBrush");
            magnifier.Margin = new Thickness(0, 0, 8, 0);
            panel.Children.Add(magnifier);
            TextBlock text = CreateText(query, 12.5, FontWeights.Normal, "DarkSecondaryBrush", lineHeight: 18);
            text.TextWrapping = TextWrapping.NoWrap;
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            panel.Children.Add(text);
            return panel;
        }

        private FrameworkElement CreateSearchResultRow(ThinkingTraceRow row, int resultIndex)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(Shape.FillProperty, GlobeBrushKeys[ThinkingTraceModel.GlobeColorIndex(resultIndex)]);
            grid.Children.Add(dot);

            string title = string.IsNullOrWhiteSpace(row.Text) ? ThinkingTraceModel.DomainOf(row.Url) : row.Text.Trim();
            TextBlock titleText = CreateText(title, 12.5, FontWeights.Normal, "NotebookTextBrush", lineHeight: 18);
            titleText.TextWrapping = TextWrapping.NoWrap;
            titleText.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(titleText, 1);
            grid.Children.Add(titleText);

            string detail = ThinkingTraceModel.ResultDetail(row);
            if (detail.Length > 0)
            {
                TextBlock detailText = CreateText(detail, 12, FontWeights.Normal, "MutedTextBrush", lineHeight: 18);
                detailText.TextWrapping = TextWrapping.NoWrap;
                detailText.Margin = new Thickness(10, 0, 0, 0);
                Grid.SetColumn(detailText, 2);
                grid.Children.Add(detailText);
            }

            bool openable = ThinkingTraceModel.IsOpenableUrl(row.Url);
            var button = new Button
            {
                Content = grid,
                Style = (Style)Resources["TraceRowButtonStyle"],
                Cursor = openable ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow,
                ToolTip = openable ? row.Url.Trim() : null,
                Margin = new Thickness(0, 1, 0, 1)
            };
            AutomationProperties.SetName(button, detail.Length > 0 ? $"{title}, {detail}" : title);
            if (openable)
            {
                string url = row.Url.Trim();
                button.Click += (_, _) => OpenUrl(url);
            }
            return button;
        }

        private FrameworkElement CreateCodingRow(ThinkingTraceRow row, int rowIndex)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            string verb = ThinkingTraceModel.CodingVerb(row.Kind);
            if (verb.Length > 0)
            {
                panel.Children.Add(CreateText(verb, 12.5, FontWeights.Medium, "NotebookTextBrush", lineHeight: 18));
                TextBlock target = CreateText(row.Text.Trim(), 12, FontWeights.Normal, "DarkSecondaryBrush", lineHeight: 18, mono: true);
                target.TextWrapping = TextWrapping.NoWrap;
                target.TextTrimming = TextTrimming.CharacterEllipsis;
                target.Margin = new Thickness(6, 0, 0, 0);
                panel.Children.Add(target);
            }
            else
            {
                panel.Children.Add(CreateText(row.Text.Trim(), 12.5, FontWeights.Normal, "DarkSecondaryBrush", lineHeight: 18));
            }

            if (row.Kind == ThinkingTraceRowKind.Edit)
            {
                string adds = ThinkingTraceModel.FormatAdditions(row.Additions);
                string dels = ThinkingTraceModel.FormatDeletions(row.Deletions);
                if (adds.Length > 0)
                {
                    TextBlock addText = CreateText(adds, 11, FontWeights.Normal, "SuccessBrush", lineHeight: 18, mono: true);
                    addText.Margin = new Thickness(8, 0, 0, 0);
                    panel.Children.Add(addText);
                }
                if (dels.Length > 0)
                {
                    TextBlock delText = CreateText(dels, 11, FontWeights.Normal, "DangerBrush", lineHeight: 18, mono: true);
                    delText.Margin = new Thickness(adds.Length > 0 ? 5 : 8, 0, 0, 0);
                    panel.Children.Add(delText);
                }
            }

            var toggle = new ToggleButton
            {
                Content = panel,
                Style = (Style)Resources["TraceRowToggleStyle"],
                IsChecked = _selectedRows.Contains(rowIndex),
                Margin = new Thickness(0, 1, 0, 1)
            };
            AutomationProperties.SetName(toggle, ThinkingTraceModel.DescribeRow(row));
            toggle.Checked += (_, _) => _selectedRows.Add(rowIndex);
            toggle.Unchecked += (_, _) => _selectedRows.Remove(rowIndex);
            return toggle;
        }

        private static void OpenUrl(string url)
        {
            if (!ThinkingTraceModel.IsOpenableUrl(url))
                return;
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        // ───────────────────────────────── copy

        private ContextMenu BuildCopyMenu()
        {
            var copy = new MenuItem { Header = "Copy" };
            copy.Click += (_, _) =>
            {
                string text = DescribeBodyText();
                if (string.IsNullOrWhiteSpace(text))
                    return;
                try
                {
                    Clipboard.SetText(text);
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                }
            };
            return new ContextMenu { Items = { copy } };
        }

        private string DescribeBodyText()
        {
            if (Variant == ThinkingTraceVariant.Reasoning)
                return ReasoningText ?? string.Empty;

            var builder = new StringBuilder();
            if (Variant == ThinkingTraceVariant.Search && !string.IsNullOrWhiteSpace(SearchQuery))
                builder.AppendLine(SearchQuery.Trim());
            foreach (ThinkingTraceRow row in CurrentRows())
            {
                string line = row.Kind == ThinkingTraceRowKind.SearchResult && ThinkingTraceModel.IsOpenableUrl(row.Url)
                    ? $"{row.Text.Trim()} ({row.Url.Trim()})"
                    : ThinkingTraceModel.DescribeRow(row);
                builder.AppendLine(line);
            }
            return builder.ToString().TrimEnd();
        }

        private static IEasingFunction Freeze(EasingFunctionBase ease)
        {
            ease.Freeze();
            return ease;
        }
    }
}
