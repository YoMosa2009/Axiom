using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Malx_AI.Agent;

namespace Malx_AI
{
    /// <summary>
    /// The question card: a Workplace run that needs the user's decision calls ask_user, the
    /// card appears above the composer, and the run waits for the answer. When to allow it and
    /// how often is <see cref="AskUserPolicy"/>; this file is the card and the wait.
    /// </summary>
    public partial class WorkplaceView
    {
        private AskUserSession? _askUserSession;
        private TaskCompletionSource<IReadOnlyList<AskAnswer>?>? _pendingAsk;
        private AskUserRequest? _pendingAskRequest;
        private int _askPage;
        private List<HashSet<string>> _askSelections = new();
        private List<string> _askFreeText = new();
        private TextBox? _askOtherBox;

        /// <summary>Starts a run's question budget (the effort level and whether the model can use the tool).</summary>
        private int BeginAskUserSession(bool capableModel)
        {
            int budget = AskUserPolicy.Budget(EffortPolicy.Current, capableModel);
            _askUserSession = new AskUserSession(budget);
            return budget;
        }

        private bool IsAskUserAvailable => _askUserSession is { Budget: > 0 };

        /// <summary>The agent's ask_user call. Errors and refusals go back to the model as values.</summary>
        private async Task<AgentToolResult> AskUserFromAgentAsync(AgentToolCall call, CancellationToken token)
            => AgentToolResult.Ok(await AskUserCoreAsync(call.Arguments, token));

