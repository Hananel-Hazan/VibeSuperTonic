using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// The shape P3 settled on, held against the thing it was chosen to prevent:
/// one engine's per-utterance knobs reaching the other's implementation.
/// </summary>
public class SynthesisOptionsTests
{
    [Fact]
    public void A_backend_handed_the_other_engines_options_says_which_is_which()
    {
        var piper = new PiperOptions("en_US-lessac-medium", LengthScale: 0.5f);

        var ex = Assert.Throws<ArgumentException>(
            () => piper.Require<SupertonicOptions>("Supertonic"));

        // The message has to name both ends. A mis-route is a wiring bug in the
        // host, and "invalid cast" in a daemon log is a morning of bisecting.
        Assert.Contains("Supertonic", ex.Message);
        Assert.Contains("PiperOptions", ex.Message);
        Assert.Contains("en_US-lessac-medium", ex.Message);
    }

    [Fact]
    public void Require_returns_the_same_instance_when_it_matches()
    {
        var supertonic = new SupertonicOptions("M1", "en");
        Assert.Same(supertonic, supertonic.Require<SupertonicOptions>("Supertonic"));
    }

    [Fact]
    public void Both_engines_carry_the_voice_and_the_inter_segment_silence()
    {
        // The two fields that are genuinely shared — and the test exists so that
        // a later "this is only used by one of them" refactor has to argue with
        // something. VoiceId is what selects the engine on Linux at all.
        SynthesisOptions supertonic = new SupertonicOptions("M1", "en", SilenceSeconds: 0.25f);
        SynthesisOptions piper = new PiperOptions("en_US-lessac-medium", SilenceSeconds: 0.25f);

        Assert.Equal("M1", supertonic.VoiceId);
        Assert.Equal("en_US-lessac-medium", piper.VoiceId);
        Assert.Equal(0.25f, supertonic.SilenceSeconds);
        Assert.Equal(0.25f, piper.SilenceSeconds);
    }

    [Fact]
    public void A_voice_id_is_required_of_both()
    {
        Assert.Throws<ArgumentException>(() => new SupertonicOptions("", "en"));
        Assert.Throws<ArgumentException>(() => new PiperOptions("   "));
    }

    [Fact]
    public void Piper_defaults_are_upstreams_and_are_not_meant_to_ship()
    {
        // Recorded rather than asserted for their own sake: every voice carries
        // its own inference block and the host is expected to pass those. If
        // these ever become what a render actually uses, the voice config was
        // not read — which is a bug that sounds like a slightly different voice.
        var piper = new PiperOptions("en_US-lessac-medium");
        Assert.Equal(0.667f, piper.NoiseScale);
        Assert.Equal(0.8f, piper.NoiseW);
        Assert.Equal(1.0f, piper.LengthScale);
        Assert.Equal(0, piper.SpeakerId);
    }

    [Fact]
    public void EffectiveLanguage_and_EffectiveEngineSpeed_reflect_all_five_engines()
    {
        var st = new SupertonicOptions("M1", "fr", TotalStep: 8, Speed: 1.15f);
        Assert.Equal("fr", st.EffectiveLanguage);
        Assert.Equal(1.15f, st.EffectiveEngineSpeed, 3);

        var kk = new KokoroOptions("af_heart", "en-us", Speed: 1.25f);
        Assert.Equal("en-us", kk.EffectiveLanguage);
        Assert.Equal(1.25f, kk.EffectiveEngineSpeed, 3);

        var bt = new BlueTtsOptions("he_default", "he", TotalStep: 8, Speed: 0.9f);
        Assert.Equal("he", bt.EffectiveLanguage);
        Assert.Equal(0.9f, bt.EffectiveEngineSpeed, 3);

        var piperFast = new PiperOptions("en_US-lessac-medium", LengthScale: 0.5f);
        Assert.Null(piperFast.EffectiveLanguage);
        Assert.Equal(2.0, piperFast.EffectiveEngineSpeed, 4);

        var piperZero = new PiperOptions("en_US-lessac-medium", LengthScale: 0f);
        Assert.Equal(1.0, piperZero.EffectiveEngineSpeed, 4);
        var piperNaN = new PiperOptions("en_US-lessac-medium", LengthScale: float.NaN);
        Assert.Equal(1.0, piperNaN.EffectiveEngineSpeed, 4);

        var phonon = new PhononOptions("alba");
        Assert.Null(phonon.EffectiveLanguage);
        Assert.Equal(1.0, phonon.EffectiveEngineSpeed, 4);
    }

