using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Malx_AI;

/// <summary>
/// A run's activity as the owner's reference draws it: one summary line ("Thought 2 times, Ran
/// 2 commands") that opens and closes, a row per step with an icon for its kind, and thinking
/// rows that open to the thinking itself.
/// </summary>
/// <remarks>
/// The chat rebuilds a live card's document every second (its elapsed time changes), so which
/// parts are open is kept here by key, not in the controls, or every update would close them.
/// </remarks>
internal sealed class AgentActivityView : StackPanel
{
    /// <summary>A screenshot row was clicked; the Workplace opens the picture (file path) up close.</summary>
    public static event Action<string>? ScreenshotOpenRequested;

    private static readonly Dictionary<string, bool> OpenState = new(StringComparer.Ordinal);
    private static readonly Queue<string> OpenOrder = new();
    private const int MaxRemembered = 400;

    private static readonly Regex Counts = new(@"\s(\+\d+)\s(-\d+)(?=\s|$)", RegexOptions.Compiled);
    private static readonly Regex Reason = new(@"\s—\s", RegexOptions.Compiled);

    private static ControlTemplate? _bareTemplate;

    /// <summary>Starts the name of a finished list, which opens closed.</summary>
    public const string DonePrefix = "done-";

    private readonly string _key;
    private readonly StackPanel? _rows;
    private readonly Path? _chevron;

