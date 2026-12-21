using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Malx_AI
{
    public partial class WorkplaceView
    {
        /// <summary>
        /// A Workplace cloud run uses exactly one model, so when that model's provider is failing
        /// right now the user hears it before the run rather than after its first failed step.
        /// The run still goes ahead: an outage can hit only some requests (images, say).
        /// </summary>
        private async Task WarnIfWorkplaceCloudModelIsDownAsync()
        {
            if (!_isCloudModeEnabled || _isHybridLocalCouncilSelected)
                return;
            OpenRouterModelHealth health = await _openRouterChatService.GetModelHealthAsync(GetEffectiveCouncilModelId());
            if (health.IsDown)
                AppendVisibleNotice($"{WorkplaceCloudRoleDisplayName} may not answer: {health.Describe()}. Trying anyway; if it fails, try again later or choose another model.");
        }

        /// <summary>
        /// A screenshot as the model receives it: JPEG at quality 85 (as Computer Use already
        /// sends), which keeps on-screen text legible at a fraction of the PNG's size.
        /// </summary>
        private static (byte[] Bytes, string Mime) EncodeScreenshotForModel(byte[] png)
        {
            using var input = new System.IO.MemoryStream(png);
            var decoder = new System.Windows.Media.Imaging.PngBitmapDecoder(input,
                System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 85 };
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(decoder.Frames[0]));
            using var output = new System.IO.MemoryStream();
            encoder.Save(output);
            return (output.ToArray(), "image/jpeg");
        }

        /// <summary>Opens a model's screenshot up close; a marked-up copy is attached to the message being written.</summary>
        private void OpenScreenshotViewer(string source)
        {
            ScreenshotViewerWindow? viewer = ScreenshotViewerWindow.TryCreate(source, Window.GetWindow(this));
            if (viewer == null)
            {
                AppendVisibleNotice("That screenshot is no longer available.");
                return;
            }
            viewer.SaveFolder = System.IO.Path.Combine(AppDataPaths.ChatHistory, "PastedAttachments");
            viewer.Attach = path =>
            {
                _recentlyAttachedWorkplaceDocuments.Add(System.IO.Path.GetFileName(path));
                ProcessFilesAsync([path]);
                LogActivity($"Marked-up screenshot attached: {System.IO.Path.GetFileName(path)}");
                QueryInput.Focus();
            };
            viewer.Show();
        }

        private void ViewedScreenshot_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement { Tag: string source } && !string.IsNullOrWhiteSpace(source))
            {
                e.Handled = true;
                OpenScreenshotViewer(source);
            }
        }

        /// <summary>Marks free cloud models that are down or failing often in the model list.</summary>
        private async void WorkplaceCloudModelCombo_DropDownOpened(object? sender, EventArgs e)
        {
            foreach (ComboBoxItem item in WorkplaceCloudModelCombo.Items.OfType<ComboBoxItem>().ToList())
            {
                if (item.Tag is not string alias || string.IsNullOrWhiteSpace(alias))
                    continue;
                OpenRouterModelHealth health = await _openRouterChatService.GetModelHealthAsync(alias);
                ModelHealthMarks.Apply(item, health);
            }
        }
    }
}