    [Fact]
    public async Task SpeechSession_uses_EffectiveLanguage_for_BlueTts_pronunciations_and_EffectiveEngineSpeed_for_streaming_Piper()
    {
        // 1. BlueTtsOptions("he_default", Language: "he") triggers language-scoped ("he") pronunciation rule
        //    even when SpeechSessionOptions.Language is null.
        var rule = new PronunciationRule
        {
            Match = "shalom",
            Replace = "peace",
            Enabled = true,
            WholeWord = true,
            CaseSensitive = false,
            Language = "he",
        };
        var pcfg = new PronunciationsConfig
        {
            Enabled = true,
            Rules = { rule },
        };
        var synth = new FakeSynthesizer(44100);
        var sink = new FakeSink(44100);
        var opts = new SpeechSessionOptions(
            Language: null,
            Pronunciations: pcfg,
            CompiledPronunciations: [PronunciationsConfig.Compile(rule)],
            PrimeMs: 0);
        using (var session = new SpeechSession(synth, sink, opts))
        {
            Assert.True(session.Speak("shalom world", new BlueTtsOptions("he_default", Language: "he")));
            await session.Completion;
        }
        Assert.Contains(synth.Rendered, t => t.Contains("peace", StringComparison.Ordinal));

        // 2. Streaming PiperOptions(LengthScale: 0.5f) propagates EffectiveEngineSpeed = 2.0 into StreamingBoundaryPlanner
        //    (yielding more words on the first 1.0 s block than LengthScale: 1.0f).
        string text = string.Join(" ", Enumerable.Range(1, 25).Select(i => $"word{i:D2}"));
        async Task<int> WordsAfterBlock0(float lengthScale)
        {
            var streamSynth = new TwoBlockStreamingSynth(22050);
            var streamSink = new FakeSink(22050) { BufferFrames = 441, BlockAfterFrames = 22050 };
            int wordsBeforeBlock1 = 0;
            using var session = new SpeechSession(
                streamSynth, streamSink, new SpeechSessionOptions(PrimeMs: 0, LeadChunkChars: 200, MaxChunkChars: 200));
            session.Emitted += ev =>
            {
                if (ev.Kind == SessionEventKind.WordBoundary)
                    Interlocked.Increment(ref wordsBeforeBlock1);
            };
            Assert.True(session.Speak(text, new PiperOptions("en_US-lessac-medium", LengthScale: lengthScale)));
            Assert.True(streamSink.Blocked.Wait(TimeSpan.FromSeconds(5)));
            int count = Volatile.Read(ref wordsBeforeBlock1);
            session.Stop();
            await session.Completion;
            return count;
        }

        int words1x = await WordsAfterBlock0(1.0f);
        int words2x = await WordsAfterBlock0(0.5f);
        Assert.True(words2x > words1x, $"Expected 2x Piper LengthScale=0.5f to advance more words ({words2x}) than 1x ({words1x}).");
    }

    private sealed class TwoBlockStreamingSynth(int rate) : IStreamingSynthesizer
    {
        public int SampleRate => rate;
        public bool CanStream(SynthesisOptions options) => true;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => new short[rate];

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new StreamingAudioBlock(new short[rate], rate, IsFinal: false);
            await Task.Yield();
            yield return new StreamingAudioBlock(new short[rate * 10], rate, IsFinal: true);
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
