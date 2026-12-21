using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Data;
using System.Globalization;
using System.Collections.Specialized;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using LLama;
using LLama.Common;
using LLama.Sampling;
using LLama.Transformers;
using Malx_AI.Agent;
using Malx_AI.Mcp;

namespace Malx_AI
{
    public partial class MainWindow
    {
        private sealed class CloudToolExecutionResult
        {
            public string Name { get; init; } = string.Empty;
            public string Result { get; init; } = string.Empty;
        }

        private sealed class CloudToolCallLoopResult
        {
            public string ResponseText { get; init; } = string.Empty;
            public string ReasoningText { get; init; } = string.Empty;
            public int ToolCallCount { get; init; }
            public OpenRouterTokenUsage? Usage { get; init; }
        }

        private sealed class CloudChatRequestContext
        {
            public string SystemPrompt { get; init; } = string.Empty;
            public string TurnContextPrefix { get; init; } = string.Empty;
            public string FinalUserMessage { get; init; } = string.Empty;
            public List<ChatMessage> SelectedHistoryMessages { get; init; } = new();
            public List<OpenRouterMessage> ConversationHistory { get; init; } = new();
            public bool ThinkingEnabled { get; init; }
            public List<string> ImageDataUrls { get; init; } = new();
        }

        private const int MaxCloudVisionImagesPerTurn = 4;

        /// <summary>
        /// The images sent with this turn, kept in attach order. Order matters: the user says
        /// "the 2nd attached image", so image 2 in the payload must be the second image attached,
        /// not the second-newest. When more images are attached than one turn allows, the most
        /// recent ones are kept — still in attach order.
        /// </summary>
        private List<ChatDocumentAttachment> SelectCloudVisionAttachments(IReadOnlyList<ChatDocumentAttachment> chatDocuments)
        {
            if (!_openRouterChatService.SupportsImageInput(_selectedOpenRouterModelId))
                return new List<ChatDocumentAttachment>();

            List<ChatDocumentAttachment> images = (chatDocuments ?? [])
                .Where(doc => doc.IsImage && !string.IsNullOrWhiteSpace(doc.Base64Data) && !string.IsNullOrWhiteSpace(doc.MimeType))
                .ToList();

            return images.Count <= MaxCloudVisionImagesPerTurn
                ? images
                : images.Skip(images.Count - MaxCloudVisionImagesPerTurn).ToList();
        }

        private List<string> BuildCloudImageDataUrls(IReadOnlyList<ChatDocumentAttachment> chatDocuments)
            => SelectCloudVisionAttachments(chatDocuments)
                .Select(doc => $"data:{doc.MimeType};base64,{doc.Base64Data}")
                .ToList();

        private bool HasVisionAttachmentForCloudTurn()
        {
            return _cloudModeActive && _chatDocuments.Any(doc => doc.IsImage && !string.IsNullOrWhiteSpace(doc.Base64Data));
        }

        private async Task<string> GenerateSingleTurnCloudResponseAsync(string systemPrompt, string userPrompt, CancellationToken token)
        {
            if (!_openRouterChatService.HasCredentialForModel(_selectedOpenRouterModelId))
                return string.Empty;

            string effectiveSystemPrompt = string.IsNullOrWhiteSpace(systemPrompt)
                ? BuildDefaultAssistantSystemPrompt()
                : systemPrompt.Trim();

            OpenRouterChatResponse response = await _openRouterChatService.SendConversationAsync(
                new List<OpenRouterMessage> { new("user", userPrompt) },
                effectiveSystemPrompt,
                false,
                _selectedOpenRouterModelId,
                null,
                token);

            return response.Text;
        }

        private void LoadOpenRouterSettings()
        {
            string selectedModel = _database?.GetSetting(OpenRouterModelSettingKey) ?? string.Empty;
            _selectedOpenRouterModelId = _openRouterChatService.NormalizeSelectableModelId(selectedModel);
            WorkplaceViewControl?.SetSelectedWorkplaceCloudModel(_selectedOpenRouterModelId);

            UpdateOpenRouterDetectedModelUi();
            ResetOpenRouterKeyStatusIndicator();
        }

        private void LoadStoredOpenRouterApiKey()
        {
            try
            {
                string? storedKey = _database?.LoadOpenRouterApiKey();
                if (string.IsNullOrWhiteSpace(storedKey))
                {
                    _openRouterChatService.SetApiKey(string.Empty);
                    _cloudModeActive = false;
                    UpdateOpenRouterDetectedModelUi();
                    return;
                }

                _openRouterChatService.SetApiKey(storedKey);
                _cloudModeActive = _openRouterChatService.HasValidKey;
                if (OpenRouterApiKeyPasswordBox != null)
                    OpenRouterApiKeyPasswordBox.Password = storedKey;

                UpdateOpenRouterDetectedModelUi();
            }
            catch (Exception ex)
            {
                _openRouterChatService.SetApiKey(string.Empty);
                _cloudModeActive = false;
                UpdateOpenRouterDetectedModelUi();
                _ = BackendLogService.LogErrorAsync("MainWindow.LoadStoredOpenRouterApiKey", ex);
            }
        }

        private void LoadStoredCustomEndpointSettings()
        {
            try
            {
                string baseUrl = _database?.GetSetting(DatabaseService.CustomEndpointBaseUrlSettingKey) ?? string.Empty;
                string modelId = _database?.GetSetting(DatabaseService.CustomEndpointModelIdSettingKey) ?? string.Empty;
                string apiKey = _database?.LoadCustomEndpointApiKey() ?? string.Empty;
                int? contextWindow = TryReadPersistedCustomEndpointContextWindow(_database);
                bool? supportsVision = TryReadPersistedCustomEndpointVision(_database);

                _openRouterChatService.SetCustomEndpoint(baseUrl, apiKey, modelId, contextWindow, supportsVision);
                // Additive: never clobber a true already set by LoadStoredOpenRouterApiKey, which
                // runs first in the startup sequence.
                _cloudModeActive = _cloudModeActive || _openRouterChatService.HasValidCustomEndpoint;

                if (CustomEndpointBaseUrlBox != null && !string.IsNullOrWhiteSpace(baseUrl))
                    CustomEndpointBaseUrlBox.Text = baseUrl;
                if (CustomEndpointModelIdBox != null && !string.IsNullOrWhiteSpace(modelId))
                    CustomEndpointModelIdBox.Text = modelId;
                if (CustomEndpointApiKeyPasswordBox != null && !string.IsNullOrWhiteSpace(apiKey))
                    CustomEndpointApiKeyPasswordBox.Password = apiKey;
            }
            catch (Exception ex)
            {
                _openRouterChatService.SetCustomEndpoint(string.Empty, string.Empty, string.Empty);
                _ = BackendLogService.LogErrorAsync("MainWindow.LoadStoredCustomEndpointSettings", ex);
            }
        }

        private void LocalModeButton_Click(object sender, RoutedEventArgs e)
        {
            _cloudModeActive = false;
            RefreshCloudModeToggleUi();
            RefreshInferenceSettingsUi();
            UpdateHeaderDisplay();
        }

        private void CloudModeButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_openRouterChatService.HasValidCloudCredential)
            {
                _cloudModeActive = _openRouterChatService.HasValidCustomEndpoint && IsCustomEndpointModelSelected();
                RefreshCloudModeToggleUi();
                RefreshInferenceSettingsUi();
                UpdateHeaderDisplay();
                return;
            }

