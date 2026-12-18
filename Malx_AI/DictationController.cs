using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Media;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls.Primitives;
using NAudio.Wave;
using Whisper.net;

namespace Malx_AI
{
    /// <summary>
    /// The composer's microphone button: while it is on, Axiom's own speech model (Whisper,
    /// shipped with the app and running on this PC) turns what the user says into text in the
    /// prompt box, live. No Windows speech settings, download or online service are involved.
    /// One controller per composer (Chat and Workplace). The text that was in the box stays;
    /// spoken phrases are added after it.
    /// </summary>
    public sealed class DictationController
    {
        private readonly ToggleButton _button;
        private readonly Func<string> _getText;
        private readonly Action<string> _setText;
        private readonly Action<string> _showProblem;
        private LocalSpeechEngine? _engine;
        private CancellationTokenSource? _starting;
        private string _before = string.Empty;
        private string _committed = string.Empty;
        private string _lastWritten = string.Empty;
        private bool _syncingButton;
        private readonly int _endSilenceMs;
        private volatile bool _muted;

        // Kept alive for the app's lifetime: a SoundPlayer collected mid-play frees the buffer it plays from.
        private static readonly Lazy<SoundPlayer> StartSound = new(() => Load(DictationSounds.Start()));
        private static readonly Lazy<SoundPlayer> StopSound = new(() => Load(DictationSounds.Stop()));

        /// <param name="endSilenceMs">The pause that ends a phrase. Longer suits voice conversation, where a phrase is sent as it ends.</param>
        public DictationController(ToggleButton button, Func<string> getText, Action<string> setText, Action<string> showProblem, int endSilenceMs = 750)
        {
            _endSilenceMs = endSilenceMs;
            _button = button;
            _getText = getText;
            _setText = setText;
            _showProblem = showProblem;
            _button.Checked += async (_, _) => { if (!_syncingButton) await StartAsync(); };
            _button.Unchecked += async (_, _) => { if (!_syncingButton) await StopAsync(playSound: true); };
        }

        public bool IsListening => _engine != null || _starting != null;

        /// <summary>
        /// When set, each finished phrase is handed over here (and the box cleared) instead of
        /// being added to the box: voice conversation rather than dictation.
        /// </summary>
        public Action<string>? PhraseSubmitted { get; set; }

        /// <summary>Ignores the microphone while true, so Axiom's own spoken replies are not transcribed. Any thread.</summary>
        public bool Muted
        {
            get => _muted;
            set
            {
                _muted = value;
                if (_engine is { } engine)
                    engine.Muted = value;
            }
        }

        /// <summary>Stops listening without a sound and writes the last phrase into the box (used when the prompt is sent).</summary>
        public Task StopQuietlyAsync() => IsListening ? StopAsync(playSound: false) : Task.CompletedTask;

        private async Task StartAsync()
        {
            Play(StartSound.Value);
            _before = _getText();
            _committed = string.Empty;
            _lastWritten = _before;
            var starting = new CancellationTokenSource();
            _starting = starting;
            try
            {
                if (!LocalSpeechEngine.ModelReady)
                    throw new DictationException("Axiom's speech model is missing from this installation. Install the latest Axiom update to restore it.");

                SetStatus("Starting");
                LocalSpeechEngine engine = await LocalSpeechEngine.StartAsync(_endSilenceMs,
                    preview => OnUi(() => Show(preview)),
                    phrase => OnUi(() => Commit(phrase)),
                    problem => OnUi(async () =>
                    {
                        if (!IsListening)
                            return;
                        await StopAsync(playSound: true);
                        _showProblem(problem);
                    }));
                if (starting.IsCancellationRequested)
                {
                    await engine.StopAsync();
                    return;
                }
                engine.Muted = _muted;
                _engine = engine;
                SetStatus(null);
            }
            catch (OperationCanceledException) when (starting.IsCancellationRequested)
            {
                SetStatus(null);
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogErrorAsync("Dictation.Start", ex);
                Fail(Describe(ex));
            }
            finally
            {
                if (_starting == starting)
                    _starting = null;
                starting.Dispose();
            }
        }

        private async Task StopAsync(bool playSound)
        {
            _starting?.Cancel();
            LocalSpeechEngine? engine = _engine;
            _engine = null;
            if (playSound)
                Play(StopSound.Value);
            SetButton(false);
            if (engine == null)
            {
                SetStatus(null);
                return;
            }

            SetStatus("…");
            try
            {
                string rest = await engine.StopAsync();
                if (rest.Length > 0)
                    Commit(rest);
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogErrorAsync("Dictation.Stop", ex);
            }
            finally
            {
                Show(string.Empty);
                SetStatus(null);
            }
        }

