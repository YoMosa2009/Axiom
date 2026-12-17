using System.Linq;
using System;
using System.Text;
using Malx_AI;
using Xunit;

namespace Malx_AI.Tests
{
    public sealed class DictationTests
    {
        [Theory]
        [InlineData("", "", "hello there", "Hello there")]
        [InlineData("Fix the login page.", "", "and add tests", "Fix the login page. And add tests")]
        [InlineData("make it", "", "blue", "make it blue")]
        [InlineData("make it ", "blue and", "bold", "make it blue and bold")]
        [InlineData("draft", "", "", "draft")]
        public void SpokenTextJoinsWhatIsAlreadyTyped(string before, string committed, string hypothesis, string expected)
        {
            Assert.Equal(expected, DictationText.Compose(before, committed, hypothesis));
        }

        [Fact]
        public void PhrasesAccumulate()
        {
            string committed = DictationText.Append("", "open the file");
            committed = DictationText.Append(committed, " then run it ");
            Assert.Equal("open the file then run it", committed);
        }

        [Fact]
        public void TheSoundsAreShortValidWavFiles()
        {
            foreach (byte[] wav in new[] { DictationSounds.Start(), DictationSounds.Stop() })
            {
                Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
                Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
                int dataBytes = BitConverter.ToInt32(wav, 40);
                double seconds = dataBytes / 2.0 / DictationSounds.SampleRate;
                Assert.InRange(seconds, 0.08, 0.4);
                // Starts and ends silent: no click.
                Assert.Equal(0, BitConverter.ToInt16(wav, 44));
                Assert.InRange(Math.Abs((int)BitConverter.ToInt16(wav, wav.Length - 2)), 0, 200);
            }
        }

        private static float[] Tone(double seconds, float amplitude)
        {
            var samples = new float[(int)(seconds * SpeechSegmenter.SampleRate)];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (float)(Math.Sin(2 * Math.PI * 220 * i / SpeechSegmenter.SampleRate) * amplitude);
            return samples;
        }

        private static float[] Silence(double seconds) => new float[(int)(seconds * SpeechSegmenter.SampleRate)];

        [Fact]
        public void APhraseEndsAfterAPauseAndKeepsTheMomentBeforeIt()
        {
            var segmenter = new SpeechSegmenter();
            segmenter.Feed(Silence(1));
            segmenter.Feed(Tone(2, 0.3f));
            Assert.True(segmenter.InSpeech);
            Assert.Null(segmenter.TakeFinished());
            segmenter.Feed(Silence(1));
            float[]? phrase = segmenter.TakeFinished();
            Assert.NotNull(phrase);
            double seconds = phrase!.Length / (double)SpeechSegmenter.SampleRate;
            Assert.InRange(seconds, 2.2, 3.2); // the speech, 300 ms before it and the pause that ended it
            Assert.Null(segmenter.TakeFinished());
        }

        [Fact]
        public void AQuietMicrophoneIsStillHeard()
        {
            // About -45 dBFS: a laptop microphone at its default level. The old fixed threshold missed it.
            var segmenter = new SpeechSegmenter();
            segmenter.Feed(Silence(1));
            segmenter.Feed(Tone(2, 0.008f));
            segmenter.Feed(Silence(1));
            Assert.NotNull(segmenter.TakeFinished());
        }

        [Fact]
        public void ASofterEndingDoesNotCutThePhrase()
        {
            var segmenter = new SpeechSegmenter();
            segmenter.Feed(Tone(1.5, 0.003f)); // room noise sets the floor
            segmenter.Feed(Tone(1, 0.03f));
            segmenter.Feed(Tone(1, 0.0065f)); // trailing quieter words, under the start level
            Assert.True(segmenter.InSpeech);
            segmenter.Feed(Silence(1));
            float[]? phrase = segmenter.TakeFinished();
            Assert.NotNull(phrase);
            Assert.True(phrase!.Length / (double)SpeechSegmenter.SampleRate >= 2.0);
            Assert.Null(segmenter.TakeFinished());
        }

