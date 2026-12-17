using System;
using System.Linq;
using System.Speech.Synthesis;
using System.Threading.Tasks;

namespace Malx_AI.ComputerUse
{
    /// <summary>
    /// Reads Computer Use's replies aloud in voice mode with the Windows voices built into every
    /// install (SAPI, offline; no settings or downloads). The microphone is muted while it speaks
    /// so Axiom never transcribes itself.
    /// </summary>
    internal static class SpokenReplies
    {
        private static readonly object Gate = new();
        private static SpeechSynthesizer? _synth;
        private static Action<bool>? _setMuted;
        private static Prompt? _current;

        public static void Speak(string text, Action<bool> setMuted)
        {
            string speakable = ComputerUseVoiceText.Speakable(text);
            if (speakable.Length == 0)
                return;
            try
            {
                lock (Gate)
                {
                    SpeechSynthesizer synth = _synth ??= Create();
                    synth.SpeakAsyncCancelAll();
                    _setMuted = setMuted;
                    setMuted(true);
                    _current = synth.SpeakAsync(speakable);
                }
            }
            catch (Exception ex)
            {
                setMuted(false);
                _ = BackendLogService.LogErrorAsync("ComputerUse.Speak", ex);
            }
        }

        public static void Cancel()
        {
            lock (Gate)
            {
                try { _synth?.SpeakAsyncCancelAll(); } catch { }
            }
        }

        private static SpeechSynthesizer Create()
        {
            var synth = new SpeechSynthesizer { Rate = 1, Volume = 90 };
            try
            {
                // A natural voice when one is installed; otherwise the system default stays.
                InstalledVoice? preferred = synth.GetInstalledVoices()
                    .Where(v => v.Enabled)
                    .OrderByDescending(v => v.VoiceInfo.Name.Contains("Natural", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(v => v.VoiceInfo.Culture.TwoLetterISOLanguageName == System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)
                    .FirstOrDefault();
                if (preferred != null)
                    synth.SelectVoice(preferred.VoiceInfo.Name);
            }
            catch
            {
            }
            synth.SetOutputToDefaultAudioDevice();
            synth.SpeakCompleted += (_, e) =>
            {
                // A reply cut off by a newer one must not unmute the microphone mid-sentence.
                if (!ReferenceEquals(e.Prompt, _current))
                    return;
                Action<bool>? unmute = _setMuted;
                // The room echoes for a moment after the voice stops.
                _ = Task.Delay(350).ContinueWith(_ => unmute?.Invoke(false), TaskScheduler.Default);
            };
            return synth;
        }
    }
}
