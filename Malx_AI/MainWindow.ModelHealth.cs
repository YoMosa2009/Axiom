using System.Threading.Tasks;
using System.Windows.Controls;

namespace Malx_AI
{
    public partial class MainWindow
    {
        /// <summary>Marks cloud models that are down or failing often in the Normal Chat model menu.</summary>
        private async Task RefreshCloudModelHealthMarksAsync()
        {
            (Button Button, string ModelId)[] entries =
            [
                (Edios15ModelButton, OpenRouterChatService.Edios15ModelId),
                (Hepha25CoderModelButton, OpenRouterChatService.Hepha25CoderModelId),
                (DeepSeekV4F1017ModelButton, OpenRouterChatService.DeepSeekV4F1017ModelId),
            ];
            foreach ((Button button, string modelId) in entries)
            {
                OpenRouterModelHealth health = await _openRouterChatService.GetModelHealthAsync(modelId);
                ModelHealthMarks.Apply(button, health);
            }
        }
    }

    /// <summary>Adds "· down" or "· unstable" to a model's name and the reason to its tooltip.</summary>
    internal static class ModelHealthMarks
    {
        private sealed record Original(object? Content, object? ToolTip);

        public static void Apply(ContentControl control, OpenRouterModelHealth health)
        {
            if (control.GetValue(OriginalProperty) is not Original original)
            {
                original = new Original(control.Content, control.ToolTip);
                control.SetValue(OriginalProperty, original);
            }

            if (!health.IsDown && !health.IsDegraded)
            {
                control.Content = original.Content;
                control.ToolTip = original.ToolTip;
                return;
            }

            control.Content = $"{original.Content} · {(health.IsDown ? "down" : "unstable")}";
            control.ToolTip = $"{original.ToolTip}\n{(health.IsDown ? "Not answering right now" : "Failing often right now")}: {health.Describe()}.";
        }

        private static readonly System.Windows.DependencyProperty OriginalProperty =
            System.Windows.DependencyProperty.RegisterAttached("ModelHealthOriginal", typeof(object), typeof(ModelHealthMarks));
    }
}