        private void Commit(string phrase)
        {
            if (PhraseSubmitted != null)
            {
                _before = string.Empty;
                _committed = string.Empty;
                _lastWritten = string.Empty;
                _setText(string.Empty);
                PhraseSubmitted(phrase);
                return;
            }
            AdoptUserEdits();
            _committed = DictationText.Append(_committed, phrase);
            Show(string.Empty);
        }

        /// <summary>The user typed while dictating: their text becomes the new starting point.</summary>
        private void AdoptUserEdits()
        {
            string current = _getText();
            if (!string.Equals(current, _lastWritten, StringComparison.Ordinal))
            {
                _before = current;
                _committed = string.Empty;
            }
        }

        private void Show(string hypothesis)
        {
            AdoptUserEdits();
            string text = DictationText.Compose(_before, _committed, hypothesis);
            if (string.Equals(text, _lastWritten, StringComparison.Ordinal))
                return;
            _lastWritten = text;
            _setText(text);
        }

        private void Fail(string message)
        {
            _engine = null;
            SetButton(false);
            SetStatus(null);
            Play(StopSound.Value);
            _showProblem(message);
        }

        /// <summary>A few words inside the button (download progress, starting); null shows the listening dots.</summary>
        private void SetStatus(string? status) => _button.Content = status;

        private void SetButton(bool on)
        {
            _syncingButton = true;
            try { _button.IsChecked = on; }
            finally { _syncingButton = false; }
        }

        private void OnUi(Action action) => _button.Dispatcher.BeginInvoke(action);

        private static SoundPlayer Load(byte[] wav)
        {
            var player = new SoundPlayer(new MemoryStream(wav, writable: false));
            player.Load();
            return player;
        }

        private static void Play(SoundPlayer player)
        {
            try
            {
                player.Play();
            }
            catch (Exception ex)
            {
                _ = BackendLogService.LogErrorAsync("Dictation.Sound", ex);
            }
        }

        internal static string Describe(Exception ex) => ex switch
        {
            DictationException d => d.Message,
            NAudio.MmException mm =>
                $"The microphone could not be opened ({mm.Result}). Check that one is plugged in and that Windows allows desktop apps to use it (Settings › Privacy & security › Microphone).",
            DllNotFoundException or BadImageFormatException or EntryPointNotFoundException =>
                "The built-in speech engine could not load on this PC: " + ex.Message,
            _ => "Voice typing could not start: " + ex.Message
        };
    }

    /// <summary>A problem worth showing as-is.</summary>
    internal sealed class DictationException(string message) : Exception(message);

    /// <summary>
    /// Microphone capture (16 kHz mono) feeding Whisper through <see cref="SpeechSegmenter"/>: each
    /// phrase is transcribed when the speaker pauses, and the phrase in progress is re-transcribed
    /// about once a second for the live preview. Runs entirely on this PC.
    /// </summary>
    internal sealed class LocalSpeechEngine
    {
        private const string ModelFile = "ggml-base-q5_1.bin";

        private const long ModelBytes = 59707625;

        // The accurate model: about a third fewer wrong words than base on quiet or noisy
        // microphones (Axiom's speech test, 2026-12-16), but three times the work, so it only
        // finishes sentences on a PC that measures fast enough (see CalibrateAsync).
        private const string AccurateModelFile = "ggml-small-q5_1.bin";
        private const long AccurateModelBytes = 190085487;

        // A 30-second window through the small model's encoder, the fixed cost of every finished
        // sentence. Under this, a sentence is final about two seconds after you stop speaking.
        private const int AccurateBudgetMs = 2000;

        /// <summary>
        /// Whisper base (multilingual, 5-bit quantised, about 60 MB): fast enough on a CPU for live
        /// preview. Ships next to the app (Malx_AI.csproj, IncludeSpeechModel), checked at build time.
        /// </summary>
        internal static string ModelPath => Path.Combine(AppContext.BaseDirectory, "Assets", "SpeechModels", ModelFile);

        internal static string AccurateModelPath => Path.Combine(AppContext.BaseDirectory, "Assets", "SpeechModels", AccurateModelFile);

        private static WhisperFactory? _accurateFactory;
        // Null until this PC has been measured (once per app run): true when the small model is fast enough.
        private static bool? s_useAccurate;
        private static Task? s_calibration;

        private static readonly SemaphoreSlim FactoryGate = new(1, 1);
        private static WhisperFactory? _sharedFactory;

        private readonly object _gate = new();
        private readonly SpeechSegmenter _segmenter;

