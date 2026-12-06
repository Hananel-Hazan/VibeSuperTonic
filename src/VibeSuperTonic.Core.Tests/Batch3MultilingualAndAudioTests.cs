using System.Text.Json;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Batch 3 regression suite covering Track 3A (#97 ScriptDetector &amp; multi-run session),
/// Track 3B (#99 per-language pronunciations), and Track 3C (#84 pitch shifting,
/// chunk-0 leading silence trimming, and CLI render flags).
/// </summary>
public sealed class Batch3MultilingualAndAudioTests
{
    // --------------------------------------------------------- 3A: ScriptDetector (#97)

    [Fact]
    public void ScriptDetector_splits_mixed_English_Russian_Hebrew_into_three_contiguous_runs()
    {
        const string text = "Hello world! Привет мир! שלום עולם!";
        var runs = ScriptDetector.Split(text);

        Assert.Equal(3, runs.Count);

        Assert.Equal(ScriptDetector.Latn, runs[0].Script);
        Assert.Equal("en", ScriptDetector.ResolveLanguage(
            runs[0].Script, "en", scriptLanguages: null, text.Substring(runs[0].Start, runs[0].Length)));

        Assert.Equal(ScriptDetector.Cyrl, runs[1].Script);
        Assert.Equal("ru", ScriptDetector.ResolveLanguage(
            runs[1].Script, "en", scriptLanguages: null, text.Substring(runs[1].Start, runs[1].Length)));

        Assert.Equal(ScriptDetector.Hebr, runs[2].Script);
        Assert.Equal("he", ScriptDetector.ResolveLanguage(
            runs[2].Script, "en", scriptLanguages: null, text.Substring(runs[2].Start, runs[2].Length)));

        // Runs partition the entire string without gaps or overlaps.
        Assert.Equal(0, runs[0].Start);
        Assert.Equal(runs[0].Start + runs[0].Length, runs[1].Start);
        Assert.Equal(runs[1].Start + runs[1].Length, runs[2].Start);
        Assert.Equal(text.Length, runs[2].Start + runs[2].Length);
    }

    [Fact]
    public void ScriptDetector_distinguishes_Ukrainian_Cyrillic_and_honors_ScriptLanguages_overrides()
    {
        const string ukText = "Привіт світе, їжак і єнот!";
        var runs = ScriptDetector.Split(ukText);
        var single = Assert.Single(runs);
        Assert.Equal(ScriptDetector.Cyrl, single.Script);

        // Distinctive Ukrainian letters auto-resolve to "uk" when unconfigured.
        Assert.Equal("uk", ScriptDetector.ResolveLanguage(single.Script, "en", scriptLanguages: null, ukText));

        // Explicit ScriptLanguages["Cyrl"] override wins.
        var overrides = new Dictionary<string, string> { ["Cyrl"] = "bg", ["Hani"] = "ja" };
        Assert.Equal("bg", ScriptDetector.ResolveLanguage(single.Script, "en", overrides, ukText));

        // Kanji + Kana inside one sentence coalesce into Kana -> "ja".
        const string jaMixed = "私は日本語を話します。";
        var jaRun = Assert.Single(ScriptDetector.Split(jaMixed));
        Assert.Equal(ScriptDetector.Kana, jaRun.Script);
        Assert.Equal("ja", ScriptDetector.ResolveLanguage(jaRun.Script, "en", scriptLanguages: null, jaMixed));

        // Pure Han defaults to "zh" and flips to "ja" under ScriptLanguages["Hani"] = "ja".
        const string pureHan = "中文语音合成";
        var hanRun = Assert.Single(ScriptDetector.Split(pureHan));
        Assert.Equal(ScriptDetector.Hani, hanRun.Script);
        Assert.Equal("zh", ScriptDetector.ResolveLanguage(hanRun.Script, "en", scriptLanguages: null, pureHan));
        Assert.Equal("ja", ScriptDetector.ResolveLanguage(hanRun.Script, "en", overrides, pureHan));
    }

    [Fact]
    public void ScriptDetector_never_splits_surrogate_pairs_and_matches_language_voices_by_subtag()
    {
        // U+1F600 (😀) and U+20000 (𠀀, CJK Extension B) are supplementary surrogate pairs.
        const string text = "Hi 😀 𠀀𠀁!";
        var runs = ScriptDetector.Split(text);
        Assert.Equal(2, runs.Count);
        foreach (var run in runs)
        {
            string slice = text.Substring(run.Start, run.Length);
            Assert.False(char.IsLowSurrogate(slice[0]));
            Assert.False(char.IsHighSurrogate(slice[^1]));
        }

        var map = new Dictionary<string, string>
        {
            ["de"] = "piper:de_DE-thorsten-high",
            ["pt-br"] = "piper:pt_BR-faber-medium",
        };
        Assert.Equal("piper:de_DE-thorsten-high", ScriptDetector.LookupLanguageVoice(map, "de_AT"));
        Assert.Equal("piper:pt_BR-faber-medium", ScriptDetector.LookupLanguageVoice(map, "pt_BR"));
        Assert.Null(ScriptDetector.LookupLanguageVoice(map, "fr"));
    }

    // --------------------------------------------------- 3B: Per-Language Pronunciations (#99)

    [Fact]
    public void Pronunciations_filter_by_language_while_universal_rules_fire_everywhere()
    {
        var cfg = new PronunciationsConfig
        {
            Enabled = true,
            Rules =
            [
                new PronunciationRule { Match = "Dr.", Replace = "Doctor", WholeWord = false, Language = null },
                new PronunciationRule { Match = "kg", Replace = "kilograms", WholeWord = true, Language = "en" },
                new PronunciationRule { Match = "kg", Replace = "Kilogramm", WholeWord = true, Language = "de" },
            ],
        };
        var compiled = cfg.Rules.Select(PronunciationsConfig.Compile).ToList();

        Assert.Equal("Doctor 5 kilograms", cfg.Apply("Dr. 5 kg", compiled, "en-US", out _));
        Assert.Equal("Doctor 5 Kilogramm", cfg.Apply("Dr. 5 kg", compiled, "de_DE", out _));
        Assert.Equal("Doctor 5 kg", cfg.Apply("Dr. 5 kg", compiled, "fr", out _));
    }

    [Fact]
    public void Legacy_pronunciations_json_loads_cleanly_and_preserves_unknown_extension_keys()
    {
        const string legacyJson = """
            {
              "Enabled": true,
              "Rules": [
                {
                  "Enabled": true,
                  "Match": "API",
                  "Replace": "A P I",
                  "WholeWord": true,
                  "CaseSensitive": true,
                  "Notes": "legacy rule without Language",
                  "FutureRuleField": "keep-me"
                }
              ]
            }
            """;

        var cfg = JsonSerializer.Deserialize<PronunciationsConfig>(legacyJson)!;
        var rule = Assert.Single(cfg.Rules);
        Assert.Null(rule.Language);
        Assert.True(PronunciationRule.MatchesLanguage(rule.Language, "en"));
        Assert.True(PronunciationRule.MatchesLanguage(rule.Language, "ru"));
        Assert.NotNull(rule.Extra);
        Assert.True(rule.Extra!.ContainsKey("FutureRuleField"));

        string roundTripped = JsonSerializer.Serialize(cfg);
        Assert.Contains("\"FutureRuleField\":\"keep-me\"", roundTripped);
        Assert.DoesNotContain("\"Language\"", roundTripped);
    }

    // --------------------------------------------------- 3C: Audio Parity & Multi-Run Session (#84)

    private sealed class ToneSynth(int sampleRate = 24000, int leadZeroMs = 0) : ISynthesizer
    {
        public int SampleRate => sampleRate;
        public List<(string Text, SynthesisOptions Options)> Calls { get; } = [];

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            Calls.Add((text, options));
            int leadSamples = sampleRate * leadZeroMs / 1000;
            int bodySamples = sampleRate / 2; // 500 ms pitched tone
            var pcm = new short[leadSamples + bodySamples];
            for (int i = 0; i < bodySamples; i++)
            {
                double t = (double)i / sampleRate;
                pcm[leadSamples + i] = (short)(Math.Sin(2.0 * Math.PI * 220.0 * t) * 12000);
            }
            return pcm;
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class CapturingSink(int sampleRate = 24000) : IAudioSink
    {
        public int SampleRate => sampleRate;
        public long WrittenFrames => Samples.Count;
        public long LatencyUsec => 0;
        public bool IsAlive => true;
        public List<short> Samples { get; } = [];
        public void Write(ReadOnlySpan<short> pcm) => Samples.AddRange(pcm.ToArray());
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    [Fact]
    public async Task SpeechSession_PitchSemitones_preserves_duration_and_word_boundary_alignment()
    {
        const string text = "One two three four.";

        static async Task<(int SampleCount, List<(int Offset, int Length)> Boundaries)> RunAtPitchAsync(float semitones)
        {
            var synth = new ToneSynth(sampleRate: 24000);
            var sink = new CapturingSink(sampleRate: 24000);
            var boundaries = new List<(int, int)>();
            using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(
                PrimeMs: 10,
                PitchSemitones: semitones));
            session.Emitted += e =>
            {
                if (e.Kind == SessionEventKind.WordBoundary && e.SourceOffset is { } off && e.SourceLength is { } len)
                    boundaries.Add((off, len));
            };
            Assert.True(session.Speak(text, new SupertonicOptions("M1", "en", TotalStep: 6, Speed: 1.0f)));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            return (sink.Samples.Count, boundaries);
        }

        var unshifted = await RunAtPitchAsync(0f);
        var raised = await RunAtPitchAsync(3.5f);
        var lowered = await RunAtPitchAsync(-3.5f);

        Assert.Equal(unshifted.Boundaries, raised.Boundaries);
        Assert.Equal(unshifted.Boundaries, lowered.Boundaries);
        Assert.InRange(raised.SampleCount, (int)(unshifted.SampleCount * 0.98), (int)(unshifted.SampleCount * 1.02));
        Assert.InRange(lowered.SampleCount, (int)(unshifted.SampleCount * 0.98), (int)(unshifted.SampleCount * 1.02));
    }

    [Fact]
    public async Task SpeechSession_TrimLeadingSilence_trims_chunk0_lead_silence_without_clipping_speech()
    {
        const int rate = 24000;
        var synthOff = new ToneSynth(sampleRate: rate, leadZeroMs: 400);
        var sinkOff = new CapturingSink(sampleRate: rate);
        using (var sessionOff = new SpeechSession(synthOff, sinkOff, new SpeechSessionOptions(
            PrimeMs: 10, TrimChunkEdges: true, TrimLeadingSilence: false)))
        {
            Assert.True(sessionOff.Speak("Hello.", new SupertonicOptions("M1", "en")));
            await sessionOff.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }

        var synthOn = new ToneSynth(sampleRate: rate, leadZeroMs: 400);
        var sinkOn = new CapturingSink(sampleRate: rate);
        using (var sessionOn = new SpeechSession(synthOn, sinkOn, new SpeechSessionOptions(
            PrimeMs: 10, TrimChunkEdges: true, TrimLeadingSilence: true)))
        {
            Assert.True(sessionOn.Speak("Hello.", new SupertonicOptions("M1", "en")));
            await sessionOn.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }

        int toneSamples = rate / 2;
        int expectedLeadSamples = rate * EdgeSilence.LeadKeepMs / 1000;
        Assert.True(sinkOn.Samples.Count < sinkOff.Samples.Count - (rate * 40 / 1000));
        Assert.InRange(sinkOn.Samples.Count, toneSamples + expectedLeadSamples - 48, toneSamples + expectedLeadSamples + 48);
        Assert.Contains(sinkOn.Samples, s => Math.Abs((int)s) > 10000);
    }

    [Fact]
    public async Task SpeechSession_multi_run_PlanRuns_dispatches_per_run_voices_and_maps_whole_text_word_offsets()
    {
        const string text = "5 kg. 5 kg.";
        var rules = new PronunciationsConfig
        {
            Enabled = true,
            Rules =
            [
                new PronunciationRule { Match = "kg", Replace = "kilograms", Language = "en" },
                new PronunciationRule { Match = "kg", Replace = "Kilogramm", Language = "de" },
            ],
        };
        var compiled = rules.Rules.Select(PronunciationsConfig.Compile).ToList();

        var synth = new ToneSynth(sampleRate: 24000);
        var sink = new CapturingSink(sampleRate: 24000);
        var boundaries = new List<(int Offset, int Length)>();

        var opts = new SpeechSessionOptions(
            PrimeMs: 10,
            Pronunciations: rules,
            CompiledPronunciations: compiled,
            PlanRuns: slice =>
            [
                new SpeechUtteranceRun(0, 6, new SupertonicOptions("M1", "en"), Language: "en"),
                new SpeechUtteranceRun(6, slice.Length - 6, new SupertonicOptions("F2", "de"), Language: "de", SampleRate: 22050),
            ]);

        using var session = new SpeechSession(synth, sink, opts);
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.WordBoundary && e.SourceOffset is { } off && e.SourceLength is { } len)
                boundaries.Add((off, len));
        };
        Assert.True(session.Speak(text, new SupertonicOptions("M1", "en")));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, synth.Calls.Count);
        Assert.Contains("kilograms", synth.Calls[0].Text);
        Assert.Equal("M1", Assert.IsType<SupertonicOptions>(synth.Calls[0].Options).VoiceId);
        Assert.Contains("Kilogramm", synth.Calls[1].Text);
        Assert.Equal("F2", Assert.IsType<SupertonicOptions>(synth.Calls[1].Options).VoiceId);

        Assert.Contains(boundaries, b => b.Offset == 6 && text.Substring(b.Offset, b.Length) == "5");
        Assert.Contains(boundaries, b => b.Offset == 8 && text.Substring(b.Offset, b.Length).StartsWith("kg", StringComparison.Ordinal));
    }

    [Fact]
    public void CtlArgs_parses_render_pitch_and_trim_leading_silence_and_rejects_invalid_combinations()
    {
        var ok = CtlArgs.Parse(["render", "--out", "a.wav", "--pitch", "-40", "--trim-leading-silence", "Hi"]);
        Assert.Null(ok.Error);
        Assert.Equal(-40, ok.Pitch);
        Assert.True(ok.TrimLeadingSilence);

        var explicitOff = CtlArgs.Parse(["render", "--out", "a.wav", "--no-trim-leading-silence", "Hi"]);
        Assert.Null(explicitOff.Error);
        Assert.False(explicitOff.TrimLeadingSilence);

        var nonNumeric = CtlArgs.Parse(["render", "--out", "a.wav", "--pitch", "high", "Hi"]);
        Assert.NotNull(nonNumeric.Error);

        var wrongVerb = CtlArgs.Parse(["speak", "--pitch", "20", "Hi"]);
        Assert.NotNull(wrongVerb.Error);

        // Extreme SpeechD pitch values clamp cleanly rather than failing neural playback.
        Assert.Equal(6.0, SpeechRate.SpeechdPitchSemitones(9999), 3);
        Assert.Equal(-6.0, SpeechRate.SpeechdPitchSemitones(-9999), 3);
        Assert.Equal(0.0, SpeechRate.SpeechdPitchSemitones(0), 3);
        Assert.Equal(99, SpeechRate.SpeechdEspeakPitch(9999));
    }
}