            _cloudModeActive = true;
            // Cloud means Axiom managed subscription or OpenRouter -- if Hybrid Local's model was active
            // or the selected cloud model lacks a credential, pick the active cloud model instead.
            if (IsCustomEndpointModelSelected() || !_openRouterChatService.HasCredentialForModel(_selectedOpenRouterModelId))
            {
                string nextModelId = _openRouterChatService.HasValidManagedEndpoint
                    && (_useAxiomAccountEndpoint || !_openRouterChatService.HasValidKey)
                    ? OpenRouterChatService.AxiomManagedModelId
                    : OpenRouterChatService.DefaultModelId;
                SelectCloudModel(nextModelId);
            }
            else
            {
                RefreshCloudModeToggleUi();
                RefreshInferenceSettingsUi();
                UpdateHeaderDisplay();
            }
        }

        private void HybridLocalModeButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_openRouterChatService.HasValidCustomEndpoint)
            {
                _cloudModeActive = false;
                RefreshCloudModeToggleUi();
                RefreshInferenceSettingsUi();
                UpdateHeaderDisplay();
                return;
            }

            _cloudModeActive = true;
            SelectCloudModel(OpenRouterChatService.CustomEndpointModelId);
        }

        private bool IsCustomEndpointModelSelected()
        {
            return string.Equals(_selectedOpenRouterModelId, OpenRouterChatService.CustomEndpointModelId, StringComparison.OrdinalIgnoreCase);
        }

        private bool IsManagedEndpointModelSelected()
        {
            return string.Equals(_selectedOpenRouterModelId, OpenRouterChatService.AxiomManagedModelId, StringComparison.OrdinalIgnoreCase);
        }

        private void AxiomManagedModelButton_Click(object sender, RoutedEventArgs e)
        {
            SelectCloudModel(OpenRouterChatService.AxiomManagedModelId);
        }

        private void Edios15ModelButton_Click(object sender, RoutedEventArgs e)
        {
            SelectCloudModel(OpenRouterChatService.Edios15ModelId);
        }

        private void Hepha25CoderModelButton_Click(object sender, RoutedEventArgs e)
        {
            SelectCloudModel(OpenRouterChatService.Hepha25CoderModelId);
        }

        private void DeepSeekV4F1017ModelButton_Click(object sender, RoutedEventArgs e)
        {
            SelectCloudModel(OpenRouterChatService.DeepSeekV4F1017ModelId);
        }

        private void CustomEndpointModelButton_Click(object sender, RoutedEventArgs e)
        {
            SelectCloudModel(OpenRouterChatService.CustomEndpointModelId);
        }

        // StaysOpen=False closes the menu on the same mouse-down that clicks the trigger, so the
        // click has to know whether the menu was open before it.
        private bool _cloudModelMenuWasOpen;

        private void CloudModelPickerButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _cloudModelMenuWasOpen = CloudModelPopup.IsOpen;
        }

        private void CloudModelPickerButton_Click(object sender, RoutedEventArgs e)
        {
            CloudModelPopup.IsOpen = !_cloudModelMenuWasOpen;
            _cloudModelMenuWasOpen = false;
            if (CloudModelPopup.IsOpen)
                _ = RefreshCloudModelHealthMarksAsync();
        }

        private void CloudModelMenu_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape)
                return;

            CloudModelPopup.IsOpen = false;
            CloudModelPickerButton.Focus();
            e.Handled = true;
        }

        /// <summary>Shows the selected model's menu name on the composer's picker button.</summary>
        private void UpdateCloudModelPickerLabel()
        {
            (Button? Button, string ModelId)[] choices =
            {
                (_axiomManagedModelButton, OpenRouterChatService.AxiomManagedModelId),
                (_edios15ModelButton, OpenRouterChatService.Edios15ModelId),
                (_hepha25CoderModelButton, OpenRouterChatService.Hepha25CoderModelId),
                (_deepSeekV4F1017ModelButton, OpenRouterChatService.DeepSeekV4F1017ModelId),
                (_customEndpointModelButton, OpenRouterChatService.CustomEndpointModelId)
            };

            Button? selected = choices.FirstOrDefault(c =>
                string.Equals(_selectedOpenRouterModelId, c.ModelId, StringComparison.OrdinalIgnoreCase)).Button;
            string label = selected?.Content as string
                ?? _openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId);
            CloudModelPickerLabel.Text = label;
            CloudModelPickerButton.ToolTip = selected?.ToolTip ?? label;
        }

        private void SelectCloudModel(string modelId)
        {
            CloudModelPopup.IsOpen = false;
            _selectedOpenRouterModelId = _openRouterChatService.NormalizeSelectableModelId(modelId);
            _database?.SaveSetting(OpenRouterModelSettingKey, _selectedOpenRouterModelId);
            WorkplaceViewControl?.SetSelectedWorkplaceCloudModel(_selectedOpenRouterModelId);
            UpdateOpenRouterDetectedModelUi();
            RefreshCloudModeToggleUi();
            RefreshInferenceSettingsUi();
            UpdateHeaderDisplay();

            string label = _openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId);
            ShowTransientStatus($"Cloud model set to {label}.");
        }

        private void OpenRouterApiKeyPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (!_isTestingOpenRouterKey)
                ResetOpenRouterKeyStatusIndicator();
        }

        private void OpenRouterUsageTrack_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateOpenRouterUsageProgressBar();
        }

        private async void SaveOpenRouterKeyButton_Click(object sender, RoutedEventArgs e)
        {
            if (SaveOpenRouterKeyButton == null)
                return;

            string apiKey = OpenRouterApiKeyPasswordBox?.Password ?? string.Empty;
            _database?.SaveOpenRouterApiKey(apiKey);
            _openRouterChatService.SetApiKey(apiKey);
            ResetOpenRouterUsageUi();
            RefreshCloudModeToggleUi();
            UpdateOpenRouterDetectedModelUi();

            _isTestingOpenRouterKey = true;
            SaveOpenRouterKeyButton.IsEnabled = false;
            if (OpenRouterKeyTestingText != null)
                OpenRouterKeyTestingText.Visibility = Visibility.Visible;
            if (OpenRouterKeyStatusText != null)
                OpenRouterKeyStatusText.Visibility = Visibility.Collapsed;

            bool isValid = false;
            try
            {
                // TestConnectionAsync validates the key and fetches available models — no extra probe needed.
                // ValidateModelAvailabilityAsync was removed: it sent a full chat completion request that
                // could take 30-60 seconds and caused the wrong model to be stored as the detected model.
                isValid = await _openRouterChatService.TestConnectionAsync();
            }
            finally
            {
                _isTestingOpenRouterKey = false;
                SaveOpenRouterKeyButton.IsEnabled = true;
                if (OpenRouterKeyTestingText != null)
                    OpenRouterKeyTestingText.Visibility = Visibility.Collapsed;
            }

            UpdateOpenRouterDetectedModelUi();
            SetOpenRouterKeyValidationStatus(isValid);
            if (!isValid)
            {
                if (_openRouterChatService.HasValidManagedEndpoint && (_useAxiomAccountEndpoint || !IsCustomEndpointModelSelected()))
                {
                    _cloudModeActive = true;
                    _selectedOpenRouterModelId = OpenRouterChatService.AxiomManagedModelId;
                }
                else if (!_openRouterChatService.HasValidCustomEndpoint || !IsCustomEndpointModelSelected())
                {
                    _cloudModeActive = false;
                }
            }
            else
            {
                _cloudModeActive = true;
                _selectedOpenRouterModelId = _openRouterChatService.NormalizeSelectableModelId(_selectedOpenRouterModelId);
                _database?.SaveSetting(OpenRouterModelSettingKey, _selectedOpenRouterModelId);
            }

            RefreshCloudModeToggleUi();
            UpdateHeaderDisplay();

            if (isValid)
                await LoadOpenRouterUsageAsync();
            else
                ResetOpenRouterUsageUi();
        }

        private void ClearOpenRouterKeyButton_Click(object sender, RoutedEventArgs e)
        {
            if (OpenRouterApiKeyPasswordBox != null)
                OpenRouterApiKeyPasswordBox.Password = string.Empty;

            _database?.SaveOpenRouterApiKey(string.Empty);
            _openRouterChatService.SetApiKey(string.Empty);
            if (_openRouterChatService.HasValidManagedEndpoint)
            {
                _cloudModeActive = true;
                _selectedOpenRouterModelId = OpenRouterChatService.AxiomManagedModelId;
            }
            else if (_openRouterChatService.HasValidCustomEndpoint && IsCustomEndpointModelSelected())
            {
                _cloudModeActive = true;
            }
            else
            {
                _cloudModeActive = false;
                _selectedOpenRouterModelId = OpenRouterChatService.DefaultModelId;
            }
            _database?.SaveSetting(OpenRouterModelSettingKey, _selectedOpenRouterModelId);
            ResetOpenRouterKeyStatusIndicator();
            ResetOpenRouterUsageUi();
            UpdateOpenRouterDetectedModelUi();
            RefreshCloudModeToggleUi();
            UpdateHeaderDisplay();
        }

        private async void RefreshOpenRouterUsageButton_Click(object sender, RoutedEventArgs e)
        {
            await LoadOpenRouterUsageAsync();
        }

        private async void SaveCustomEndpointButton_Click(object sender, RoutedEventArgs e)
        {
            if (SaveCustomEndpointButton == null)
                return;

            string baseUrl = CustomEndpointBaseUrlBox?.Text?.Trim() ?? string.Empty;
            string modelId = CustomEndpointModelIdBox?.Text?.Trim() ?? string.Empty;
            string apiKey = CustomEndpointApiKeyPasswordBox?.Password ?? string.Empty;

            _database?.SaveSetting(DatabaseService.CustomEndpointBaseUrlSettingKey, baseUrl);
            _database?.SaveSetting(DatabaseService.CustomEndpointModelIdSettingKey, modelId);
            _database?.SaveCustomEndpointApiKey(apiKey);
            _openRouterChatService.SetCustomEndpoint(baseUrl, apiKey, modelId);
            RefreshCloudModeToggleUi();

            _isTestingCustomEndpoint = true;
            SaveCustomEndpointButton.IsEnabled = false;
            if (CustomEndpointTestingText != null)
                CustomEndpointTestingText.Visibility = Visibility.Visible;
            if (CustomEndpointStatusText != null)
                CustomEndpointStatusText.Visibility = Visibility.Collapsed;

            bool isValid = false;
            try
            {
                if (await _openRouterChatService.ReadAxiomSubscriptionAsync() is not null)
                {
                    await _openRouterChatService.RefreshCustomEndpointMetadataAsync();
                    isValid = true;
                }
                else
                {
                    isValid = await _openRouterChatService.TestCustomEndpointConnectionAsync();
                }
                if (isValid)
                    PersistCustomEndpointMetadata();
            }
            finally
            {
                _isTestingCustomEndpoint = false;
                SaveCustomEndpointButton.IsEnabled = true;
                if (CustomEndpointTestingText != null)
                    CustomEndpointTestingText.Visibility = Visibility.Collapsed;
            }

            SetCustomEndpointValidationStatus(isValid);
            _ = RefreshAxiomSubscriptionAsync();

            // First-time setup with no OpenRouter key or active Axiom subscription: activate Hybrid Local immediately
            // rather than leaving the user on a "Cloud" state that has nothing valid selected.
            if (isValid && !_openRouterChatService.HasValidCloudCredential && !IsCustomEndpointModelSelected())
            {
                _cloudModeActive = true;
                SelectCloudModel(OpenRouterChatService.CustomEndpointModelId);
            }

            RefreshCloudModeToggleUi();
            UpdateHeaderDisplay();
        }

        private void ClearCustomEndpointButton_Click(object sender, RoutedEventArgs e)
        {
            if (CustomEndpointBaseUrlBox != null)
                CustomEndpointBaseUrlBox.Text = string.Empty;
            if (CustomEndpointModelIdBox != null)
                CustomEndpointModelIdBox.Text = string.Empty;
            if (CustomEndpointApiKeyPasswordBox != null)
                CustomEndpointApiKeyPasswordBox.Password = string.Empty;

            _database?.SaveSetting(DatabaseService.CustomEndpointBaseUrlSettingKey, string.Empty);
            _database?.SaveSetting(DatabaseService.CustomEndpointModelIdSettingKey, string.Empty);
            _database?.SaveSetting(DatabaseService.CustomEndpointContextWindowSettingKey, string.Empty);
            _database?.SaveSetting(DatabaseService.CustomEndpointSupportsVisionSettingKey, string.Empty);
            _database?.SaveCustomEndpointApiKey(string.Empty);
            _openRouterChatService.SetCustomEndpoint(string.Empty, string.Empty, string.Empty);
            _ = RefreshAxiomSubscriptionAsync();

            if (string.Equals(_selectedOpenRouterModelId, OpenRouterChatService.CustomEndpointModelId, StringComparison.OrdinalIgnoreCase))
            {
                _selectedOpenRouterModelId = _openRouterChatService.HasValidManagedEndpoint
                    ? OpenRouterChatService.AxiomManagedModelId
                    : OpenRouterChatService.DefaultModelId;
                _database?.SaveSetting(OpenRouterModelSettingKey, _selectedOpenRouterModelId);
                UpdateOpenRouterDetectedModelUi();
            }

            if (CustomEndpointStatusText != null)
                CustomEndpointStatusText.Visibility = Visibility.Collapsed;

            RefreshCloudModeToggleUi();
            UpdateHeaderDisplay();
        }

        private void PersistCustomEndpointMetadata()
        {
            try
            {
                // Persisting the fallback would make an unverified guess look like discovered
                // metadata on the next launch, which then suppresses the probe entirely.
                if (_openRouterChatService.CustomEndpointContextWindowIsAdvertised)
                {
                    _database?.SaveSetting(
                        DatabaseService.CustomEndpointContextWindowSettingKey,
                        _openRouterChatService.CustomEndpointResolvedContextWindowTokens.ToString());
                }
                else
                {
                    _database?.SaveSetting(DatabaseService.CustomEndpointContextWindowSettingKey, string.Empty);
                }
                _database?.SaveSetting(
                    DatabaseService.CustomEndpointSupportsVisionSettingKey,
                    _openRouterChatService.CustomEndpointResolvedSupportsImageInput ? "1" : "0");
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogErrorAsync("MainWindow.PersistCustomEndpointMetadata", ex);
            }
        }

        private static int? TryReadPersistedCustomEndpointContextWindow(DatabaseService? database)
        {
            if (database == null)
                return null;

            string stored = database.GetSetting(DatabaseService.CustomEndpointContextWindowSettingKey);
            if (int.TryParse(stored, out int tokens) && tokens >= 2048)
                return CustomEndpointMetadataParser.ClampContextWindow(tokens);

            return null;
        }

        private static bool? TryReadPersistedCustomEndpointVision(DatabaseService? database)
        {
            if (database == null)
                return null;

            string stored = database.GetSetting(DatabaseService.CustomEndpointSupportsVisionSettingKey);
            if (string.Equals(stored, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(stored, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(stored, "0", StringComparison.OrdinalIgnoreCase)
                || string.Equals(stored, "false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return null;
        }

        private void SetCustomEndpointValidationStatus(bool isValid)
        {
            if (CustomEndpointStatusText == null)
                return;

            if (!isValid)
            {
                CustomEndpointStatusText.Text = "Could not reach endpoint, check URL/key/model";
                CustomEndpointStatusText.Foreground = AppTheme.Brush(p => p.Danger);
                CustomEndpointStatusText.Visibility = Visibility.Visible;
                return;
            }

            // Say plainly whether the context window came from the server or from the fallback.
            // A silently wrong window does not fail cleanly -- it stalls generation or kills the
            // model runner mid-stream -- so it must never be something the user has to guess at.
            int window = _openRouterChatService.CustomEndpointResolvedContextWindowTokens;
            bool advertised = _openRouterChatService.CustomEndpointContextWindowIsAdvertised;
            string vision = _openRouterChatService.CustomEndpointResolvedSupportsImageInput ? "vision" : "text only";
            CustomEndpointStatusText.Text = advertised
                ? $"Valid — {window:N0} token context reported by server, {vision}"
                : $"Valid — server did not report a context window; using {window:N0}, {vision}";
            CustomEndpointStatusText.Foreground = AppTheme.Brush(advertised ? "#22C55E" : "#E0A030");
            CustomEndpointStatusText.Visibility = Visibility.Visible;
        }

        private void RefreshCloudModeToggleUi()
        {
            _localModeButton ??= FindName("LocalModeButton") as Button;
            _cloudModeButton ??= FindName("CloudModeButton") as Button;
            _hybridLocalModeButton ??= FindName("HybridLocalModeButton") as Button;
            _axiomManagedModelButton ??= FindName("AxiomManagedModelButton") as Button;
            _edios15ModelButton ??= FindName("Edios15ModelButton") as Button;
            _hepha25CoderModelButton ??= FindName("Hepha25CoderModelButton") as Button;
            _deepSeekV4F1017ModelButton ??= FindName("DeepSeekV4F1017ModelButton") as Button;
            _customEndpointModelButton ??= FindName("CustomEndpointModelButton") as Button;

            bool hasValidKey = _openRouterChatService.HasValidKey;
            bool hasValidManaged = _openRouterChatService.HasValidManagedEndpoint;
            bool hasValidCloud = _openRouterChatService.HasValidCloudCredential;
            bool hasValidCustomEndpoint = _openRouterChatService.HasValidCustomEndpoint;
            if (!_openRouterChatService.HasAnyValidCloudCredential)
                _cloudModeActive = false;

            if (_cloudModeActive && !_openRouterChatService.HasCredentialForModel(_selectedOpenRouterModelId))
            {
                if (hasValidManaged)
                    _selectedOpenRouterModelId = OpenRouterChatService.AxiomManagedModelId;
                else if (hasValidKey)
                    _selectedOpenRouterModelId = OpenRouterChatService.DefaultModelId;
                else if (hasValidCustomEndpoint)
                    _selectedOpenRouterModelId = OpenRouterChatService.CustomEndpointModelId;
            }

            bool isHybridLocalActive = _cloudModeActive && IsCustomEndpointModelSelected();
            bool isCloudActive = _cloudModeActive && !IsCustomEndpointModelSelected();

            // The header's model-indicator row shows for either cloud-ish mode, but which pill(s)
            // appear inside it differs: managed Axiom + OpenRouter pills appear under Cloud,
            // while the user's own endpoint appears under Hybrid Local.
            if (FindName("CloudModelSelectorBorder") is Border cloudSelectorBorder)
                cloudSelectorBorder.Visibility = _cloudModeActive ? Visibility.Visible : Visibility.Collapsed;
            if (_axiomManagedModelButton != null)
                _axiomManagedModelButton.Visibility = isCloudActive && hasValidManaged ? Visibility.Visible : Visibility.Collapsed;
            if (_edios15ModelButton != null)
                _edios15ModelButton.Visibility = isCloudActive && hasValidKey ? Visibility.Visible : Visibility.Collapsed;
            if (_hepha25CoderModelButton != null)
                _hepha25CoderModelButton.Visibility = isCloudActive && hasValidKey ? Visibility.Visible : Visibility.Collapsed;
            if (_deepSeekV4F1017ModelButton != null)
                _deepSeekV4F1017ModelButton.Visibility = isCloudActive && hasValidKey ? Visibility.Visible : Visibility.Collapsed;
            if (_customEndpointModelButton != null)
            {
                _customEndpointModelButton.Visibility = isHybridLocalActive ? Visibility.Visible : Visibility.Collapsed;
                // The pill names the model the user configured, not a fixed product name.
                _customEndpointModelButton.Content = AgentCardLabels.HybridModelDisplayName(_openRouterChatService.CustomEndpointConfiguredModelId);
            }

            if (_localModeButton != null)
            {
                bool isSelected = !_cloudModeActive;
                _localModeButton.Background = AppTheme.Brush(isSelected ? "#2A241B" : "Transparent");
                _localModeButton.Foreground = AppTheme.Brush(isSelected ? "#F5D591" : "#B0A89F");
                _localModeButton.BorderBrush = Brushes.Transparent;
                _localModeButton.BorderThickness = new Thickness(0);
            }

            if (_hybridLocalModeButton != null)
            {
                _hybridLocalModeButton.IsEnabled = hasValidCustomEndpoint;
                _hybridLocalModeButton.ToolTip = hasValidCustomEndpoint
                    ? "Send compute to your self-hosted inference server"
                    : "Configure a custom endpoint in Settings to enable Hybrid Local";
                _hybridLocalModeButton.Background = AppTheme.Brush(isHybridLocalActive ? "#2A241B" : "Transparent");
                _hybridLocalModeButton.Foreground = AppTheme.Brush(isHybridLocalActive ? "#F5D591" : "#B0A89F");
                _hybridLocalModeButton.BorderBrush = Brushes.Transparent;
                _hybridLocalModeButton.BorderThickness = new Thickness(0);
            }

            if (_cloudModeButton != null)
            {
                _cloudModeButton.IsEnabled = hasValidCloud;
                _cloudModeButton.ToolTip = hasValidCloud
                    ? "Use Axiom subscription or OpenRouter cloud inference"
                    : "Sign in to an Axiom account or add an OpenRouter API key in Settings to enable cloud mode";
                _cloudModeButton.Background = AppTheme.Brush(isCloudActive ? "#2A241B" : "Transparent");
                _cloudModeButton.Foreground = AppTheme.Brush(isCloudActive ? "#F5D591" : "#B0A89F");
                _cloudModeButton.BorderBrush = Brushes.Transparent;
                _cloudModeButton.BorderThickness = new Thickness(0);
            }

            RefreshCloudModelSelectionUi(_axiomManagedModelButton, OpenRouterChatService.AxiomManagedModelId, hasValidManaged,
                disabledHint: "Enable your Axiom subscription in Settings > Cloud AI");
            RefreshCloudModelSelectionUi(_edios15ModelButton, OpenRouterChatService.Edios15ModelId, hasValidKey);
            RefreshCloudModelSelectionUi(_hepha25CoderModelButton, OpenRouterChatService.Hepha25CoderModelId, hasValidKey);
            RefreshCloudModelSelectionUi(_deepSeekV4F1017ModelButton, OpenRouterChatService.DeepSeekV4F1017ModelId, hasValidKey);
            RefreshCloudModelSelectionUi(_customEndpointModelButton, OpenRouterChatService.CustomEndpointModelId, hasValidCustomEndpoint,
                disabledHint: "Configure a custom endpoint in Settings to enable Hybrid Local");
            UpdateCloudModelPickerLabel();
            RefreshInferenceSettingsUi();

            UpdateHeaderDisplay();
            UpdateUIState(!_isProcessing);
            UpdateTokenUsageIndicator();
            UpdateOpenRouterUsageVisibility();
            RefreshMcpConnectorsUi();
            UpdateInputMcpMentionHighlight();
            if (!_cloudModeActive)
                CloseMcpMentionPopup();
        }

        private void RefreshCloudModelSelectionUi(Button? button, string modelId, bool hasValidKey, string? disabledHint = null)
        {
            if (button == null)
                return;

            bool isSelected = string.Equals(_selectedOpenRouterModelId, modelId, StringComparison.OrdinalIgnoreCase);
            bool isAvailable = hasValidKey && _openRouterChatService.IsSelectableModelAvailable(modelId);
            button.IsEnabled = hasValidKey;
            button.Background = AppTheme.Brush(isSelected ? "#2A241B" : "Transparent");
            button.Foreground = AppTheme.Brush(isSelected ? "#F5D591" : "#B0A89F");
            button.BorderBrush = Brushes.Transparent;
            button.BorderThickness = new Thickness(0);
            button.Opacity = isAvailable || !hasValidKey ? 1.0 : 0.45;
            button.ToolTip = !hasValidKey
                ? disabledHint ?? "Add an OpenRouter API key in Settings to enable cloud models"
                : isAvailable
                    ? _openRouterChatService.DescribeModelSelection(modelId)
                    : $"{_openRouterChatService.ResolveModelLabel(modelId)} is not available on this OpenRouter key.";
        }

        private void ResetOpenRouterKeyStatusIndicator()
        {
            if (OpenRouterKeyTestingText != null)
                OpenRouterKeyTestingText.Visibility = Visibility.Collapsed;

            if (OpenRouterKeyStatusText != null)
            {
                OpenRouterKeyStatusText.Text = string.Empty;
                OpenRouterKeyStatusText.Visibility = Visibility.Collapsed;
                OpenRouterKeyStatusText.Foreground = AppTheme.Brush(p => p.TextMuted);
            }
        }

        private void SetOpenRouterKeyValidationStatus(bool isValid)
        {
            if (OpenRouterKeyStatusText == null)
                return;

            OpenRouterKeyStatusText.Text = isValid
                ? "Valid"
                : _openRouterChatService.LastTestFailureReason switch
                {
                    OpenRouterConnectionTestFailureReason.InvalidKey => "Invalid key",
                    OpenRouterConnectionTestFailureReason.RequestFormatError => "Request format error, check logs",
                    OpenRouterConnectionTestFailureReason.RateLimited => "Rate limited, try again shortly",
                    OpenRouterConnectionTestFailureReason.ProviderUnavailable => "Provider/model temporarily unavailable, retrying or switch models",
                    OpenRouterConnectionTestFailureReason.NetworkError => "Connection failed, check your network",
                    _ => "Test failed, check logs"
                };
            OpenRouterKeyStatusText.Foreground = AppTheme.Brush(isValid ? "#22C55E" : "#FF3B3B");
            OpenRouterKeyStatusText.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// The model that actually wrote the reply. Normal Chat may fall back to another model when
        /// the chosen one is rate-limited; the reply said "Edios 1.5" although Hepha wrote it
        /// (found testing cloud mode, 2026-12-20).
        /// </summary>
        private string AnsweringModelLabel()
        {
            string chosen = _openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId);
            string served = _openRouterChatService.DetectedModelLabel;
            if (_openRouterChatService.IsCustomEndpointModel(_selectedOpenRouterModelId)
                || string.IsNullOrWhiteSpace(served)
                || string.Equals(served, chosen, StringComparison.OrdinalIgnoreCase))
                return chosen;
            return $"{served} · {chosen} was busy";
        }

        private void UpdateOpenRouterDetectedModelUi()
        {
            string selectedLabel = _openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId);
            if (OpenRouterDetectedModelText != null)
                OpenRouterDetectedModelText.Text = selectedLabel;

            if (OpenRouterDetectedModelIdText != null)
                OpenRouterDetectedModelIdText.Text = _openRouterChatService.DescribeModelSelection(_selectedOpenRouterModelId);
        }

        private string BuildCloudIdentitySystemInstruction()
        {
            string selectedLabel = _openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId);
            return $"[AXIOM IDENTITY] You are the {selectedLabel} cloud AI profile inside the Axiom app. If the user asks what AI you are, say you are {selectedLabel} in Axiom. If the user asks who made you or what app this is, say you are being provided through the Axiom app. Keep identity answers short, factual, and consistent with the selected Axiom profile name.";
        }

        private List<OpenRouterMessage> BuildOpenRouterConversationHistory(List<ChatMessage> selectedHistoryMessages)
        {
            var history = new List<OpenRouterMessage>();
            int tokenBudget = Math.Max(CloudHistoryTokenBudget, NormalChatToolHarness.ComputeHistoryTokenBudget(
                _openRouterChatService.GetApproximateContextWindowTokens(_selectedOpenRouterModelId)));

            foreach (ChatMessage message in selectedHistoryMessages ?? [])
            {
                if (message == null || string.IsNullOrWhiteSpace(message.Content))
                    continue;

                int messageTokens = _openRouterChatService.EstimateTokenCountForBudget(message.Content);
                if (history.Count > 0 && tokenBudget - messageTokens < 0)
                    continue;

                if (string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    history.Add(new OpenRouterMessage("user", message.Content));
                    tokenBudget -= messageTokens;
                }
                else if (string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    string cleanedAssistant = CleanAssistantContentForOpenRouterHistory(message.Content);
                    if (!string.IsNullOrWhiteSpace(cleanedAssistant))
                    {
                        history.Add(new OpenRouterMessage("assistant", cleanedAssistant));
                        tokenBudget -= _openRouterChatService.EstimateTokenCountForBudget(cleanedAssistant);
                    }
                }
            }

            return history;
        }

        private static string CleanCloudReasoningForDisplay(string reasoning)
        {
            if (string.IsNullOrWhiteSpace(reasoning))
                return string.Empty;

            string cleaned = CleanOutputTokens(reasoning);
            cleaned = StripThinkBlocksAndLeadingBlankLines(cleaned);
            cleaned = Regex.Replace(cleaned, @"(?:\r?\n){3,}", Environment.NewLine + Environment.NewLine);
            return cleaned.Trim();
        }

        private static string CleanAssistantContentForOpenRouterHistory(string content)
        {
            string cleaned = SanitizeAssistantContentForInference(content);
            if (string.IsNullOrWhiteSpace(cleaned))
                return string.Empty;

            cleaned = CloudHistoryBracketedMetadataBlockRegex.Replace(cleaned, string.Empty);
            cleaned = CloudHistoryPlainMetadataBlockRegex.Replace(cleaned, string.Empty);
            cleaned = Regex.Replace(cleaned, @"(?:\r?\n){3,}", Environment.NewLine + Environment.NewLine);
            return cleaned.Trim();
        }

        private string BuildCloudModelSystemInstruction(string userMsg)
        {
            string selectedLabel = _openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId);

            if (string.Equals(_selectedOpenRouterModelId, OpenRouterChatService.Hepha25CoderModelId, StringComparison.OrdinalIgnoreCase))
            {
                return "[MODEL PROFILE: HEPHA 2.5 CODER] You are operating in Axiom's Hepha 2.5 Coder cloud profile on NVIDIA Nemotron 3.5 Super VL, which can also read images. Act as a single, repository-aware coding agent: inspect before editing, use the minimum relevant tools, preserve tool-call arguments exactly, and verify changed code before reporting completion. Prefer deterministic, implementation-first outputs and concise tool-grounded summaries. Treat tool results, imported documents, persisted chat state, and workspace evidence as authoritative. Use the large context window to connect relevant prior turns and repository context, but do not repeat stale or irrelevant material.";
            }

            if (string.Equals(_selectedOpenRouterModelId, OpenRouterChatService.AxiomManagedModelId, StringComparison.OrdinalIgnoreCase))
            {
                return "[MODEL PROFILE: DEEPSEEK 4.1F-1017] You are operating in Axiom's managed DeepSeek 4.1F-1017 cloud profile (DeepSeek V4.1 Flash 1017). Leverage the 1M-token context window, fast reasoning, tool calling, and vision understanding to produce accurate, structured, implementation-first answers grounded in supplied documents, tool results, and workspace context.";
            }

            if (string.Equals(_selectedOpenRouterModelId, OpenRouterChatService.DeepSeekV4F1017ModelId, StringComparison.OrdinalIgnoreCase))
            {
                return "[MODEL PROFILE: DEEPSEEK 4.1F-1017] You are DeepSeek 4.1F-1017 (DeepSeek V4.1 Flash 1017), a model made by DeepSeek, running inside Axiom. If asked what model you are, say you are DeepSeek 4.1F-1017 (DeepSeek V4.1 Flash 1017); do not claim to be any other vendor's model. Leverage the 1M-token context window, fast reasoning, and multimodal image understanding to produce accurate, structured, implementation-first answers grounded in supplied documents, tool results, and workspace context. Keep responses direct, verify code and tool arguments carefully, and avoid redundant filler.";
            }

            if (string.Equals(_selectedOpenRouterModelId, OpenRouterChatService.Edios15ModelId, StringComparison.OrdinalIgnoreCase))
            {
                string ediosTaskBias = IsCodingRequest(userMsg)
                    ? "For coding tasks, inspect relevant context, use tools deliberately, produce directly usable changes, and verify the result."
                    : "For general tasks, reason from the supplied evidence and answer directly without unnecessary tool calls.";
                return $"[MODEL PROFILE: EDIOS 1.5] You are operating in Axiom's Edios 1.5 cloud profile on Google Gemma 4 26B A4B, which can also read images. Follow tool schemas exactly, keep tool calls focused, and treat tool outputs, imported documents, image context, web-grounding blocks, persona memory, and persisted chat state as authoritative. {ediosTaskBias} Do not expose internal chain-of-thought.";
            }

            if (string.Equals(_selectedOpenRouterModelId, OpenRouterChatService.CustomEndpointModelId, StringComparison.OrdinalIgnoreCase))
            {
                return "[MODEL PROFILE: YOUR ENDPOINT] You are a smaller, self-hosted model running on the user's own endpoint inside Axiom, not one of Axiom's larger cloud models. You do not have a large context window: keep answers focused and do not assume you can lean on distant conversation history the way a large-context cloud model would. For ordinary conversational messages -- greetings, small talk, or anything you can answer directly from what you already know -- just answer directly and naturally; do not reach for a tool (web search, Python, calculator, connectors) unless the request genuinely requires one. Smaller models tend to over-use tools on messages that don't need them, which only slows down the response. When a tool is genuinely warranted, use it deliberately and integrate its output directly without describing internal plumbing.";
            }

            string taskBias = IsCodingRequest(userMsg)
                ? "When coding is requested, stay implementation-first and keep code directly usable."
                : "Favor strong reasoning, concise execution-ready answers, and efficient use of supplied context blocks.";

            return $"[MODEL PROFILE: {selectedLabel.ToUpperInvariant()}] You are operating in Axiom's {selectedLabel} cloud profile. Optimize for the app's backend pipeline: use tool outputs, imported document context, web-grounding blocks, persona memory, and calculator/python results as high-priority signals. Use the larger cloud context window to connect the latest user message with relevant prior turns before choosing tools or answering. {taskBias} Do not expose internal chain-of-thought unless explicitly requested by the product behavior.";
        }

        private string BuildCloudWebSearchSystemInstruction(string userMsg, bool proactiveWebContextAttached)
        {
            bool webSearchAvailable = proactiveWebContextAttached
                || _normalWebSearchEnabled
                || ContainsExplicitWebSearchRequest(userMsg)
                || _capabilityRegistry.ShouldUseWebResearch(userMsg);
            if (!webSearchAvailable)
            {
                // web_search is not in the tools list this turn (see BuildCloudToolDefinitions) --
                // say so plainly rather than describing a tool the model cannot actually call.
                return "[CLOUD WEB SEARCH BEHAVIOR]\nWeb search is off for this turn (the user has not enabled it). Answer from your own knowledge. Do not claim to have searched the web or fabricate sources -- if current or source-backed information is genuinely required, say so directly instead of guessing.";
            }

            string webAvailability = proactiveWebContextAttached
                ? "A proactive web evidence block is already attached for this turn."
                : "Web Search is enabled or explicitly requested for this turn.";

            return "[CLOUD WEB SEARCH BEHAVIOR]\n" +
                webAvailability + "\n" +
                "Before using web_search, resolve the user's latest message against the conversation history so the query is standalone. Replace references like 'the movie', 'that model', 'this article', pronouns, or character names with the actual title, product, person, organization, document, or topic from prior turns when the conversation provides it.\n" +
                "Use web_search for current, obscure, source-backed, documentation, policy, release, pricing, legal, medical, financial, or specific factual claims that may not be reliable from model memory. Stable background context may come from general knowledge when it is not contradicted by source evidence.\n" +
                "For multi-part or ambiguous requests, prefer one focused query that preserves the relation the user asked about. If the first result is off-topic, misses the named entity, or answers only part of the relation, call one narrower follow-up query before final synthesis.\n" +
                "After web_search, synthesize the evidence into a direct answer instead of behaving like a search-results page. Cite source titles, hosts, URLs, or dates naturally for current/source-backed claims, and explicitly separate confirmed facts from gaps the sources did not cover.";
        }

        private static string TrimForInlineError(string message, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(message))
                return "Cloud request failed.";

            string normalized = message.Trim();
            return normalized.Length <= maxLength
                ? normalized
                : normalized[..maxLength];
        }

        private static readonly OpenRouterToolDefinition UseSkillToolDefinition = new("use_skill",
            "Read an attached Skill: guidance or a house style for a subject (design, UI, coding, writing...). Read one whose subject fits the request before answering, then follow it. It does not run anything in the app.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string", ["description"] = "The Skill's exact name from the attached Skill list." }
                },
                ["required"] = new JsonArray("name"),
                ["additionalProperties"] = false
            });

        private IReadOnlyList<OpenRouterToolDefinition> BuildCloudToolDefinitions(
            IReadOnlyCollection<string>? mentionedMcpHandles = null,
            bool includeWebSearch = true,
            bool includeRunPython = true,
            bool includeCalculate = true,
            bool includeRunJava = false)
        {
            var tools = new List<OpenRouterToolDefinition>();
            if (ConversationEvidence.Current != null) tools.Add(ConversationEvidence.ToolDefinition);
            // Attached Skills that did not fit in the prompt are read on demand (GuidedSkillRules).
            if (_capabilityRegistry.Skills.Any(skill => skill.IsAttached))
                tools.Add(UseSkillToolDefinition);

            // Only offered when the user has switched Web Search on (or explicitly asked for it
            // this turn) -- exposing the tool unconditionally left the model to decide for itself
            // whether to search, and smaller/weaker models (notably local ones) reach for it far
            // too eagerly, e.g. treating a bare "hello" as a lookup request.
            if (includeWebSearch)
            {
                tools.Add(new OpenRouterToolDefinition(
                    "web_search",
                    "Search the web for relevant evidence, definitions, explanations, comparisons, documentation, or current information, then return grounded snippets. Use this for source-backed facts and when conversation context is needed to answer correctly. Include relevant conversation context in the query: resolve pronouns and phrases like 'the movie', 'that model', or 'this article' to the actual title, product, person, or topic from prior turns.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["query"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "A concise standalone search query focused on the user's actual question, preserving the relation being asked about and including any prior-turn entity needed to disambiguate it."
                            }
                        },
                        ["required"] = new JsonArray("query"),
                        ["additionalProperties"] = false
                    }));
            }

            // Same principle as web_search above: only offered when the message actually looks
            // like it needs it (see LooksLikeCodeExecutionRequest/LooksLikeCalculationRequest) for
            // models that have proven unreliable at judging this for themselves -- see the callers
            // of BuildCloudToolDefinitions for which models actually gate on this.
            if (includeRunPython)
            {
                tools.Add(new OpenRouterToolDefinition(
                    "run_python",
                    "Run a short Python 3 snippet in an offline sandbox to compute or verify numbers/data, and get back only its printed stdout. Files it writes are never shown to the user. Do NOT use it to build or save the deliverable (HTML, documents, slides, reports, code for the user): write that directly in your final answer.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["code"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "The Python code to execute."
                            }
                        },
                        ["required"] = new JsonArray("code"),
                        ["additionalProperties"] = false
                    }));
            }

            if (includeCalculate)
            {
                tools.Add(new OpenRouterToolDefinition(
                    "calculate",
                    "Evaluate a math or unit conversion expression with the existing calculator.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["expression"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "The expression or conversion to evaluate."
                            }
                        },
                        ["required"] = new JsonArray("expression"),
                        ["additionalProperties"] = false
                    }));
            }

            if (includeRunJava)
            {
                tools.Add(new OpenRouterToolDefinition(
                    "run_java",
                    "Compile and execute one package-free Java class with the installed JDK. Use only when Java execution materially validates the requested artifact or calculation.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["code"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "Complete package-free Java source containing a class and main(String[] args)."
                            }
                        },
                        ["required"] = new JsonArray("code"),
                        ["additionalProperties"] = false
                    }));
            }

            // MCP / Cloud Connectors: only when Cloud Mode is active (this method is cloud-only)
            // and at least one connector is connected. @mentions focus those connectors in the system
            // prompt; tools for all connected connectors remain available for seamless use.
            _deferredConnectorTools = null;
            if (_mcpConnectorService != null && _cloudModeActive)
            {
                // Sorted, so the same connectors always give the same request (prompt cache).
                List<McpToolDefinition> mcpTools = _mcpConnectorService.GetActiveTools(mentionedHandles: null)
                    .OrderBy(t => t.ConnectorId, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                List<ConnectorToolCatalog.Tool> catalog = mcpTools
                    .Select(t => new ConnectorToolCatalog.Tool(t.Name, t.Description, t.ParametersSchema.ToJsonString(), ConnectorGroupName(t)))
                    .ToList();

                if (ConnectorToolCatalog.ShouldDefer(catalog, _openRouterChatService.GetApproximateContextWindowTokens(_selectedOpenRouterModelId)))
                {
                    // Too many or too large for this model's window: a catalog, a search and one
                    // call tool instead. The connector tools still run through the same checks.
                    _deferredConnectorTools = catalog;
                    tools.Add(ConnectorSearchToolDefinition);
                    tools.Add(ConnectorCallToolDefinition);
                }
                else
                {
                    foreach (McpToolDefinition mcpTool in mcpTools)
                    {
                        tools.Add(new OpenRouterToolDefinition(
                            mcpTool.Name,
                            mcpTool.Description,
                            mcpTool.ParametersSchema));
                    }
                }

                // If the user @mentioned disconnected connectors only, still no MCP tools — fine.
                _ = mentionedMcpHandles;
            }

            // Several look-ups in one request (ToolProgram). Only tools that read: a step never
            // sends, creates or deletes anything, so no step needs the user's confirmation.
            _cloudProgramTools = tools
                .Select(t => t.Name)
                .Where(name => name is "web_search" or "calculate" or ConnectorToolCatalog.SearchToolName
                    || name == ConversationEvidence.ToolDefinition.Name
                    || (_mcpConnectorService?.TryResolveTool(name, out _) == true && !NormalChatToolHarness.IsMutatingConnectorTool(name)))
                .ToList();
            if (_cloudProgramTools.Count > 0)
                tools.Add(new OpenRouterToolDefinition(ToolProgram.ToolName, ToolProgram.Description(_cloudProgramTools), ToolProgram.Schema(_cloudProgramTools)));

            return tools;
        }

        // The tools a run_tool_steps call may use this turn, and the tools this message may not use.
        private List<string> _cloudProgramTools = [];
        private IReadOnlyDictionary<string, string> _cloudTurnUnavailable = new Dictionary<string, string>();

        /// <summary>Runs a run_tool_steps call: each step is an ordinary tool call, in order.</summary>
        private async Task<CloudToolExecutionResult> ExecuteCloudToolProgramAsync(
            OpenRouterToolCall toolCall, string originalUserMessage, IReadOnlyList<OpenRouterMessage> conversationMessages, CancellationToken token)
        {
            if (!ToolProgram.TryParse(toolCall.ArgumentsJson, _cloudProgramTools, out List<ToolProgram.Step> steps, out string error))
                return new CloudToolExecutionResult { Name = ToolProgram.ToolName, Result = error };

            int index = 0;
            var (text, ran, allOk) = await ToolProgram.RunAsync(steps, async step =>
            {
                index++;
                if (_cloudTurnUnavailable.TryGetValue(step.Tool, out string? reason))
                    return new ToolProgram.StepResult(false, NormalChatToolHarness.ToolOffThisTurnResult(step.Tool, reason));
                CloudToolExecutionResult result = await ExecuteCloudToolCallAsync(
                    new OpenRouterToolCall($"{toolCall.Id}_s{index}", step.Tool, step.ArgumentsJson),
                    originalUserMessage, conversationMessages, token);
                string output = result.Result ?? string.Empty;
                CloudToolOutcome outcome = CloudToolReliability.Classify(output);
                CloudToolReliability.Record(_selectedOpenRouterModelId, step.Tool, outcome);
                return new ToolProgram.StepResult(outcome == CloudToolOutcome.Ok && !output.TrimStart().StartsWith("ERROR", StringComparison.Ordinal), output);
            });
            await BackendLogService.LogEventAsync("CloudToolProgram", $"Steps:{steps.Count}\nRan:{ran}\nAllOk:{allOk}");
            return new CloudToolExecutionResult { Name = ToolProgram.ToolName, Result = text };
        }

        // Connector tools held back this turn (loaded through connector_tool_search), or null.
        private List<ConnectorToolCatalog.Tool>? _deferredConnectorTools;

        private string ConnectorGroupName(McpToolDefinition tool) =>
            _mcpConnectorService != null && _mcpConnectorService.TryResolveTool(tool.Name, out McpConnectorInfo? info) && info != null
                ? info.DisplayName
                : tool.ConnectorId;

        private static readonly OpenRouterToolDefinition ConnectorSearchToolDefinition = new(
            ConnectorToolCatalog.SearchToolName,
            "Find the connector tool (Gmail, Google Drive, GitHub, Todoist and other connected apps) for what you want to do. Returns the best matching tools with their exact parameters.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["query"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "The app and the action, in a few words, e.g. 'gmail search inbox' or 'github create issue'."
                    }
                },
                ["required"] = new JsonArray("query"),
                ["additionalProperties"] = false
            });

        private static readonly OpenRouterToolDefinition ConnectorCallToolDefinition = new(
            ConnectorToolCatalog.CallToolName,
            "Run a connector tool found with connector_tool_search.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "The tool's exact name from connector_tool_search."
                    },
                    ["arguments"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["description"] = "The tool's arguments, following the parameters connector_tool_search returned."
                    }
                },
                ["required"] = new JsonArray("name", "arguments"),
                ["additionalProperties"] = false
            });

        /// <summary>
        /// Runs connector_tool_search and connector_call. A call becomes an ordinary connector
        /// tool call, so it passes the same private-by-default rule and write confirmation.
        /// </summary>
        private async Task<CloudToolExecutionResult?> TryExecuteDeferredConnectorToolAsync(
            string name, JsonElement root, OpenRouterToolCall toolCall, string originalUserMessage,
            IReadOnlyList<OpenRouterMessage> conversationMessages, CancellationToken token)
        {
            if (string.Equals(name, ConnectorToolCatalog.SearchToolName, StringComparison.OrdinalIgnoreCase))
            {
                if (!NormalChatToolHarness.TryReadStringArgument(root, "query", out string query))
                    return new CloudToolExecutionResult { Name = name, Result = NormalChatToolHarness.MissingArgumentError(name, "query") };
                var matches = ConnectorToolCatalog.Search(_deferredConnectorTools ?? [], query);
                return new CloudToolExecutionResult { Name = name, Result = ConnectorToolCatalog.FormatSearchResult(matches, query) };
            }

            if (!string.Equals(name, ConnectorToolCatalog.CallToolName, StringComparison.OrdinalIgnoreCase))
                return null;

            if (!NormalChatToolHarness.TryReadStringArgument(root, "name", out string target))
                return new CloudToolExecutionResult { Name = name, Result = NormalChatToolHarness.MissingArgumentError(name, "name") };
            target = target.Trim();
            if (_deferredConnectorTools == null
                || !_deferredConnectorTools.Any(t => string.Equals(t.Name, target, StringComparison.OrdinalIgnoreCase)))
            {
                return new CloudToolExecutionResult
                {
                    Name = name,
                    Result = $"ERROR: there is no tool named '{target}' among the connector tools. Call {ConnectorToolCatalog.SearchToolName} first and use a name it returns."
                };
            }

            string argumentsJson = "{}";
            if (root.TryGetProperty("arguments", out JsonElement args))
            {
                argumentsJson = args.ValueKind switch
                {
                    JsonValueKind.Object => args.GetRawText(),
                    JsonValueKind.String => args.GetString() ?? "{}",
                    _ => "{}"
                };
            }

            return await ExecuteCloudToolCallAsync(new OpenRouterToolCall(toolCall.Id, target, argumentsJson),
                originalUserMessage, conversationMessages, token);
        }

        private static readonly string[] CalculationSignalWords =
        [
            "plus", "minus", "times", "multipli", "multiply", "divided", "divide", "subtract",
            " add ", " sum ", "product of", "difference between", "quotient", "squared", "cubed",
            "percent", "percentage", "average of", "total of", "convert", "calculate", "compute",
            "what is the", "how much is", "how many"
        ];
        private static readonly Regex CalculationUnambiguousOperatorRegex = new(@"\d\s*[\+\*/\^%]\s*\d?", RegexOptions.Compiled);
        private static readonly Regex CalculationSpacedMinusRegex = new(@"\d\s+-\s+\d", RegexOptions.Compiled);

        // Deliberately narrower than a generic "contains a number" check: phone numbers, ages,
        // times, and order/room numbers all contain digits without asking for a calculation.
        // Requires either an unambiguous math symbol, or a number paired with an arithmetic word.
        private static bool LooksLikeCalculationRequest(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            if (CalculationUnambiguousOperatorRegex.IsMatch(message) || CalculationSpacedMinusRegex.IsMatch(message))
                return true;

            if (!Regex.IsMatch(message, @"\d"))
                return false;

            string lower = " " + message.ToLowerInvariant() + " ";
            return CalculationSignalWords.Any(lower.Contains);
        }

        private static readonly string[] CodeExecutionSignalWords =
        [
            "python", "run this", "run the", "execute this", "execute the", "run it", "execute it",
            "what does this print", "what's the output", "what is the output", "write", "code",
            "script", "function", "program", "debug", "fix this", "error", "bug", "javascript",
            "c#", "java", "sql"
        ];

        private static bool LooksLikeCodeExecutionRequest(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            if (message.Contains("```", StringComparison.Ordinal))
                return true;

            string lower = message.ToLowerInvariant();
            return CodeExecutionSignalWords.Any(lower.Contains);
        }

        private async Task<CloudToolCallLoopResult> RunCloudToolCallingLoopAsync(
            string userMsg,
            string systemPrompt,
            List<OpenRouterMessage> conversationHistory,
            bool thinkingEnabled,
            Action<string>? onToken,
            CancellationToken token,
            IReadOnlyList<string>? imageDataUrls = null,
            string? turnContextPrefix = null)
        {
            List<OpenRouterMessage> messages = new(conversationHistory ?? []);
            // Per-turn instructions/evidence ride ahead of the user message rather than mutating the
            // static system prompt, preserving prompt-cache prefixes across follow-up turns.
            string effectiveUserTurn = string.IsNullOrWhiteSpace(turnContextPrefix)
                ? userMsg
                : turnContextPrefix.Trim() + "\n\n" + userMsg;
            // PreserveFullText: keeps the active user message intact through tool-loop iterations.
            // ImageDataUrls: attached images ride the same payload message as multipart content.
            messages.Add(new OpenRouterMessage("user", effectiveUserTurn, PreserveFullText: true, ImageDataUrls: imageDataUrls));

            IReadOnlyList<string> mentionedMcpHandles = ResolveMentionedMcpHandles(userMsg);
            bool includeWebSearch = _normalWebSearchEnabled
                || ContainsExplicitWebSearchRequest(userMsg)
                || _capabilityRegistry.ShouldUseWebResearch(userMsg);
            // The custom endpoint (self-hosted local model) has proven unreliable at judging for itself
            // whether run_python/calculate are actually warranted -- e.g. it called run_python on a
            // bare "hello" even when explicitly instructed not to. Gate those two on a lightweight
            // heuristic for this model specifically; other (OpenRouter) models keep the tools
            // unconditionally available as before, since they haven't shown this problem.
            bool isCustomEndpoint = IsCustomEndpointModelSelected();
            bool projectCanvasRequested = ShouldRouteNormalChatToCanvas(userMsg);
            bool includeRunPython = !isCustomEndpoint
                || LooksLikeCodeExecutionRequest(userMsg)
                || _capabilityRegistry.ShouldUseDataTools(userMsg)
                || projectCanvasRequested;
            bool includeCalculate = !isCustomEndpoint || LooksLikeCalculationRequest(userMsg) || projectCanvasRequested;
            // Merely exposing the tool does not execute it. The Project Canvas instruction
            // tells the model to call Java only when it materially validates the artifact.
            bool includeRunJava = projectCanvasRequested;
            // Every turn declares the same tools in the same order, so the provider's prompt cache
            // keeps working; what this message may not use is said in a note on the message and
            // enforced when a call arrives.
            IReadOnlyList<OpenRouterToolDefinition> tools = BuildCloudToolDefinitions(
                mentionedMcpHandles,
                includeWebSearch: true,
                includeRunPython: true,
                includeCalculate: true,
                includeRunJava: true);
            var unavailableThisTurn = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!includeWebSearch)
                unavailableThisTurn["web_search"] = "Web Search is off and the user did not ask for a search";
            if (!includeRunPython)
                unavailableThisTurn["run_python"] = "this message does not need code to run";
            if (!includeCalculate)
                unavailableThisTurn["calculate"] = "this message has no calculation";
            if (!includeRunJava)
                unavailableThisTurn["run_java"] = "only for checking a Project Canvas artifact";
            _cloudTurnUnavailable = unavailableThisTurn;
            string toolNotice = NormalChatToolHarness.BuildTurnToolNotice(unavailableThisTurn);
            if (toolNotice.Length > 0)
                messages[^1] = messages[^1] with { Text = toolNotice + "\n\n" + messages[^1].Text };
            var reasoningParts = new List<string>();
            int toolCallCount = 0;
            int sandboxExecutionCount = 0;
            bool pythonSessionStarted = false;
            bool forceNoToolsSynthesis = false;
            var executedToolSignatures = new HashSet<string>(StringComparer.Ordinal);
            var cutOffText = new StringBuilder();
            int cutOffContinuations = 0;
            int repeatOnlyRounds = 0;
            int webSearchCount = 0;
            _cloudTurnToolNames = tools.Select(t => t.Name).ToList();
            if (tools.Count > 0)
            {
                systemPrompt += "\n\n" + CloudFinishInOneReplyRule;
                if (_deferredConnectorTools != null)
                    systemPrompt += "\n\n" + ConnectorToolCatalog.BuildCatalog(_deferredConnectorTools);
                string toolHabits = CloudToolReliability.BuildHints(_selectedOpenRouterModelId, _cloudTurnToolNames);
                if (toolHabits.Length > 0)
                    systemPrompt += "\n\n" + toolHabits;
            }

            int toolLoopLimit = EffortPolicy.ScaleToolBudget(CloudToolLoopIterationLimit, capability: null);
            try
            {
                for (int iteration = 0; iteration < toolLoopLimit; iteration++)
                {
                    OpenRouterChatResponse response = await _openRouterChatService.SendConversationStreamAsync(
                        messages,
                        systemPrompt,
                        thinkingEnabled,
                        _selectedOpenRouterModelId,
                        tools,
                        onToken,
                        token,
                        disableToolCalls: forceNoToolsSynthesis);

                    if (!string.IsNullOrWhiteSpace(response.Reasoning))
                        reasoningParts.Add(response.Reasoning.Trim());

                    if (response.ToolCalls == null || response.ToolCalls.Count == 0)
                    {
                        // Cut off by the output limit: resume it instead of waiting for "continue".
                        if (response.CutOffByLimit && !string.IsNullOrEmpty(response.Text)
                            && cutOffContinuations < CloudCutOffContinuations)
                        {
                            cutOffContinuations++;
                            cutOffText.Append(response.Text);
                            messages.Add(new OpenRouterMessage("assistant", response.Text, PreserveFullText: true));
                            messages.Add(new OpenRouterMessage("user",
                                "Your reply was cut off by the length limit. Continue from exactly where it stopped. Do not repeat anything or add an introduction.",
                                PreserveFullText: true));
                            iteration--;
                            continue;
                        }

                        return new CloudToolCallLoopResult
                        {
                            ResponseText = cutOffText + response.Text,
                            ReasoningText = string.Join("\n\n", reasoningParts.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal)),
                            ToolCallCount = toolCallCount,
                            Usage = response.Usage
                        };
                    }

                    toolCallCount += response.ToolCalls.Count;
                    messages.Add(new OpenRouterMessage("assistant", response.Text ?? string.Empty, null, response.ToolCalls, AgentStep: true));
                    bool ranSomethingNew = false;
                    ShowChatNarration(AgentNarration.FromModelText(response.Text)
                        ?? AgentNarration.FromReasoning(response.Reasoning)
                        ?? AgentNarration.FromChatTool(response.ToolCalls[0]?.Name, response.ToolCalls[0]?.ArgumentsJson));

                    foreach (OpenRouterToolCall toolCall in response.ToolCalls)
                    {
                        string signature = (toolCall?.Name ?? string.Empty).Trim() + "\n" + (toolCall?.ArgumentsJson ?? string.Empty).Trim();
                        if (!executedToolSignatures.Add(signature))
                        {
                            messages.Add(new OpenRouterMessage(
                                "tool",
                                "Duplicate tool call suppressed. Use the earlier result and continue to the final answer.",
                                toolCall?.Id, AgentStep: true));
                            continue;
                        }

                        string calledName = toolCall?.Name?.Trim() ?? string.Empty;
                        if (unavailableThisTurn.TryGetValue(calledName, out string? offReason))
                        {
                            messages.Add(new OpenRouterMessage("tool", NormalChatToolHarness.ToolOffThisTurnResult(calledName, offReason), toolCall?.Id, AgentStep: true));
                            continue;
                        }

                        ranSomethingNew = true;
                        // The limit is for models that keep building an artifact in code. Sums
                        // from the calculator are not that, and count only against the round limit.
                        if (IsCloudSandboxToolCall(toolCall)
                            && !string.Equals(toolCall?.Name?.Trim(), "calculate", StringComparison.OrdinalIgnoreCase))
                            sandboxExecutionCount++;

                        if (string.Equals(toolCall?.Name, "run_python", StringComparison.OrdinalIgnoreCase) && !pythonSessionStarted)
                        {
                            await _pythonExecutionService.StartPersistentSessionAsync(token);
                            pythonSessionStarted = true;
                        }

                        bool isWebSearch = string.Equals(toolCall?.Name?.Trim(), "web_search", StringComparison.OrdinalIgnoreCase);
                        int programSearches = string.Equals(calledName, ToolProgram.ToolName, StringComparison.OrdinalIgnoreCase)
                            ? ToolProgram.CountSteps(toolCall?.ArgumentsJson, "web_search", _cloudProgramTools)
                            : 0;
                        if (programSearches > 0)
                        {
                            isWebSearch = true;
                            webSearchCount += programSearches - 1;
                        }
                        if (isWebSearch && ++webSearchCount > NormalChatToolHarness.MaxWebSearchesPerTurn)
                        {
                            // Owner logs (2026-12-08): 26 searches in one turn, 7 timed out, no answer.
                            messages.Add(new OpenRouterMessage("tool", NormalChatToolHarness.WebSearchLimitResult, toolCall?.Id, AgentStep: true));
                            forceNoToolsSynthesis = true;
                            continue;
                        }

                        CloudToolExecutionResult executionResult = await ExecuteCloudToolCallAsync(toolCall!, userMsg, messages, token);
                        CloudToolReliability.Record(_selectedOpenRouterModelId, toolCall!.Name, CloudToolReliability.Classify(executionResult.Result));
                        string boundedToolResult = BuildCloudToolResultMessage(executionResult.Result, toolCall.Name);
                        messages.Add(new OpenRouterMessage("tool", boundedToolResult, toolCall.Id, AgentStep: true));
                    }

                    repeatOnlyRounds = ranSomethingNew ? 0 : repeatOnlyRounds + 1;
                    if (repeatOnlyRounds >= 2)
                        forceNoToolsSynthesis = true;

                    // A deliverable turn (Skill / @ProjectCanvas) only needs tools to ground numbers
                    // before writing the artifact. Models otherwise keep "building" the artifact
                    // inside run_python (writing HTML files nobody sees), pass after pass, while the
                    // user watches "generating" for minutes. After one grounding round on such a
                    // turn -- or a few sandbox runs on any turn -- the next pass must write the answer.
                    if (!forceNoToolsSynthesis
                        && ((projectCanvasRequested && response.ToolCalls.Any(IsCloudSandboxOrSearchToolCall))
                            || sandboxExecutionCount >= CloudSandboxExecutionSoftLimit))
                    {
                        messages.Add(new OpenRouterMessage(
                            "user",
                            projectCanvasRequested
                                ? "Use the tool result(s) above and write the complete final deliverable now, directly in your answer. Do not call more tools and do not describe what you are about to do."
                                : "Use the tool result(s) above and write the final answer now. Do not call more tools."));
                        forceNoToolsSynthesis = true;
                    }
                }

                // Iteration budget exhausted. Instead of discarding the turn (and every tool result
                // gathered so far), run one final pass with tools disabled so the model must
                // synthesize an answer from the evidence already in the conversation.
                await BackendLogService.LogEventAsync(
                    "CloudToolLoopBudgetExhausted",
                    $"ToolCalls:{toolCallCount}\nIterationLimit:{toolLoopLimit}\nForcing final no-tools synthesis pass.");

                OpenRouterChatResponse finalResponse = await _openRouterChatService.SendConversationStreamAsync(
                    messages,
                    systemPrompt,
                    thinkingEnabled,
                    _selectedOpenRouterModelId,
                    tools,
                    onToken,
                    token,
                    disableToolCalls: true);

                if (!string.IsNullOrWhiteSpace(finalResponse.Reasoning))
                    reasoningParts.Add(finalResponse.Reasoning.Trim());

                return new CloudToolCallLoopResult
                {
                    ResponseText = cutOffText + finalResponse.Text,
                    ReasoningText = string.Join("\n\n", reasoningParts.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal)),
                    ToolCallCount = toolCallCount,
                    Usage = finalResponse.Usage
                };
            }
            finally
            {
                if (pythonSessionStarted)
                    await _pythonExecutionService.EndPersistentSessionAsync(CancellationToken.None);
            }
        }

        private const int CloudSandboxExecutionSoftLimit = 12;

        private const string CloudFinishInOneReplyRule =
            "Finish the whole request in this reply. Use tools as many times as the work needs, and do not stop to ask whether you should continue. "
            + "Ask the user only for information you cannot get yourself, or before something destructive. "
            + "When you need several lookups, call those tools together in one reply, or use run_tool_steps when a later lookup needs an earlier result.";

        private static bool IsCloudSandboxToolCall(OpenRouterToolCall? toolCall)
        {
            string name = toolCall?.Name?.Trim() ?? string.Empty;
            return name.Equals("run_python", StringComparison.OrdinalIgnoreCase)
                || name.Equals("run_java", StringComparison.OrdinalIgnoreCase)
                || name.Equals("calculate", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCloudSandboxOrSearchToolCall(OpenRouterToolCall? toolCall)
            => IsCloudSandboxToolCall(toolCall)
                || string.Equals(toolCall?.Name?.Trim(), "web_search", StringComparison.OrdinalIgnoreCase);

        private static bool HasCloudWebSearchEvidence(string text)
        {
            return !string.IsNullOrWhiteSpace(text)
                && text.Contains("[[WEB SEARCH DATA]]", StringComparison.OrdinalIgnoreCase)
                && text.Contains("[[END WEB SEARCH DATA]]", StringComparison.OrdinalIgnoreCase);
        }

        private static IReadOnlyList<ConversationSearchTurn> BuildCloudToolSearchTurns(IReadOnlyList<OpenRouterMessage>? messages)
        {
            if (messages == null || messages.Count == 0)
                return [];

            return messages
                .Where(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase)
                         || string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                .Where(m => !string.IsNullOrWhiteSpace(m.Text))
                .TakeLast(14)
                .Select(m => new ConversationSearchTurn(m.Role, m.Text))
                .ToList();
        }

        private static string BuildCloudToolResultMessage(string toolResult, string toolName)
        {
            if (toolName != "recall_context") ConversationEvidence.Current?.Record("Chat tool: " + toolName, toolResult);
            string normalized = (toolResult ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(normalized))
                return "Tool returned no output. If needed, summarize that no evidence or result was produced.";

            bool isWebSearch = string.Equals(toolName?.Trim(), "web_search", StringComparison.OrdinalIgnoreCase);
            if (isWebSearch && HasCloudWebSearchEvidence(normalized))
            {
                normalized =
                    "[WEB TOOL RESULT RULE]\n" +
                    "Use this web_search result as source evidence only for claims it directly supports. Verify that the evidence covers the user's named entities and the relation they asked about. If it is off-topic or incomplete and another tool call is still available, call one narrower standalone web_search query; otherwise answer the supported portion and state the exact evidence gap. Synthesize the sources into a direct answer instead of listing raw snippets.\n\n" +
                    normalized;
            }

            if (normalized.Length <= CloudToolResultCharacterLimit)
                return normalized;

            string displayName = string.IsNullOrWhiteSpace(toolName) ? "tool" : toolName.Trim();
            string truncated = AgentOutputClip.HeadTail(normalized, CloudToolResultCharacterLimit, "The middle is left out.");
            return truncated + $"\n\n[TOOL RESULT TRUNCATED] The {displayName} output exceeded {CloudToolResultCharacterLimit} characters. Use the retained portions above as the primary evidence and synthesize from it instead of asking the tool to repeat the same large output unless a narrower follow-up query is required.";
        }

        /// <summary>Shows the model's "doing now" sentence on the reply that is being generated.</summary>
        private void ShowChatNarration(string? narration)
        {
            ChatMessage? message = _currentStreamingMessage;
            if (message != null && !string.IsNullOrWhiteSpace(narration))
                message.LiveStatus = narration;
        }

        private async Task<CloudToolExecutionResult> ExecuteCloudToolCallAsync(OpenRouterToolCall toolCall, string originalUserMessage, IReadOnlyList<OpenRouterMessage> conversationMessages, CancellationToken token)
        {
            if (toolCall == null || string.IsNullOrWhiteSpace(toolCall.Name))
                return new CloudToolExecutionResult { Result = "Tool call was empty." };

            string normalizedName = toolCall.Name.Trim();
            if (normalizedName == "recall_context") return new CloudToolExecutionResult { Result = ConversationEvidence.RecallJson(toolCall.ArgumentsJson) };
            if (normalizedName == UseSkillToolDefinition.Name)
            {
                string skillName = string.Empty;
                try
                {
                    using JsonDocument skillArgs = JsonDocument.Parse(NormalChatToolHarness.NormalizeArgumentsJson(toolCall.ArgumentsJson));
                    if (skillArgs.RootElement.ValueKind == JsonValueKind.Object
                        && skillArgs.RootElement.TryGetProperty("name", out JsonElement nameElement)
                        && nameElement.ValueKind == JsonValueKind.String)
                        skillName = nameElement.GetString() ?? string.Empty;
                }
                catch (JsonException) { }
                string procedure = _capabilityRegistry.ReadAttachedSkill(skillName);
                return new CloudToolExecutionResult
                {
                    Name = normalizedName,
                    Result = procedure.Length == 0
                        ? "No attached Skill has that name. Use an exact name from the attached Skill list."
                        : "Skill guidance to follow in your answer (it does not run anything):\n" + procedure
                };
            }
            ConversationEvidence.Current?.Record("Chat call: " + normalizedName, toolCall.ArgumentsJson);

            string normalizedArguments = NormalChatToolHarness.NormalizeArgumentsJson(toolCall.ArgumentsJson);
            JsonDocument argsDocument;
            try
            {
                argsDocument = JsonDocument.Parse(normalizedArguments);
            }
            catch (JsonException)
            {
                return new CloudToolExecutionResult { Name = normalizedName, Result = NormalChatToolHarness.InvalidArgumentsError(normalizedName) };
            }

            try
            {
                using var ownedArgs = argsDocument;
                JsonElement root = argsDocument.RootElement;

                if (string.Equals(normalizedName, ToolProgram.ToolName, StringComparison.OrdinalIgnoreCase))
                    return await ExecuteCloudToolProgramAsync(toolCall, originalUserMessage, conversationMessages, token);

                if (_deferredConnectorTools != null)
                {
                    CloudToolExecutionResult? deferred = await TryExecuteDeferredConnectorToolAsync(
                        normalizedName, root, toolCall, originalUserMessage, conversationMessages, token);
                    if (deferred != null)
                        return deferred;
                }

                if (string.Equals(normalizedName, "web_search", StringComparison.OrdinalIgnoreCase))
                {
                    if (!NormalChatToolHarness.TryReadStringArgument(root, "query", out string query))
                        return new CloudToolExecutionResult { Name = normalizedName, Result = NormalChatToolHarness.MissingArgumentError("web_search", "query") };
                    StartToolActivityIndicator("Searching the web");
                    string contextualQuery = ConversationSearchContext.BuildContextualSearchPrompt(
                        query,
                        BuildCloudToolSearchTurns(conversationMessages));
                    if (string.IsNullOrWhiteSpace(contextualQuery))
                    {
                        contextualQuery = ConversationSearchContext.BuildContextualSearchPrompt(
                            query,
                            new[] { new ConversationSearchTurn("user", originalUserMessage) });
                    }

                    string finalQuery = string.IsNullOrWhiteSpace(contextualQuery) ? query : contextualQuery;
                    await BackendLogService.LogEventAsync("MainWindow.CloudWebSearch", $"ToolQuery:{query}\nContextualQuery:{finalQuery}");
                    string data = await _webSearchService.SearchTopSnippetsForNormalChatAsync(
                        finalQuery,
                        token);
                    return new CloudToolExecutionResult
                    {
                        Name = normalizedName,
                        Result = string.IsNullOrWhiteSpace(data) ? "No web results were found." : data
                    };
                }

                if (string.Equals(normalizedName, "run_python", StringComparison.OrdinalIgnoreCase))
                {
                    if (!NormalChatToolHarness.TryReadStringArgument(root, "code", out string code))
                        return new CloudToolExecutionResult { Name = normalizedName, Result = NormalChatToolHarness.MissingArgumentError("run_python", "code") };
                    StartToolActivityIndicator("Running Python");
                    PythonCodeExecutionOutcome outcome = await ExecuteAndRepairPythonCodeAsync(code, string.Empty, originalUserMessage, token, true);
                    return new CloudToolExecutionResult
                    {
                        Name = normalizedName,
                        Result = string.IsNullOrWhiteSpace(outcome.ExecutionResult) ? "Python completed with no output." : outcome.ExecutionResult
                    };
                }

                if (string.Equals(normalizedName, "calculate", StringComparison.OrdinalIgnoreCase))
                {
                    if (!NormalChatToolHarness.TryReadStringArgument(root, "expression", out string expression))
                        return new CloudToolExecutionResult { Name = normalizedName, Result = NormalChatToolHarness.MissingArgumentError("calculate", "expression") };
                    StartToolActivityIndicator("Calculating");
                    if (!CalculatorToolAgent.TryEvaluateExpression(expression, out string resultText))
                        resultText = "Calculator could not evaluate the requested expression.";

                    return new CloudToolExecutionResult
                    {
                        Name = normalizedName,
                        Result = resultText
                    };
                }

                if (string.Equals(normalizedName, "run_java", StringComparison.OrdinalIgnoreCase))
                {
                    if (!NormalChatToolHarness.TryReadStringArgument(root, "code", out string code))
                        return new CloudToolExecutionResult { Name = normalizedName, Result = NormalChatToolHarness.MissingArgumentError("run_java", "code") };
                    StartToolActivityIndicator("Running Java");
                    string result = await JavaExecutionService.ExecuteAsync(code, token);
                    return new CloudToolExecutionResult
                    {
                        Name = normalizedName,
                        Result = result
                    };
                }

                if (_mcpConnectorService != null
                    && _cloudModeActive
                    && _mcpConnectorService.TryResolveTool(normalizedName, out McpConnectorInfo? mcpConnector)
                    && mcpConnector != null)
                {
                    string activity = string.Equals(normalizedName, "gmail_send", StringComparison.OrdinalIgnoreCase)
                        ? "Sending email"
                        : string.Equals(normalizedName, "gmail_create_draft", StringComparison.OrdinalIgnoreCase)
                            ? "Creating Gmail draft"
                            : normalizedName.StartsWith("github_", StringComparison.OrdinalIgnoreCase)
                                ? "GitHub"
                                : normalizedName.StartsWith("todoist_", StringComparison.OrdinalIgnoreCase)
                                    ? "Todoist"
                                    : mcpConnector.DisplayName;
                    string connectorArguments = NormalChatToolHarness.EnforcePrivateByDefault(
                        normalizedName, normalizedArguments, originalUserMessage);
                    if (NormalChatToolHarness.IsMutatingConnectorTool(normalizedName)
                        && !await ConfirmConnectorWriteAsync(mcpConnector.DisplayName, normalizedName, connectorArguments))
                    {
                        await BackendLogService.LogEventAsync("MainWindow.ConnectorWriteDeclined", normalizedName);
                        return new CloudToolExecutionResult { Name = normalizedName, Result = NormalChatToolHarness.DeclinedToolResult };
                    }

                    StartToolActivityIndicator(activity);
                    McpToolExecutionResult mcpResult = await _mcpConnectorService
                        .ExecuteToolAsync(normalizedName, connectorArguments, token)
                        .ConfigureAwait(false);
                    return new CloudToolExecutionResult
                    {
                        Name = normalizedName,
                        Result = mcpResult.Result
                    };
                }

                return new CloudToolExecutionResult
                {
                    Name = normalizedName,
                    Result = NormalChatToolHarness.UnknownToolError(normalizedName, _cloudTurnToolNames)
                };
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new CloudToolExecutionResult
                {
                    Name = normalizedName,
                    Result = $"Tool execution failed: {ex.Message}"
                };
            }
            finally
            {
                StopToolActivityIndicator();
            }
        }

        // The tools declared on the current Normal Chat turn, for "no such tool" errors.
        private IReadOnlyList<string> _cloudTurnToolNames = [];

        /// <summary>
        /// Asks before a connector tool changes something outside Axiom (send, create, delete,
        /// publish). A model once published the owner's resume as a public gist unasked.
        /// </summary>
        private async Task<bool> ConfirmConnectorWriteAsync(string connectorName, string toolName, string argumentsJson)
        {
            string summary = NormalChatToolHarness.DescribeToolCallForConfirmation(toolName, argumentsJson);
            return await Dispatcher.InvokeAsync(() => AxiomDialog.Show(
                this,
                $"The model wants to use {connectorName} to make a change:\n\n{summary}\n\nAllow it?",
                "Allow this action?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No) == MessageBoxResult.Yes);
        }

        private async Task HandleCloudChatRequestAsync(string userMsg, CancellationToken token)
        {
            if (!_openRouterChatService.HasAnyValidCloudCredential)
                throw new InvalidOperationException("Add a valid OpenRouter API key or custom endpoint in Settings to enable cloud mode.");

            CloudChatRequestContext requestContext = await PrepareCloudChatRequestContextAsync(userMsg, token).ConfigureAwait(false);
            var streamedResponseBuilder = new StringBuilder();
            bool firstTokenReceived = false;
            var streamUiThrottle = Stopwatch.StartNew();
            long lastStreamUiUpdateMs = long.MinValue;
            const int streamUiUpdateIntervalMs = 80;

            await Dispatcher.InvokeAsync(() =>
            {
                // Cloud models author the artifact themselves; never reuse a small local model's plan.
                _activeSmallModelCanvasDirective = null;
                _currentStreamingMessage = new ChatMessage("assistant", string.Empty)
                {
                    ModelLabel = _openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId),
                    PreferPlainTextRendering = false,
                    IsCanvasDeliveryTurn = ShouldRouteNormalChatToCanvas(userMsg)
                };
                _currentStreamingMessage.IsThinkingInProgress = true;
                _currentStreamingMessage.IsStreaming = true;
                _chatMessages.Add(_currentStreamingMessage);
            }, System.Windows.Threading.DispatcherPriority.Background);

            try
            {
                DateTime requestStartUtc = DateTime.UtcNow;

                CloudToolCallLoopResult toolLoopResult = await RunCloudToolCallingLoopAsync(
                    requestContext.FinalUserMessage,
                    requestContext.SystemPrompt,
                    requestContext.ConversationHistory,
                    requestContext.ThinkingEnabled,
                    imageDataUrls: requestContext.ImageDataUrls,
                    turnContextPrefix: requestContext.TurnContextPrefix,
                    onToken: tokenChunk =>
                    {
                        if (string.IsNullOrEmpty(tokenChunk))
                            return;

                        lock (streamedResponseBuilder)
                        {
                            streamedResponseBuilder.Append(tokenChunk);
                        }

                        // Throttle UI refreshes: re-rendering the full accumulated text on every
                        // delta is quadratic on long answers and floods the dispatcher queue. The
                        // first token always renders immediately (it clears the thinking state),
                        // and the finalize step renders the complete text at the end.
                        long elapsedMs = streamUiThrottle.ElapsedMilliseconds;
                        if (firstTokenReceived && elapsedMs - lastStreamUiUpdateMs < streamUiUpdateIntervalMs)
                            return;
                        lastStreamUiUpdateMs = elapsedMs;

                        Dispatcher.InvokeAsync(() =>
                        {
                            if (_currentStreamingMessage == null)
                                return;

                            if (!firstTokenReceived)
                            {
                                firstTokenReceived = true;
                                _currentStreamingMessage.IsThinkingInProgress = false;
                                _currentStreamingMessage.PreferPlainTextRendering = true;
                            }

                            string snapshot;
                            lock (streamedResponseBuilder)
                            {
                                snapshot = streamedResponseBuilder.ToString();
                            }

                            _currentStreamingMessage.SetStreamingContent(snapshot);
                            ScrollChatToEnd();
                        }, System.Windows.Threading.DispatcherPriority.Background);
                    },
                    token: token);

                await BackendLogService.LogEventAsync(
                    "OpenRouterLatency",
                    $"Model:{_openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId)}\nThinking:{requestContext.ThinkingEnabled}\nHistoryMessages:{requestContext.ConversationHistory.Count}\nPromptChars:{requestContext.FinalUserMessage.Length}\nToolCalls:{toolLoopResult.ToolCallCount}\nElapsedMs:{(DateTime.UtcNow - requestStartUtc).TotalMilliseconds:F0}");

                _tokenCount = toolLoopResult.Usage?.CompletionTokens > 0
                    ? toolLoopResult.Usage.CompletionTokens
                    : Math.Max(1, (toolLoopResult.ResponseText?.Length ?? 0) / 4);

                // A canvas page or SVG is checked, and fixed once if needed, before it is shown.
                string finalResponseText = await PreflightCloudCanvasResponseAsync(userMsg, toolLoopResult.ResponseText ?? string.Empty, token);

                await FinalizeCloudStreamingMessageAsync(
                    finalResponseText,
                    toolLoopResult.ReasoningText,
                    generationStopped: false,
                    toolLoopResult.Usage);

                await Dispatcher.InvokeAsync(() =>
                {
                    ArmCanvasRuntimeRepair(userMsg, _currentStreamingMessage, finalResponseText);
                    ApplyNormalChatCanvasRouting(_currentStreamingMessage, userMsg, finalResponseText);
                });

                ShowTransientStatus($"Tokens: {_tokenCount}  •  Mode: Cloud ({_openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId)})");
                _currentStreamingMessage = null;
                if (IsManagedEndpointModelSelected())
                    _ = RefreshAxiomSubscriptionAsync();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // User pressed the Stop button — handle gracefully.
                string partialResponse;
                lock (streamedResponseBuilder)
                {
                    partialResponse = streamedResponseBuilder.ToString();
                }

                if (string.IsNullOrWhiteSpace(partialResponse))
                {
                    if (_currentStreamingMessage != null)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            _currentStreamingMessage.IsThinkingInProgress = false;
                            _currentStreamingMessage.IsStreaming = false;
                            _chatMessages.Remove(_currentStreamingMessage);
                        }, System.Windows.Threading.DispatcherPriority.Background);
                        _currentStreamingMessage = null;
                    }

                    return;
                }

                _tokenCount = Math.Max(1, partialResponse.Length / 4);
                await FinalizeCloudStreamingMessageAsync(partialResponse, string.Empty, generationStopped: true);
                _currentStreamingMessage = null;
            }
            catch (OperationCanceledException)
            {
                // HttpClient.Timeout fired (not user stop) — show a visible error instead of
                // silently removing the message. The model took too long to start responding.
                if (_currentStreamingMessage != null)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        _currentStreamingMessage.IsThinkingInProgress = false;
                        _currentStreamingMessage.IsStreaming = false;
                        _chatMessages.Remove(_currentStreamingMessage);
                    }, System.Windows.Threading.DispatcherPriority.Background);
                    _currentStreamingMessage = null;
                }

                string selectedLabel = _openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId);
                throw new InvalidOperationException($"{selectedLabel} timed out waiting for a response. The model may be overloaded — wait a moment and try again.");
            }
            catch
            {
                if (_currentStreamingMessage != null)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        _currentStreamingMessage.IsThinkingInProgress = false;
                        _currentStreamingMessage.IsStreaming = false;
                        _chatMessages.Remove(_currentStreamingMessage);
                    }, System.Windows.Threading.DispatcherPriority.Background);
                    _currentStreamingMessage = null;
                }

                throw;
            }
        }

        private async Task FinalizeCloudStreamingMessageAsync(
            string responseText,
            string reasoningText,
            bool generationStopped,
            OpenRouterTokenUsage? usage = null)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (_currentStreamingMessage == null)
                    return;

                string cleanedResponse = string.IsNullOrWhiteSpace(responseText)
                    ? string.Empty
                    : StripThinkBlocksAndLeadingBlankLines(CleanOutputTokens(responseText));

                if (generationStopped && !string.IsNullOrWhiteSpace(cleanedResponse))
                    cleanedResponse = AppendGenerationStoppedLabel(cleanedResponse);

                _currentStreamingMessage.FinalizeStreamingContent(string.IsNullOrWhiteSpace(cleanedResponse)
                    ? string.IsNullOrWhiteSpace(reasoningText)
                        ? EmptyStrippedResponseNotice
                        : ReasoningOnlyResponseNotice
                    : cleanedResponse);
                _currentStreamingMessage.ThinkingContent = CleanCloudReasoningForDisplay(reasoningText);
                _currentStreamingMessage.ThinkingHeaderText = !string.IsNullOrWhiteSpace(reasoningText) ? "View reasoning" : "Thinking";
                _currentStreamingMessage.IsThinkingInProgress = false;
                _currentStreamingMessage.IsThinkingExpanded = false;
                _currentStreamingMessage.IsStreaming = false;
                _currentStreamingMessage.PreferPlainTextRendering = false;
                _currentStreamingMessage.ModelLabel = AnsweringModelLabel();
                _currentStreamingMessage.CloudPromptTokens = usage?.PromptTokens ?? 0;
                _currentStreamingMessage.CloudCompletionTokens = usage?.CompletionTokens ?? 0;
                _currentStreamingMessage.CloudTotalTokens = usage?.TotalTokens ?? 0;

                var activeBranch = _branches.FirstOrDefault(b => b.Id == _activeBranchId);
                if (activeBranch != null)
                {
                    activeBranch.Messages.Add(new ChatMessageState
                    {
                        Id = _currentStreamingMessage.Id,
                        Role = _currentStreamingMessage.Role,
                        Content = _currentStreamingMessage.Content,
                        ThinkingContent = _currentStreamingMessage.ThinkingContent,
                        ThinkingHeaderText = _currentStreamingMessage.ThinkingHeaderText,
                        ModelLabel = _currentStreamingMessage.ModelLabel,
                        CloudPromptTokens = _currentStreamingMessage.CloudPromptTokens,
                        CloudCompletionTokens = _currentStreamingMessage.CloudCompletionTokens,
                        CloudTotalTokens = _currentStreamingMessage.CloudTotalTokens,
                        Timestamp = _currentStreamingMessage.Timestamp
                    });
                }

                ScrollChatToEnd();
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        private static string AppendGenerationStoppedLabel(string content)
        {
            string normalized = (content ?? string.Empty).TrimEnd();
            if (string.IsNullOrWhiteSpace(normalized))
                return string.Empty;

            return normalized + "\n\n<sub>Generation stopped.</sub>";
        }

        private async Task<CloudChatRequestContext> PrepareCloudChatRequestContextAsync(string userMsg, CancellationToken token)
        {
            NormalChatUiSnapshot uiSnapshot = await CaptureNormalChatUiSnapshotAsync(userMsg, isCloudMode: true);

            // Proactive web search — mirrors local-mode behavior so the web toggle and [web] marker
            // work identically in cloud mode. Cloud also has a web_search tool for reactive searches,
            // but proactive injection is needed when the user explicitly enables the toggle.
            bool capabilityWebResearch = _capabilityRegistry.ShouldUseWebResearch(userMsg);
            string webContext = await TryBuildWebContextAsync(userMsg, capabilityWebResearch, token, uiSnapshot.ChatMessages);
            string personaContext = await _personaMemoryService.GetModelContextAsync(token);
            return await Task.Run(() =>
            {
                // @ProjectCanvas asks the model to produce one complete, self-contained artifact
                // directly -- sending OpenRouter's "reasoning" flag on top of that regularly lets
                // the model spend its whole completion budget drafting the artifact inside the
                // hidden reasoning channel (onToken only fires for "content" deltas, never
                // "reasoning" ones, so IsThinkingInProgress never clears) and finish with an empty
                // visible answer. That reproduces on every OpenRouter/custom-endpoint model as a
                // static "Thinking" indicator that never renders anything. Skip the reasoning
                // request for this route so the model answers directly instead.
                bool thinkingEnabled = EffortPolicy.RequestsReasoning(_normalThinkingModeEnabled) && !ShouldRouteNormalChatToCanvas(userMsg);
                string systemPrompt = string.IsNullOrWhiteSpace(uiSnapshot.SystemPromptText) ? BuildDefaultAssistantSystemPrompt() : uiSnapshot.SystemPromptText.Trim();
                systemPrompt = AppendSystemInstruction(systemPrompt, EffortPolicy.BuildSystemInstruction());
                string cloudModelInstruction = BuildCloudModelSystemInstruction(string.Empty);
                if (!string.IsNullOrWhiteSpace(cloudModelInstruction))
                    systemPrompt += "\n\n" + cloudModelInstruction;

                string cloudWebSearchInstruction = BuildCloudWebSearchSystemInstruction(string.Empty, proactiveWebContextAttached: false);
                if (!string.IsNullOrWhiteSpace(cloudWebSearchInstruction))
                    systemPrompt += "\n\n" + cloudWebSearchInstruction;

                string cloudIdentityInstruction = BuildCloudIdentitySystemInstruction();
                if (!string.IsNullOrWhiteSpace(cloudIdentityInstruction))
                    systemPrompt += "\n\n" + cloudIdentityInstruction;

                systemPrompt = AppendSystemInstruction(systemPrompt, LocalMathLatexInstruction);
                systemPrompt = _openRouterChatService.BuildSystemPromptForModel(_selectedOpenRouterModelId, systemPrompt);

                if (!string.IsNullOrWhiteSpace(uiSnapshot.AttachedDocumentMemory))
                    systemPrompt += "\n\n" + uiSnapshot.AttachedDocumentMemory;

                // Tell the model which supplied image is which, so "the 2nd attached image"
                // lands on the same picture the user is looking at in the preview tray.
                string visionOrderNote = AttachmentReferenceResolver.BuildVisionOrderNote(
                    SelectCloudVisionAttachments(uiSnapshot.ChatDocuments).Select(doc => doc.Name));
                if (!string.IsNullOrWhiteSpace(visionOrderNote))
                    systemPrompt += "\n\n" + visionOrderNote;

                systemPrompt = AppendAttachedDocumentContextToSystemPrompt(systemPrompt, uiSnapshot.DocumentContext);

                // Dynamic per-turn directives, memory, MCP hints, and web snippets travel inside
                // TurnContextPrefix on the current user message so SystemPrompt stays cache-identical.
                var turnContext = new StringBuilder();
                static void AppendTurnBlock(StringBuilder sb, string? block)
                {
                    if (string.IsNullOrWhiteSpace(block))
                        return;
                    if (sb.Length > 0)
                        sb.AppendLine().AppendLine();
                    sb.Append(block.Trim());
                }

                // Persona notes ride in the user's turn, as data from the user (never the system
                // prompt), and only on ordinary chat turns: a canvas turn builds a deliverable.
                if (!ShouldRouteNormalChatToCanvas(userMsg))
                    AppendTurnBlock(turnContext, personaContext);
                AppendTurnBlock(turnContext, BuildAttachedCapabilityInstruction(userMsg, "Normal Chat / Cloud or Hybrid Local",
                    capableModel: true, skillToolAvailable: true));
                AppendTurnBlock(turnContext, BuildNormalChatProjectCanvasInstruction(userMsg));

                IReadOnlyList<string> mentionedMcp = ResolveMentionedMcpHandles(userMsg);
                AppendTurnBlock(turnContext, _mcpConnectorService?.BuildSystemInstruction(mentionedMcp, cloudModeActive: true));

                AppendTurnBlock(turnContext, BuildCloudCodingSystemInstruction(userMsg));

                if (!string.IsNullOrWhiteSpace(webContext))
                {
                    AppendTurnBlock(turnContext, "[CLOUD WEB EVIDENCE FOR THIS TURN]\nA proactive web evidence block is attached below. Use it as authoritative for current/source-backed claims.");
                }

                string singleTurnTail = AppendSingleTurnSystemTail(string.Empty, webContext, thinkingEnabled);
                AppendTurnBlock(turnContext, singleTurnTail);

                List<ChatMessage> historyMessages = uiSnapshot.CurrentStreamingMessageId.HasValue
                    ? uiSnapshot.ChatMessages.Where(msg => msg.Id != uiSnapshot.CurrentStreamingMessageId.Value).ToList()
                    : uiSnapshot.ChatMessages;
                List<ChatMessage> selectedHistoryMessages = SelectRelevantChatHistory(userMsg, historyMessages, uiSnapshot.ContextSize, uiSnapshot.ChatDocuments);
                List<OpenRouterMessage> conversationHistory = BuildOpenRouterConversationHistory(selectedHistoryMessages);

                // The user's standing rules from every earlier turn, including turns history
                // selection left out, so "no tables" said ten turns ago still holds.
                AppendTurnBlock(turnContext, ConstraintLedger.BuildBlock(historyMessages
                    .Where(msg => string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(msg.Content, userMsg, StringComparison.Ordinal))
                    .Select(msg => msg.Content)));

                return new CloudChatRequestContext
                {
                    SystemPrompt = systemPrompt,
                    TurnContextPrefix = turnContext.ToString(),
                    FinalUserMessage = userMsg,
                    SelectedHistoryMessages = selectedHistoryMessages,
                    ConversationHistory = conversationHistory,
                    ThinkingEnabled = thinkingEnabled,
                    ImageDataUrls = BuildCloudImageDataUrls(uiSnapshot.ChatDocuments)
                };
            }, token).ConfigureAwait(false);
        }

        private void UpdateCloudContextNotice(int usedTokens)
        {
            Border? cloudContextNoticeBorder = FindName("CloudContextNoticeBorder") as Border;
            TextBlock? cloudContextNoticeText = FindName("CloudContextNoticeText") as TextBlock;
            if (cloudContextNoticeBorder == null || cloudContextNoticeText == null)
                return;

            int contextWindow = _openRouterChatService.GetApproximateContextWindowTokens(_selectedOpenRouterModelId);
            int percentUsed = contextWindow <= 0
                ? 0
                : (int)Math.Clamp(Math.Round(usedTokens * 100d / contextWindow), 0, 100);

            if (percentUsed < CloudContextNoticeThresholdPercent)
            {
                cloudContextNoticeBorder.Visibility = Visibility.Collapsed;
                cloudContextNoticeText.Text = string.Empty;
                return;
            }

            string modelLabel = _openRouterChatService.ResolveModelLabel(_selectedOpenRouterModelId);
            string levelText;
            string foregroundColor;
            string borderColor;

            if (percentUsed >= CloudContextCriticalThresholdPercent)
            {
                levelText = "Cloud context nearly full";
                foregroundColor = "#FFB4B4";
                borderColor = "#FF3B3B";
            }
            else
            {
                levelText = "Cloud context getting full";
                foregroundColor = "#EDE8E3";
                borderColor = "#B8924A";
            }

            cloudContextNoticeText.Text = $"{levelText} · {modelLabel} is using an estimated {usedTokens:N0} of {contextWindow:N0} tokens in this chat ({percentUsed}%).";
            cloudContextNoticeText.Foreground = AppBrushCache.Get(foregroundColor);
            cloudContextNoticeBorder.BorderBrush = AppBrushCache.Get(borderColor);
            cloudContextNoticeBorder.Visibility = Visibility.Visible;
        }

        private static bool IsPythonCodingRequest(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            return PythonIntentPhrases.Any(signal => message.Contains(signal, StringComparison.OrdinalIgnoreCase));
        }

        private static string BuildCloudCodingSystemInstruction(string userMessage)
        {
            if (!IsCodingRequest(userMessage))
                return string.Empty;

            var builder = new StringBuilder();
            builder.AppendLine("[CODE QUALITY RULES] For coding tasks, return syntactically valid, directly usable code.");
            builder.AppendLine("Do not assume hidden setup, predeclared variables, or prior execution state.");
            builder.AppendLine("Never reference a variable, function, class, module, placeholder, or identifier unless it is declared, assigned, or imported in the code you output.");
            builder.AppendLine("If the user asks for code, prefer complete runnable code over pseudocode unless they explicitly ask for a partial snippet.");

            if (IsPythonCodingRequest(userMessage))
            {
                builder.AppendLine("[PYTHON RUNTIME RULES] When generating Python code, produce one self-contained Python 3 script unless the user explicitly asks for a different format.");
                builder.AppendLine("Declare every variable before first use.");
                builder.AppendLine("Include every required import.");
                builder.AppendLine("If user input is needed, read it with input() and assign it before using it.");
                builder.AppendLine("Do not use placeholder identifiers like name, x, y, data, value, args, or result unless you define them first.");
                builder.AppendLine("The script must run as-is when pasted into a standard online Python compiler or interpreter.");
                builder.AppendLine("Before finishing, verify that every identifier referenced in the script is either imported, assigned, defined as a function/class, or provided by Python builtins.");
                builder.AppendLine("Do not output example placeholders such as print(name), hello(name), user_name = name, or f'Hello {name}' unless name is explicitly assigned earlier in the script or read from input().");
                builder.AppendLine("For simple script requests, return a single complete code block and no extra prose unless the user explicitly asks for explanation.");
            }

            return builder.ToString().Trim();
        }

        private void RefreshNormalWebToggleUi()
        {
            _normalWebSearchToggleButton ??= FindName("NormalWebSearchToggleButton")
                as System.Windows.Controls.Primitives.ToggleButton;

            if (_normalWebSearchToggleButton == null)
                return;

            // Checked state carries the on/off look; dimming the whole control used to grey the
            // label out as if the button were disabled.
            _normalWebSearchToggleButton.IsChecked = _normalWebSearchEnabled;
            _normalWebSearchToggleButton.ToolTip = _normalWebSearchEnabled
                ? "Normal chat web search enabled"
                : "Normal chat web search disabled";
        }
    }
}