        /// <summary>Drops microphone audio while true (Axiom is speaking).</summary>
        public volatile bool Muted;
        private readonly CancellationTokenSource _stop = new();
        private readonly WhisperFactory _factory;
        private readonly string _language;
        // One processor per audio-window size (see SpeechTranscript.AudioContextFor); only the worker uses them.
        private readonly Dictionary<int, WhisperProcessor> _processors = new();
        private WhisperProcessor? _accurateProcessor;
        private readonly Action<string> _onPreview;
        private readonly Action<string> _onPhrase;
        private readonly Action<string> _onProblem;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private WaveInEvent? _wave;
        private Task? _worker;
        private bool _silenceChecked;

        private LocalSpeechEngine(int endSilenceMs, WhisperFactory factory, string language, Action<string> onPreview, Action<string> onPhrase, Action<string> onProblem)
        {
            _segmenter = new SpeechSegmenter(endSilenceMs);
            _factory = factory;
            _language = language;
            _onPreview = onPreview;
            _onPhrase = onPhrase;
            _onProblem = onProblem;
        }

        public static bool ModelReady
        {
            get
            {
                try
                {
                    var file = new FileInfo(ModelPath);
                    return file.Exists && file.Length == ModelBytes;
                }
                catch
                {
                    return false;
                }
            }
        }

        public static async Task<LocalSpeechEngine> StartAsync(int endSilenceMs, Action<string> onPreview, Action<string> onPhrase, Action<string> onProblem)
        {
            if (WaveInEvent.DeviceCount == 0)
                throw new DictationException("No microphone found. Plug one in and try again.");

            WhisperFactory factory = await GetFactoryAsync();
            string language = SpeechTranscript.LanguageFor(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
            var engine = new LocalSpeechEngine(endSilenceMs, factory, language, onPreview, onPhrase, onProblem);
            try
            {
                engine.ProcessorFor(SpeechTranscript.AudioContextFor(0));
                engine.Begin();
            }
            catch
            {
                await engine.DisposeProcessorsAsync();
                throw;
            }
            _ = BackendLogService.LogEventAsync("Dictation", $"listening, language:{language}, runtime:{Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary}, accurate:{(s_useAccurate is { } use ? use.ToString() : "measuring")}");
            s_calibration ??= Task.Run(() => CalibrateAsync(language));
            return engine;
        }

        private static async Task<WhisperFactory> GetFactoryAsync()
        {
            await FactoryGate.WaitAsync();
            try
            {
                return _sharedFactory ??= await Task.Run(() => WhisperFactory.FromPath(ModelPath));
            }
            finally
            {
                FactoryGate.Release();
            }
        }

        private void Begin()
        {
            _wave = new WaveInEvent
            {
                WaveFormat = new WaveFormat(SpeechSegmenter.SampleRate, 16, 1),
                BufferMilliseconds = 60,
                NumberOfBuffers = 4
            };
            _wave.DataAvailable += (_, e) =>
            {
                if (Muted)
                    return;
                var samples = new float[e.BytesRecorded / 2];
                for (int i = 0; i < samples.Length; i++)
                    samples[i] = BitConverter.ToInt16(e.Buffer, i * 2) / 32768f;
                lock (_gate)
                    _segmenter.Feed(samples);
            };
            _wave.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null && !_stop.IsCancellationRequested)
                    _onProblem("The microphone stopped: " + e.Exception.Message);
            };
            _wave.StartRecording();
            _worker = Task.Run(WorkAsync);
        }

        private async Task WorkAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    float[]? finished;
                    float[]? preview = null;
                    lock (_gate)
                    {
                        finished = _segmenter.TakeFinished();
                        if (finished == null)
                            preview = _segmenter.TakePreview();
                    }

                    if (finished != null)
                    {
                        string text = await TranscribeAsync(finished, final: true);
                        if (text.Length > 0)
                            _onPhrase(text);
                        else
                            _onPreview(string.Empty);
                        continue;
                    }

                    if (preview != null)
                    {
                        _onPreview(await TranscribeAsync(preview));
                        continue;
                    }

                    if (!_silenceChecked && _clock.Elapsed > TimeSpan.FromSeconds(3))
                    {
                        _silenceChecked = true;
                        float peak;
                        lock (_gate)
                            peak = _segmenter.Peak;
                        if (peak == 0 && !Muted)
                        {
                            _onProblem("Axiom hears only silence from the microphone. Windows may be blocking it for desktop apps: allow it in Settings › Privacy & security › Microphone.");
                            return;
                        }
                    }