        /// <summary>The Single Model cloud loop's ask_user call.</summary>
        private Task<string> AskUserFromCloudToolAsync(JsonElement root, CancellationToken token)
        {
            var arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in root.EnumerateObject())
                {
                    arguments[property.Name] = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() ?? string.Empty
                        : property.Value.GetRawText();
                }
            }
            return AskUserCoreAsync(arguments, token);
        }

        private async Task<string> AskUserCoreAsync(IReadOnlyDictionary<string, string> arguments, CancellationToken token)
        {
            if (!AskUserRequest.TryParse(arguments, out AskUserRequest? request, out string error) || request == null)
                return "ERROR: " + error;

            AskUserSession session = _askUserSession ??= new AskUserSession(0);
            string? refusal = session.Refuse(request);
            if (refusal != null)
            {
                LogActivity("Agent question not shown: " + refusal.Split('\n')[0]);
                return refusal;
            }

            IReadOnlyList<AskAnswer>? answers = await ShowAskUserAsync(request, token);
            token.ThrowIfCancellationRequested();
            answers ??= request.Questions.Select(_ => AskAnswer.Skip).ToList();
            string result = session.RecordAnswers(request, answers);
            await Dispatcher.InvokeAsync(() => AppendChat("user", DescribeAnswersForChat(request, answers)));
            LogActivity($"Agent question answered ({session.Asked}/{session.Budget}).");
            return result;
        }

        private static string DescribeAnswersForChat(AskUserRequest request, IReadOnlyList<AskAnswer> answers)
        {
            var lines = new List<string>();
            for (int i = 0; i < request.Questions.Count; i++)
            {
                AskAnswer answer = i < answers.Count ? answers[i] : AskAnswer.Skip;
                string text = answer.Skipped
                    ? "Left it to Axiom"
                    : string.Join(", ", answer.Selected.Select(StripRecommended)
                        .Concat(string.IsNullOrWhiteSpace(answer.FreeText) ? [] : [answer.FreeText.Trim()]));
                if (text.Length == 0)
                    text = "Left it to Axiom";
                lines.Add(request.Questions.Count == 1 ? text : $"{request.Questions[i].Text} {text}");
            }
            return string.Join("\n", lines);
        }

        private static string StripRecommended(string label) =>
            Regex.Replace(label ?? string.Empty, @"\s*\(recommended\)\s*$", string.Empty, RegexOptions.IgnoreCase);

        private static bool IsRecommended(string label) =>
            Regex.IsMatch(label ?? string.Empty, @"\(recommended\)\s*$", RegexOptions.IgnoreCase);

        /// <summary>Shows the card and waits. Null when the run was stopped.</summary>
        private Task<IReadOnlyList<AskAnswer>?> ShowAskUserAsync(AskUserRequest request, CancellationToken token)
        {
            var completion = new TaskCompletionSource<IReadOnlyList<AskAnswer>?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.Invoke(() =>
            {
                _pendingAsk?.TrySetResult(null);
                _pendingAsk = completion;
                _pendingAskRequest = request;
                _askPage = 0;
                _askSelections = request.Questions.Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToList();
                _askFreeText = request.Questions.Select(_ => string.Empty).ToList();
                RenderAskPage();
                AgentQuestionPanel.Visibility = Visibility.Visible;
                ReportAgentActivity("Waiting for your answer");
                // A run in the background tells the user it is waiting (toast only when Axiom is not in front).
                CouncilRunFinished?.Invoke("Axiom has a question for you. Open Axiom to answer it.");
            });

            CancellationTokenRegistration registration = token.Register(() =>
            {
                completion.TrySetResult(null);
                Dispatcher.BeginInvoke(HideAskPanel);
            });
            return completion.Task.ContinueWith(task =>
            {
                registration.Dispose();
                return task.Result;
            }, TaskScheduler.Default);
        }

        private void HideAskPanel()
        {
            if (AgentQuestionPanel != null)
                AgentQuestionPanel.Visibility = Visibility.Collapsed;
            AgentQuestionHost?.Children.Clear();
            _askOtherBox = null;
            _pendingAskRequest = null;
        }

        private void CompleteAsk(bool skipAll)
        {
            AskUserRequest? request = _pendingAskRequest;
            TaskCompletionSource<IReadOnlyList<AskAnswer>?>? pending = _pendingAsk;
            if (request == null || pending == null)
                return;
            SaveAskFreeText();
            var answers = new List<AskAnswer>();
            for (int i = 0; i < request.Questions.Count; i++)
            {
                if (skipAll)
                {
                    answers.Add(AskAnswer.Skip);
                    continue;
                }
                string free = _askFreeText[i].Trim();
                List<string> picked = request.Questions[i].Options
                    .Select(o => o.Label)
                    .Where(label => _askSelections[i].Contains(label))
                    .ToList();
                answers.Add(picked.Count == 0 && free.Length == 0 ? AskAnswer.Skip : new AskAnswer(picked, free, false));
            }
            _pendingAsk = null;
            HideAskPanel();
            ReportAgentActivity("Working");
            pending.TrySetResult(answers);
        }

        /// <summary>
        /// Text sent from the composer while a question is open answers it (the rest of the
        /// card is answered as chosen so far). Returns true when it did.
        /// </summary>
        private bool TryAnswerPendingQuestionFromComposer()
        {
            if (_pendingAsk == null || _pendingAskRequest == null)
                return false;
            string text = (QueryInput.Text ?? string.Empty).Trim();
            if (text.Length == 0)
                return false;
            _askFreeText[_askPage] = text;
            if (_askOtherBox != null)
                _askOtherBox.Text = text;
            QueryInput.Clear();
            CompleteAsk(skipAll: false);
            return true;
        }

        private void SaveAskFreeText()
        {
            if (_askOtherBox != null && _askPage < _askFreeText.Count)
                _askFreeText[_askPage] = _askOtherBox.Text ?? string.Empty;
        }

        private void GoToAskPage(int page)
        {
            SaveAskFreeText();
            _askPage = Math.Clamp(page, 0, (_pendingAskRequest?.Questions.Count ?? 1) - 1);
            RenderAskPage();
        }

        private void RenderAskPage()
        {
            AskUserRequest? request = _pendingAskRequest;
            if (request == null)
                return;
            AskQuestion question = request.Questions[_askPage];
            bool last = _askPage == request.Questions.Count - 1;
            AgentQuestionHost.Children.Clear();

            // Top line: what this is, and where in the card the user is.
            var top = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
            if (request.Questions.Count > 1)
            {
                var progress = Text($"{_askPage + 1} of {request.Questions.Count}", 10.5, "MutedTextBrush");
                DockPanel.SetDock(progress, Dock.Right);
                top.Children.Add(progress);
            }
            var title = new StackPanel { Orientation = Orientation.Horizontal };
            var glyph = Text("", 11, "PrimaryAccentBrush");
            glyph.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
            glyph.Margin = new Thickness(0, 1, 6, 0);
            title.Children.Add(glyph);
            title.Children.Add(Text("Axiom needs your input", 10.5, "DarkSecondaryBrush"));
            if (!string.IsNullOrWhiteSpace(question.Header))
            {
                var chip = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(5, 0, 5, 1),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = Text(question.Header, 10, "PrimaryAccentBrush")
                };
                chip.SetResourceReference(Border.BorderBrushProperty, "PrimaryAccentBrush");
                title.Children.Add(chip);
            }
            top.Children.Add(title);
            AgentQuestionHost.Children.Add(top);

            var questionText = Text(question.Text, 13.5, "NotebookTextBrush");
            questionText.FontWeight = FontWeights.SemiBold;
            questionText.Margin = new Thickness(0, 0, 0, question.MultiSelect ? 2 : 8);
            AgentQuestionHost.Children.Add(questionText);
            if (question.MultiSelect && question.Options.Count > 0)
            {
                var hint = Text("Choose any that apply.", 10.5, "MutedTextBrush");
                hint.Margin = new Thickness(0, 0, 0, 8);
                AgentQuestionHost.Children.Add(hint);
            }

            for (int i = 0; i < question.Options.Count; i++)
                AgentQuestionHost.Children.Add(BuildAskOption(question, question.Options[i], i));

            // The user's own words, always available.
            var otherGrid = new Grid { Margin = new Thickness(0, question.Options.Count > 0 ? 2 : 0, 0, 0) };
            _askOtherBox = new TextBox
            {
                Text = _askFreeText[_askPage],
                FontSize = 12,
                Padding = new Thickness(8, 6, 8, 6),
                BorderThickness = new Thickness(1),
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = false,
                MaxHeight = 90,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _askOtherBox.SetResourceReference(TextBox.BackgroundProperty, "NotebookSurfaceBrush");
            _askOtherBox.SetResourceReference(TextBox.ForegroundProperty, "NotebookTextBrush");
            _askOtherBox.SetResourceReference(TextBox.BorderBrushProperty, "NotebookBorderBrush");
            _askOtherBox.SetResourceReference(TextBox.CaretBrushProperty, "NotebookTextBrush");
            AutomationProperties.SetName(_askOtherBox, question.Options.Count > 0 ? "Or type your own answer" : "Your answer");
            var placeholder = Text(question.Options.Count > 0 ? "Or type your own answer…" : "Type your answer…", 12, "MutedTextBrush");
            placeholder.Margin = new Thickness(10, 0, 0, 0);
            placeholder.VerticalAlignment = VerticalAlignment.Center;
            placeholder.IsHitTestVisible = false;
            placeholder.Visibility = string.IsNullOrEmpty(_askOtherBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            _askOtherBox.TextChanged += (_, _) =>
                placeholder.Visibility = string.IsNullOrEmpty(_askOtherBox?.Text) ? Visibility.Visible : Visibility.Collapsed;
            _askOtherBox.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter)
                    return;
                e.Handled = true;
                if (last) CompleteAsk(skipAll: false);
                else GoToAskPage(_askPage + 1);
            };
            otherGrid.Children.Add(_askOtherBox);
            otherGrid.Children.Add(placeholder);
            AgentQuestionHost.Children.Add(otherGrid);

            // Footer: leave it to Axiom, back, next or send.
            var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 10, 0, 0) };
            var skip = FooterButton("Let Axiom decide", "SubtleButtonStyle", () => CompleteAsk(skipAll: true));
            skip.ToolTip = "Skip the questions: Axiom uses the option it recommends and tells you which.";
            DockPanel.SetDock(skip, Dock.Left);
            footer.Children.Add(skip);
            var primary = FooterButton(last ? "Send answer" : "Next", "PremiumButtonStyle", () =>
            {
                if (last) CompleteAsk(skipAll: false);
                else GoToAskPage(_askPage + 1);
            });
            DockPanel.SetDock(primary, Dock.Right);
            footer.Children.Add(primary);
            if (_askPage > 0)
            {
                var back = FooterButton("Back", "SubtleButtonStyle", () => GoToAskPage(_askPage - 1));
                back.Margin = new Thickness(0, 0, 6, 0);
                DockPanel.SetDock(back, Dock.Right);
                footer.Children.Add(back);
            }
            AgentQuestionHost.Children.Add(footer);

            AgentQuestionPanel.PreviewKeyDown -= AgentQuestionPanel_PreviewKeyDown;
            AgentQuestionPanel.PreviewKeyDown += AgentQuestionPanel_PreviewKeyDown;
            Dispatcher.BeginInvoke(() =>
            {
                if (AgentQuestionHost.Children.OfType<Button>().FirstOrDefault() is { } firstOption)
                    firstOption.Focus();
                else
                    _askOtherBox?.Focus();
            }, System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>Number keys pick an option; Escape leaves the questions to Axiom.</summary>
        private void AgentQuestionPanel_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_pendingAskRequest == null || e.OriginalSource is TextBox)
                return;
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CompleteAsk(skipAll: true);
                return;
            }
            int index = e.Key is >= Key.D1 and <= Key.D4 ? e.Key - Key.D1 : e.Key is >= Key.NumPad1 and <= Key.NumPad4 ? e.Key - Key.NumPad1 : -1;
            AskQuestion question = _pendingAskRequest.Questions[_askPage];
            if (index >= 0 && index < question.Options.Count)
            {
                e.Handled = true;
                ChooseAskOption(question, question.Options[index].Label);
            }
        }

        private Button BuildAskOption(AskQuestion question, AskOption option, int index)
        {
            bool selected = _askSelections[_askPage].Contains(option.Label);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badge = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(question.MultiSelect ? 5 : 10),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = Text((index + 1).ToString(), 10.5, selected ? "OnAccentBrush" : "DarkSecondaryBrush")
            };
            ((TextBlock)badge.Child).HorizontalAlignment = HorizontalAlignment.Center;
            ((TextBlock)badge.Child).VerticalAlignment = VerticalAlignment.Center;
            badge.SetResourceReference(Border.BorderBrushProperty, selected ? "PrimaryAccentBrush" : "NotebookBorderBrush");
            if (selected)
                badge.SetResourceReference(Border.BackgroundProperty, "PrimaryAccentBrush");
            grid.Children.Add(badge);

            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var labelRow = new StackPanel { Orientation = Orientation.Horizontal };
            var label = Text(StripRecommended(option.Label), 12, "NotebookTextBrush");
            label.FontWeight = FontWeights.SemiBold;
            labelRow.Children.Add(label);
            if (IsRecommended(option.Label))
            {
                var recommended = Text("Recommended", 9.5, "PrimaryAccentBrush");
                recommended.Margin = new Thickness(8, 1, 0, 0);
                labelRow.Children.Add(recommended);
            }
            words.Children.Add(labelRow);
            if (!string.IsNullOrWhiteSpace(option.Description))
            {
                var description = Text(option.Description, 11, "DarkSecondaryBrush");
                description.Margin = new Thickness(0, 2, 0, 0);
                words.Children.Add(description);
            }
            Grid.SetColumn(words, 1);
            grid.Children.Add(words);

            var check = Text("", 11, "PrimaryAccentBrush");
            check.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
            check.VerticalAlignment = VerticalAlignment.Center;
            check.Margin = new Thickness(8, 0, 0, 0);
            check.Visibility = selected ? Visibility.Visible : Visibility.Hidden;
            Grid.SetColumn(check, 2);
            grid.Children.Add(check);

            var button = new Button
            {
                Content = grid,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 5),
                BorderThickness = new Thickness(selected ? 1.5 : 1)
            };
            button.SetResourceReference(StyleProperty, "SubtleButtonStyle");
            button.SetResourceReference(BorderBrushProperty, selected ? "PrimaryAccentBrush" : "NotebookBorderBrush");
            if (selected)
                button.SetResourceReference(BackgroundProperty, "AccentSoftBrush");
            AutomationProperties.SetName(button, StripRecommended(option.Label));
            AutomationProperties.SetHelpText(button, option.Description ?? string.Empty);
            button.Click += (_, _) => ChooseAskOption(question, option.Label);
            return button;
        }

        private void ChooseAskOption(AskQuestion question, string label)
        {
            SaveAskFreeText();
            HashSet<string> picked = _askSelections[_askPage];
            if (question.MultiSelect)
            {
                if (!picked.Remove(label))
                    picked.Add(label);
                RenderAskPage();
                return;
            }

            picked.Clear();
            picked.Add(label);
            // One choice answers a single-choice question: go straight on, except on the last
            // question, where the user sends (and can still change their mind).
            if (_pendingAskRequest != null && _askPage < _pendingAskRequest.Questions.Count - 1)
                GoToAskPage(_askPage + 1);
            else
                RenderAskPage();
        }

        private Button FooterButton(string content, string styleKey, Action onClick)
        {
            var button = new Button { Content = content, Height = 28, Padding = new Thickness(12, 0, 12, 0), FontSize = 11 };
            button.SetResourceReference(StyleProperty, styleKey);
            AutomationProperties.SetName(button, content);
            button.Click += (_, _) => onClick();
            return button;
        }

        private static TextBlock Text(string text, double size, string brushKey)
        {
            var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, LineHeight = double.NaN };
            block.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            return block;
        }
    }
}