        [Fact]
        public void AQuietPhraseIsLevelledAndALoudOneIsLeftAlone()
        {
            float[] quiet = SpeechTranscript.Level(Tone(1, 0.03f));
            Assert.InRange(quiet.Max(), 0.8f, 0.95f);
            float[] loud = Tone(1, 0.85f);
            Assert.Same(loud, SpeechTranscript.Level(loud));
            float[] silent = Silence(1);
            Assert.Same(silent, SpeechTranscript.Level(silent));
            float[] faint = SpeechTranscript.Level(Tone(1, 0.001f));
            Assert.InRange(faint.Max(), 0.025f, 0.031f); // at most 30 times louder
        }

        [Theory]
        [InlineData("A little girl had been asleep. A little girl had been asleep. A little girl had been asleep.", "A little girl had been asleep.")]
        [InlineData("Yes. Yes. I said yes.", "Yes. I said yes.")]
        [InlineData("the the the the the end", "the the the end")]
        [InlineData("It is very, very good.", "It is very, very good.")]
        public void RepeatedSentencesAndWordLoopsAreCollapsed(string raw, string expected)
        {
            Assert.Equal(expected, SpeechTranscript.CollapseRepeats(raw));
        }

        [Fact]
        public void QuietRoomNoiseIsNotSpeech()
        {
            var segmenter = new SpeechSegmenter();
            segmenter.Feed(Tone(3, 0.004f));
            segmenter.Feed(Silence(1));
            Assert.False(segmenter.InSpeech);
            Assert.Null(segmenter.TakeFinished());
            Assert.True(segmenter.Peak > 0);
        }

        [Fact]
        public void APreviewComesAboutOnceASecondWhileTalking()
        {
            var segmenter = new SpeechSegmenter();
            int previews = 0;
            for (int i = 0; i < 50; i++) // 3 s in 60 ms chunks
            {
                segmenter.Feed(Tone(0.06, 0.3f));
                if (segmenter.TakePreview() != null)
                    previews++;
            }
            Assert.InRange(previews, 2, 4);
        }

        [Fact]
        public void StoppingMidPhraseKeepsIt()
        {
            var segmenter = new SpeechSegmenter();
            segmenter.Feed(Tone(1.5, 0.3f));
            segmenter.Flush();
            Assert.NotNull(segmenter.TakeFinished());
        }

        [Fact]
        public void AVeryLongPhraseIsSplit()
        {
            var segmenter = new SpeechSegmenter(maxPhraseSeconds: 5);
            segmenter.Feed(Tone(12, 0.3f));
            Assert.NotNull(segmenter.TakeFinished());
            Assert.NotNull(segmenter.TakeFinished());
        }

        [Theory]
        [InlineData(" Make the page blue.", 3.0, "Make the page blue.")]
        [InlineData("[BLANK_AUDIO]", 3.0, "")]
        [InlineData(" (keyboard clicking) add tests", 3.0, "add tests")]
        [InlineData(" Thank you.", 1.2, "")]
        [InlineData(" Thank you.", 4.0, "Thank you.")]
        [InlineData(" ...", 2.0, "")]
        public void TranscriptsAreCleaned(string raw, double seconds, string expected)
        {
            Assert.Equal(expected, SpeechTranscript.Clean(raw, seconds));
        }

        [Theory]
        [InlineData("en", "en")]
        [InlineData("DE", "de")]
        [InlineData("iv", "auto")]
        [InlineData("", "auto")]
        public void TheModelListensInTheWindowsLanguage(string code, string expected)
        {
            Assert.Equal(expected, SpeechTranscript.LanguageFor(code));
        }

        [Fact]
        public void ShortClipsUseASmallerAudioWindow()
        {
            Assert.Equal(250, SpeechTranscript.AudioContextFor(SpeechSegmenter.SampleRate * 3));
            Assert.Equal(500, SpeechTranscript.AudioContextFor(SpeechSegmenter.SampleRate * 8));
            Assert.Equal(1500, SpeechTranscript.AudioContextFor(SpeechSegmenter.SampleRate * 25));
            Assert.Equal(SpeechSegmenter.SampleRate * 11 / 10, SpeechTranscript.PadForModel(new float[100]).Length);
        }

        [Fact]
        public void StartRisesAndStopFalls()
        {
            Assert.True(DictationSounds.Stop().Length > DictationSounds.Start().Length);
        }
    }
}