                    await Task.Delay(60, _stop.Token);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _ = BackendLogService.LogErrorAsync("Dictation.Transcribe", ex);
                    _onProblem("Voice typing stopped: " + ex.Message);
                    return;
                }
            }
        }

        /// <summary>
        /// Measures once per app run whether this PC can finish sentences with the accurate model:
        /// a warm-up, then one timed pass of a short clip through the full 30-second window. Runs
        /// in the background; until it is done, and on a PC that is too slow, base does everything.
        /// The graphics card is used when Whisper's Vulkan runtime loads, else the CPU.
        /// </summary>
        private static async Task CalibrateAsync(string language)
        {
            try
            {
                var file = new FileInfo(AccurateModelPath);
                if (!file.Exists || file.Length != AccurateModelBytes)
                {
                    s_useAccurate = false;
                    return;
                }
                WhisperFactory factory = WhisperFactory.FromPath(AccurateModelPath);
                long elapsed;
                await using (WhisperProcessor probe = BuildAccurate(factory, language))
                {
                    float[] clip = SpeechTranscript.PadForModel(new float[SpeechSegmenter.SampleRate]);
                    await foreach (SegmentData _ in probe.ProcessAsync(clip)) { }
                    var timer = Stopwatch.StartNew();
                    await foreach (SegmentData _ in probe.ProcessAsync(clip)) { }
                    elapsed = timer.ElapsedMilliseconds;
                }
                bool fast = elapsed <= AccurateBudgetMs;
                if (fast)
                    _accurateFactory = factory;
                else
                    factory.Dispose();
                s_useAccurate = fast;
                _ = BackendLogService.LogEventAsync("Dictation", $"accurate model {(fast ? "on" : "off")}: {elapsed} ms per sentence window (budget {AccurateBudgetMs} ms), runtime:{Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary}");
            }
            catch (Exception ex)
            {
                s_useAccurate = false;
                _ = BackendLogService.LogErrorAsync("Dictation.Calibrate", ex);
            }
        }

        private static WhisperProcessor BuildAccurate(WhisperFactory factory, string language)
            => factory.CreateBuilder()
                .WithLanguage(language)
                .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8))
                .WithNoSpeechThreshold(0.6f)
                .WithNoContext()
                .Build();

        private WhisperProcessor ProcessorFor(int audioContext)
        {
            if (!_processors.TryGetValue(audioContext, out WhisperProcessor? processor))
            {
                processor = _factory.CreateBuilder()
                    .WithLanguage(_language)
                    .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8))
                    .WithNoSpeechThreshold(0.6f)
                    .WithNoContext()
                    .WithAudioContextSize(audioContext)
                    .Build();
                _processors[audioContext] = processor;
            }
            return processor;
        }

        private async Task DisposeProcessorsAsync()
        {
            foreach (WhisperProcessor processor in _processors.Values)
                await processor.DisposeAsync();
            _processors.Clear();
            if (_accurateProcessor != null)
            {
                await _accurateProcessor.DisposeAsync();
                _accurateProcessor = null;
            }
        }

        private async Task<string> TranscribeAsync(float[] samples, bool final = false)
        {
            var timer = Stopwatch.StartNew();
            var text = new StringBuilder();
            float[] padded = SpeechTranscript.ForModel(samples);
            // The live preview always uses base, so it stays instant; a finished sentence uses the
            // accurate model with its full audio window when this PC measured fast enough.
            WhisperProcessor processor;
            if (final && s_useAccurate == true && _accurateFactory != null)
                processor = _accurateProcessor ??= BuildAccurate(_accurateFactory, _language);
            else
                processor = ProcessorFor(SpeechTranscript.AudioContextFor(padded.Length));
            await foreach (SegmentData segment in processor.ProcessAsync(padded))
                text.Append(segment.Text);
            double seconds = samples.Length / (double)SpeechSegmenter.SampleRate;
            if (timer.ElapsedMilliseconds > 2500)
                _ = BackendLogService.LogEventAsync("Dictation", $"slow transcription: {seconds:F1}s of audio took {timer.ElapsedMilliseconds} ms");
            return SpeechTranscript.Clean(text.ToString(), seconds);
        }

        /// <summary>Stops the microphone and returns the words of the phrase that was still being spoken.</summary>
        public async Task<string> StopAsync()
        {
            try { _wave?.StopRecording(); } catch { }
            _stop.Cancel();
            if (_worker != null)
            {
                try { await _worker; } catch { }
            }

            var rest = new StringBuilder();
            try
            {
                while (true)
                {
                    float[]? phrase;
                    lock (_gate)
                    {
                        _segmenter.Flush();
                        phrase = _segmenter.TakeFinished();
                    }
                    if (phrase == null)
                        break;
                    string text = await TranscribeAsync(phrase, final: true);
                    if (text.Length > 0)
                        rest.Append(rest.Length > 0 ? " " : string.Empty).Append(text);
                }
            }
            finally
            {
                _wave?.Dispose();
                await DisposeProcessorsAsync();
            }
            return rest.ToString();
        }
    }
}