    /// <param name="lines">The step lines, as the card stores them.</param>
    /// <param name="key">Identifies this list across rebuilds; open/closed state is kept under it.</param>
    /// <param name="openByDefault">Whether the list starts open (a live run) or closed (a finished one).</param>
    /// <param name="summary">The summary line, when the rows shown are not the whole run.</param>
    public AgentActivityView(IReadOnlyList<string> lines, string key, bool openByDefault, string? summary = null)
    {
        _key = key;
        Margin = new Thickness(0, 2, 0, 4);
        List<ActivityRow> rows = lines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(AgentActivityRows.Parse).ToList();
        if (rows.Count == 0)
            return;

        bool open = IsOpen(key, openByDefault);
        ActivityKind headerKind = rows.Any(r => r.Kind == ActivityKind.Thought)
            ? ActivityKind.Thought
            : rows.FirstOrDefault(r => r.Kind != ActivityKind.Folded)?.Kind ?? ActivityKind.Other;

        var headerText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(summary) ? AgentActivityRows.Summary(lines) : summary,
            FontSize = 13,
            // Set, not inherited: inside a chat document the paragraph line height would apply.
            LineHeight = 19,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        headerText.SetResourceReference(TextBlock.ForegroundProperty, "DarkSecondaryBrush");
        _chevron = new Path
        {
            Data = Geometry.Parse("M0,0 L4,4 L8,0"),
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 8,
            Height = 5,
            Margin = new Thickness(7, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(open ? 0 : -90)
        };
        _chevron.SetResourceReference(Shape.StrokeProperty, "MutedTextBrush");

        var headerContent = new StackPanel { Orientation = Orientation.Horizontal };
        headerContent.Children.Add(Icon(headerKind, failed: false));
        headerContent.Children.Add(headerText);
        headerContent.Children.Add(_chevron);
        ToggleButton header = Toggle(headerContent, open, "Steps the model took: " + headerText.Text);
        header.Checked += (_, _) => SetOpen(true);
        header.Unchecked += (_, _) => SetOpen(false);
        Hover(header, headerText);
        Children.Add(header);

        _rows = new StackPanel { Margin = new Thickness(0, 2, 0, 0), Visibility = open ? Visibility.Visible : Visibility.Collapsed };
        foreach (ActivityRow row in rows)
            _rows.Children.Add(BuildRow(row));
        Children.Add(_rows);
    }

    private void SetOpen(bool open)
    {
        Remember(_key, open);
        if (_rows != null)
            _rows.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (_chevron?.RenderTransform is RotateTransform rotate)
            rotate.Angle = open ? 0 : -90;
    }

    private UIElement BuildRow(ActivityRow row)
    {
        var text = new TextBlock
        {
            FontSize = 13,
            LineHeight = 19,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = row.Text.Length > 70 ? row.Text : null
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, row.Kind == ActivityKind.Folded ? "MutedTextBrush" : "DarkSecondaryBrush");
        AddText(text.Inlines, row);

        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(Icon(row.Kind, row.Failed));
        line.Children.Add(text);

        // A screenshot row opens the picture up close.
        if (row.Kind == ActivityKind.Screenshot && !string.IsNullOrWhiteSpace(row.Detail) && ScreenshotOpenRequested != null)
        {
            string picture = row.Detail!;
            var screenshotRow = new Border
            {
                Child = line,
                Padding = new Thickness(0, 3, 0, 3),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = "Open the screenshot"
            };
            screenshotRow.MouseEnter += (_, _) => text.TextDecorations = TextDecorations.Underline;
            screenshotRow.MouseLeave += (_, _) => text.TextDecorations = null;
            screenshotRow.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                ScreenshotOpenRequested?.Invoke(picture);
            };
            return screenshotRow;
        }

        if (row.Kind != ActivityKind.Thought || string.IsNullOrWhiteSpace(row.Detail))
            return new Border { Child = line, Padding = new Thickness(0, 3, 0, 3) };

        // A thinking row opens to the thinking, with a chevron that shows on hover and when open.
        string key = _key + "#" + StableHash(row.Detail!);
        bool open = IsOpen(key, false);
        var chevron = new Path
        {
            Data = Geometry.Parse("M0,0 L4,4 L0,8"),
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 5,
            Height = 8,
            Margin = new Thickness(8, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = open ? 1 : 0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(open ? 90 : 0)
        };
        chevron.SetResourceReference(Shape.StrokeProperty, "DarkSecondaryBrush");
        line.Children.Add(chevron);

        var detail = new TextBlock
        {
            Text = row.Detail,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            LineHeight = 19,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Margin = new Thickness(23, 2, 0, 6),
            Visibility = open ? Visibility.Visible : Visibility.Collapsed
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");

        ToggleButton toggle = Toggle(line, open, "Thinking process; open to read it");
        toggle.Padding = new Thickness(0, 3, 0, 3);
        toggle.Checked += (_, _) => Set(true);
        toggle.Unchecked += (_, _) => Set(false);
        toggle.MouseEnter += (_, _) => chevron.Opacity = 1;
        toggle.MouseLeave += (_, _) => chevron.Opacity = toggle.IsChecked == true ? 1 : 0;
        Hover(toggle, text);

        void Set(bool value)
        {
            Remember(key, value);
            detail.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            ((RotateTransform)chevron.RenderTransform).Angle = value ? 90 : 0;
            chevron.Opacity = value || toggle.IsMouseOver ? 1 : 0;
        }

        var panel = new StackPanel();
        panel.Children.Add(toggle);
        panel.Children.Add(detail);
        return panel;
    }

    private static void AddText(InlineCollection inlines, ActivityRow row)
    {
        string text = row.Text;
        // "… — why it failed" reads in the failure colour.
        string? reason = null;
        if (row.Failed)
        {
            Match split = Reason.Match(text);
            if (split.Success)
            {
                reason = text[(split.Index + split.Length)..];
                text = text[..split.Index];
            }
        }

        Match counts = Counts.Match(text);
        if (counts.Success)
        {
            inlines.Add(new Run(text[..counts.Index] + " "));
            inlines.Add(Colored(counts.Groups[1].Value + " ", "SuccessBrush"));
            inlines.Add(Colored(counts.Groups[2].Value, "DangerBrush"));
            inlines.Add(new Run(text[(counts.Index + counts.Length)..]));
        }
        else
        {
            inlines.Add(new Run(text));
        }
        if (reason != null)
            inlines.Add(Colored(" — " + reason, "DangerBrush"));
    }

    private static Run Colored(string text, string brushKey)
    {
        var run = new Run(text);
        run.SetResourceReference(TextElement.ForegroundProperty, brushKey);
        return run;
    }

    private static FrameworkElement Icon(ActivityKind kind, bool failed)
    {
        var path = new Path
        {
            Data = Geometry.Parse(AgentActivityRows.IconPath(kind)),
            StrokeThickness = 1.25,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.None
        };
        path.SetResourceReference(Shape.StrokeProperty, failed ? "DangerBrush" : "DarkSecondaryBrush");
        return new Viewbox
        {
            Child = new Canvas { Width = 16, Height = 16, Children = { path } },
            Width = 15,
            Height = 15,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static ToggleButton Toggle(UIElement content, bool isChecked, string name)
    {
        var toggle = new ToggleButton
        {
            Content = content,
            IsChecked = isChecked,
            Template = BareTemplate(),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(0, 3, 6, 3),
            Background = Brushes.Transparent,
            FocusVisualStyle = Application.Current?.TryFindResource("AxiomFocusVisual") as Style
        };
        AutomationProperties.SetName(toggle, name);
        return toggle;
    }

    private static void Hover(ToggleButton target, TextBlock text)
    {
        target.MouseEnter += (_, _) => text.SetResourceReference(TextBlock.ForegroundProperty, "NotebookTextBrush");
        target.MouseLeave += (_, _) => text.SetResourceReference(TextBlock.ForegroundProperty, "DarkSecondaryBrush");
    }

    private static ControlTemplate BareTemplate()
        => _bareTemplate ??= (ControlTemplate)XamlReader.Parse(
            "<ControlTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" TargetType=\"ToggleButton\">"
            + "<Border Background=\"{TemplateBinding Background}\" Padding=\"{TemplateBinding Padding}\"><ContentPresenter/></Border>"
            + "</ControlTemplate>");

    private static bool IsOpen(string key, bool fallback)
    {
        lock (OpenState)
            return OpenState.TryGetValue(key, out bool open) ? open : fallback;
    }

    private static void Remember(string key, bool open)
    {
        lock (OpenState)
        {
            if (!OpenState.ContainsKey(key))
            {
                OpenOrder.Enqueue(key);
                while (OpenOrder.Count > MaxRemembered)
                    OpenState.Remove(OpenOrder.Dequeue());
            }
            OpenState[key] = open;
        }
    }

    /// <summary>A short id that stays the same for the same text across runs of the app.</summary>
    public static string StableHash(string text)
    {
        unchecked
        {
            uint hash = 2166136261;
            foreach (char c in text)
                hash = (hash ^ c) * 16777619;
            return hash.ToString("x8");
        }
    }
}
