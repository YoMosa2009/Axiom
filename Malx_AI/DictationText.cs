using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Malx_AI
{
    /// <summary>
    /// What the composer shows while the user speaks: the text that was there before, the
    /// phrases already recognised, and the phrase still being heard. Pure: no WPF, no audio.
    /// </summary>
    public static class DictationText
    {
        public static string Compose(string? before, string? committed, string? hypothesis)
        {
            string head = before ?? string.Empty;
            string spoken = Join(committed, hypothesis);
            if (spoken.Length == 0)
                return head;
            if (StartsSentence(head))
                spoken = char.ToUpperInvariant(spoken[0]) + spoken[1..];
            if (head.Length == 0)
                return spoken;
            return char.IsWhiteSpace(head[^1]) ? head + spoken : head + " " + spoken;
        }

        /// <summary>Adds a recognised phrase to what was already recognised.</summary>
        public static string Append(string? committed, string? phrase) => Join(committed, phrase);

        private static string Join(string? first, string? second)
        {
            string a = (first ?? string.Empty).Trim();
            string b = (second ?? string.Empty).Trim();
            if (a.Length == 0) return b;
            if (b.Length == 0) return a;
            return a + " " + b;
        }

        private static bool StartsSentence(string head)
        {
            string trimmed = head.TrimEnd();
            return trimmed.Length == 0 || trimmed[^1] is '.' or '!' or '?' or '\n';
        }
    }

    /// <summary>
    /// Splits microphone audio (16 kHz mono floats) into spoken phrases for the built-in speech
    /// model: a phrase starts after about 90 ms of voice (keeping 300 ms from before it, so the
    /// first syllable is not cut) and ends after a pause. While someone is talking it also hands
    /// out a copy of the phrase so far, for the live preview. Pure: no audio device, no model.
    /// </summary>
    public sealed class SpeechSegmenter
    {
        public const int SampleRate = 16000;
        private const int FrameSamples = SampleRate * 30 / 1000;
        private const int PreRollFrames = 10;
        private const int StartFrames = 3;
        // About -52 dBFS. A fixed 0.012 (-38 dBFS) missed a quiet laptop microphone entirely and
        // cut phrases mid-sentence when the voice dropped; the noise floor does the real work.
        private const float MinimumThreshold = 0.0025f;
        // Once someone is talking, a softer level still counts as speech, so trailing syllables
        // and quiet words in the middle of a sentence do not end the phrase.
        private const float HoldRatio = 0.55f;

        private readonly int _endSilenceFrames;
        private readonly int _partialFrames;
        private readonly int _maxSamples;
        private readonly List<float> _phrase = new();
        private readonly Queue<float[]> _preRoll = new();
        private readonly Queue<float[]> _finished = new();
        private readonly float[] _frame = new float[FrameSamples];
        private int _frameFill;
        private float _noiseFloor = 0.004f;
        private bool _inSpeech;
        private int _voicedRun;
        private int _silentFrames;
        private int _framesSincePreview;

        public SpeechSegmenter(int endSilenceMs = 750, int previewEveryMs = 900, int maxPhraseSeconds = 25)
        {
            _endSilenceFrames = Math.Max(1, endSilenceMs / 30);
            _partialFrames = Math.Max(1, previewEveryMs / 30);
            _maxSamples = maxPhraseSeconds * SampleRate;
        }

        public bool InSpeech => _inSpeech;

        /// <summary>Loudest sample seen so far: zero means the microphone delivers silence (often blocked by Windows privacy settings).</summary>
        public float Peak { get; private set; }

        public void Feed(ReadOnlySpan<float> samples)
        {
            foreach (float sample in samples)
            {
                float magnitude = Math.Abs(sample);
                if (magnitude > Peak)
                    Peak = magnitude;
                _frame[_frameFill++] = sample;
                if (_frameFill == FrameSamples)
                {
                    _frameFill = 0;
                    OnFrame((float[])_frame.Clone());
                }
            }
        }

        private void OnFrame(float[] frame)
        {
            double sum = 0;
            foreach (float sample in frame)
                sum += sample * sample;
            float rms = (float)Math.Sqrt(sum / frame.Length);
            float threshold = Math.Max(MinimumThreshold, _noiseFloor * 3);
            bool voiced = rms > (_inSpeech ? threshold * HoldRatio : threshold);

            if (!_inSpeech)
            {
                _preRoll.Enqueue(frame);
                if (_preRoll.Count > PreRollFrames)
                    _preRoll.Dequeue();
                if (voiced)
                {
                    _voicedRun++;
                }
                else
                {
                    _voicedRun = 0;
                    _noiseFloor = _noiseFloor * 0.95f + rms * 0.05f;
                }
                if (_voicedRun >= StartFrames)
                {
                    _inSpeech = true;
                    foreach (float[] earlier in _preRoll)
                        _phrase.AddRange(earlier);
                    _preRoll.Clear();
                    _silentFrames = 0;
                    _framesSincePreview = 0;
                }
                return;
            }

            _phrase.AddRange(frame);
            _framesSincePreview++;
            _silentFrames = voiced ? 0 : _silentFrames + 1;
            if (_silentFrames >= _endSilenceFrames || _phrase.Count >= _maxSamples)
                EndPhrase();
        }

        private void EndPhrase()
        {
            if (_phrase.Count > 0)
                _finished.Enqueue(_phrase.ToArray());
            _phrase.Clear();
            _inSpeech = false;
            _voicedRun = 0;
            _silentFrames = 0;
        }

        /// <summary>The next phrase that has ended, or null.</summary>
        public float[]? TakeFinished() => _finished.Count > 0 ? _finished.Dequeue() : null;

        /// <summary>The phrase so far, at most once per preview interval while someone is talking.</summary>
        public float[]? TakePreview()
        {
            if (!_inSpeech || _framesSincePreview < _partialFrames || _phrase.Count < SampleRate * 8 / 10)
                return null;
            _framesSincePreview = 0;
            return _phrase.ToArray();
        }

        /// <summary>Listening stopped: the phrase in progress, if any, ends now.</summary>
        public void Flush()
        {
            if (_inSpeech)
                EndPhrase();
            _preRoll.Clear();
        }
    }

    /// <summary>Cleans what the speech model returns and picks its language. Pure.</summary>
    public static class SpeechTranscript
    {
        // Languages the Whisper models know, by two-letter code.
        private static readonly HashSet<string> WhisperLanguages = new(StringComparer.OrdinalIgnoreCase)
        {
            "en","zh","de","es","ru","ko","fr","ja","pt","tr","pl","ca","nl","ar","sv","it","id","hi","fi","vi","he","uk","el",
            "ms","cs","ro","da","hu","ta","no","th","ur","hr","bg","lt","la","mi","ml","cy","sk","te","fa","lv","bn","sr","az",
            "sl","kn","et","mk","br","eu","is","hy","ne","mn","bs","kk","sq","sw","gl","mr","pa","si","km","sn","yo","so","af",
            "oc","ka","be","tg","sd","gu","am","yi","lo","uz","fo","ht","ps","tk","nn","mt","sa","lb","my","bo","tl","mg","as",
            "tt","haw","ln","ha","ba","jw","su","yue"
        };

        // What the model tends to "hear" in breath or room noise on a short clip.
        private static readonly HashSet<string> NoiseHallucinations = new(StringComparer.OrdinalIgnoreCase)
        {
            "you", "thank you", "thanks", "thank you for watching", "thanks for watching", "bye", "okay", "so", "uh", "um", "hmm"
        };

        /// <summary>The Windows display language when the model knows it, else automatic detection.</summary>
        public static string LanguageFor(string? twoLetterCode)
            => !string.IsNullOrWhiteSpace(twoLetterCode) && WhisperLanguages.Contains(twoLetterCode) ? twoLetterCode.ToLowerInvariant() : "auto";

        /// <summary>Drops sound annotations ("[BLANK_AUDIO]", "(music)") and noise the model mistook for words on a short clip.</summary>
        public static string Clean(string? text, double seconds)
        {
            string cleaned = Regex.Replace(text ?? string.Empty, @"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|♪", " ");
            cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
            if (!cleaned.Any(char.IsLetterOrDigit))
                return string.Empty;
            string bare = cleaned.Trim().TrimEnd('.', '!', '?', ',').Trim();
            if (seconds < 2.0 && NoiseHallucinations.Contains(bare))
                return string.Empty;
            return CollapseRepeats(cleaned);
        }

        /// <summary>
        /// Whisper sometimes loops: the same sentence two or three times over, or one word again and
        /// again, most often on quiet or noisy audio (seen in Axiom's speech test). A sentence that
        /// repeats the one before it is dropped, and a word said more than three times in a row is
        /// kept three times.
        /// </summary>
        public static string CollapseRepeats(string text)
        {
            var sentences = Regex.Matches(text, @"[^.!?]+[.!?]*").Select(m => m.Value.Trim()).Where(v => v.Length > 0).ToList();
            var kept = new List<string>();
            string previous = string.Empty;
            foreach (string sentence in sentences)
            {
                string key = Regex.Replace(sentence.ToLowerInvariant(), @"[^\p{L}\p{N} ]", "").Trim();
                if (key.Length > 0 && key == previous)
                    continue;
                kept.Add(sentence);
                previous = key;
            }
            string joined = string.Join(" ", kept);
            return Regex.Replace(joined, @"\b(\w+)(?:[\s,]+\1\b){3,}", "$1 $1 $1", RegexOptions.IgnoreCase);
        }

        /// <summary>
        /// How much of Whisper's 30-second window to run for a clip. The encoder's cost follows this
        /// size, so a 3-second phrase in a 5-second window runs several times faster than in the full
        /// one. Buckets (5, 10, 15, 30 s) let the app keep one processor per size.
        /// </summary>
        public static int AudioContextFor(int sampleCount)
        {
            double seconds = sampleCount / (double)SpeechSegmenter.SampleRate + 0.5;
            int bucket = seconds <= 5 ? 5 : seconds <= 10 ? 10 : seconds <= 15 ? 15 : 30;
            return bucket * 50;
        }

        /// <summary>A phrase ready for the model: its volume levelled, then padded to the minimum length.</summary>
        public static float[] ForModel(float[] samples) => PadForModel(Level(samples));

        /// <summary>
        /// Raises a quiet phrase to a normal level (loudest part near 0.9, at most 30 times louder).
        /// A laptop microphone often records speech near -40 dBFS, and Whisper transcribes that much
        /// worse than the same words at a normal level. The loudest 0.1% of samples are ignored, so
        /// one click does not set the level.
        /// </summary>
        public static float[] Level(float[] samples)
        {
            if (samples.Length == 0)
                return samples;
            var magnitudes = new float[samples.Length];
            for (int i = 0; i < samples.Length; i++)
                magnitudes[i] = Math.Abs(samples[i]);
            Array.Sort(magnitudes);
            float peak = magnitudes[Math.Max(0, (int)(magnitudes.Length * 0.999) - 1)];
            if (peak <= 0.0001f)
                return samples;
            float gain = Math.Min(30f, 0.9f / peak);
            if (gain is > 0.9f and < 1.2f)
                return samples;
            var levelled = new float[samples.Length];
            for (int i = 0; i < samples.Length; i++)
                levelled[i] = Math.Clamp(samples[i] * gain, -1f, 1f);
            return levelled;
        }

        /// <summary>The model needs at least a second of audio: pads a shorter clip with silence.</summary>
        public static float[] PadForModel(float[] samples)
        {
            int minimum = SpeechSegmenter.SampleRate * 11 / 10;
            if (samples.Length >= minimum)
                return samples;
            var padded = new float[minimum];
            Array.Copy(samples, padded, samples.Length);
            return padded;
        }
    }

    /// <summary>
    /// The microphone button's two sounds, synthesised so no audio files ship: a short, clean
    /// rising "buup" when listening starts and three quick falling notes when it stops.
    /// Pure: returns 16-bit mono WAV bytes.
    /// </summary>
    public static class DictationSounds
    {
        public const int SampleRate = 44100;

        /// <param name="StartHz">Pitch at the start of the note.</param>
        /// <param name="EndHz">Pitch at the end (a glide when it differs).</param>
        /// <param name="Milliseconds">Note length.</param>
        /// <param name="GapMilliseconds">Silence after the note.</param>
        public readonly record struct Note(double StartHz, double EndHz, int Milliseconds, int GapMilliseconds, double Volume = 0.32);

        /// <summary>Listening starts: one soft note that lifts slightly, with a quiet octave below to ground it.</summary>
        public static byte[] Start() => Wav(new[] { new Note(740, 830, 125, 0) });

        /// <summary>Listening stops: three short notes stepping down.</summary>
        public static byte[] Stop() => Wav(new[]
        {
            new Note(830, 800, 58, 26),
            new Note(660, 640, 58, 26),
            new Note(523, 505, 80, 0),
        });

        public static byte[] Wav(IEnumerable<Note> notes)
        {
            var samples = new List<short>();
            foreach (Note note in notes)
            {
                int count = SampleRate * note.Milliseconds / 1000;
                double phase = 0, low = 0;
                for (int i = 0; i < count; i++)
                {
                    double t = (double)i / count;
                    double hz = note.StartHz + (note.EndHz - note.StartHz) * t;
                    phase += 2 * Math.PI * hz / SampleRate;
                    low += Math.PI * hz / SampleRate;
                    // 5 ms rise, then a smooth fall: no click at either end.
                    double attack = Math.Min(1.0, i / (SampleRate * 0.005));
                    double release = Math.Pow(1 - t, 1.6);
                    double value = (Math.Sin(phase) * 0.82 + Math.Sin(low) * 0.18) * attack * release * note.Volume;
                    samples.Add((short)Math.Round(Math.Clamp(value, -1, 1) * short.MaxValue));
                }
                int gap = SampleRate * note.GapMilliseconds / 1000;
                for (int i = 0; i < gap; i++)
                    samples.Add(0);
            }

            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
            int dataBytes = samples.Count * 2;
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + dataBytes);
            writer.Write(Encoding.ASCII.GetBytes("WAVE"));
            writer.Write(Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(SampleRate);
            writer.Write(SampleRate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(dataBytes);
            foreach (short sample in samples)
                writer.Write(sample);
            writer.Flush();
            return stream.ToArray();
        }
    }
}
