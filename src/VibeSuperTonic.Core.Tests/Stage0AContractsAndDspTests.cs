using System.Text.Json.Nodes;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Stage 0A verification suite covering multi-engine identity &amp; contracts,
/// SIMD DSP speedups, 4-tap Catmull-Rom resampling, WordTiming remapping,
/// StreamingChunkPostProcessor, Hebrew/RTL word boundaries &amp; localized cleanup,
/// WordPiece &amp; Unigram tokenizers, SpeechNumberNormalizer, and capability-driven
/// settings/picker routing.
/// </summary>
[Collection(EngineCapabilitiesRegistryCollection.Name)]
public sealed class Stage0AContractsAndDspTests
{
    // =========================================================================
    // 1. Identity, Options, PiperVoiceConfig & ISynthesizer Contracts
    // =========================================================================

    [Theory]
    [InlineData("kokoro:af_heart", VoiceEngine.Kokoro, "af_heart", "kokoro:af_heart")]
    [InlineData("KOKORO:bf_emma", VoiceEngine.Kokoro, "bf_emma", "kokoro:bf_emma")]
    [InlineData("phonon:en_001", VoiceEngine.Phonon, "en_001", "phonon:en_001")]
    [InlineData("bluetts:he_shaul", VoiceEngine.BlueTts, "he_shaul", "bluetts:he_shaul")]
    [InlineData("BlueTTS: en_narrator ", VoiceEngine.BlueTts, "en_narrator", "bluetts:en_narrator")]
    public void VoiceId_parses_and_round_trips_all_five_engines(
        string input, VoiceEngine expectedEngine, string expectedBare, string expectedCanonical)
    {
        var parsed = VoiceId.Parse(input);
        Assert.Equal(expectedEngine, parsed.Engine);
        Assert.Equal(expectedBare, parsed.Bare);
        Assert.True(parsed.IsQualified);
        Assert.Equal(expectedCanonical, parsed.ToString());
        Assert.Equal(parsed, VoiceId.Parse(parsed.ToString()));
    }

    [Theory]
    [InlineData("kokoro:")]
    [InlineData("phonon:   ")]
    [InlineData("bluetts:")]
    public void VoiceId_empty_rest_after_new_prefixes_stays_unspecified(string input)
    {
        var parsed = VoiceId.Parse(input);
        Assert.Equal(VoiceEngine.Unspecified, parsed.Engine);
        Assert.Equal(input.Trim(), parsed.Bare);
    }

    [Fact]
    public void VoiceId_qualification_distinguishes_unqualified_ids_from_all_five_engine_prefixes()
    {
        Assert.False(VoiceId.Parse("M1").IsQualified);
        Assert.Equal(VoiceEngine.Unspecified, VoiceId.Parse("M1").Engine);
        Assert.Equal(VoiceEngine.Piper, VoiceId.Parse("piper:en_US-lessac-high").Engine);
        Assert.Equal(VoiceEngine.Supertonic, VoiceId.Parse("supertonic:M1").Engine);
        Assert.Equal(VoiceEngine.Kokoro, VoiceId.Parse("kokoro:af_heart").Engine);
        Assert.Equal(VoiceEngine.Phonon, VoiceId.Parse("phonon:en_001").Engine);
        Assert.Equal(VoiceEngine.BlueTts, VoiceId.Parse("bluetts:he_shaul").Engine);
    }

    [Fact]
    public void New_synthesis_options_enforce_type_safety_and_carry_engine_fields()
    {
        var kokoro = new KokoroOptions("af_heart", Language: "en-gb", Speed: 1.2f, SilenceSeconds: 0.2f);
        var phonon = new PhononOptions("en_001", Temperature: 0f, TopK: 1, MaxFrames: 300, EosThreshold: 4.0f, Seed: 42);
        var bluetts = new BlueTtsOptions("shaul", Language: "he", TotalStep: 12, Speed: 1.1f, CfgScale: 1.4f, AllowInlineCodeSwitch: true);

        Assert.Same(kokoro, kokoro.Require<KokoroOptions>("Kokoro"));
        Assert.Same(phonon, phonon.Require<PhononOptions>("Phonon"));
        Assert.Same(bluetts, bluetts.Require<BlueTtsOptions>("BlueTTS"));
        Assert.True(bluetts.AllowInlineCodeSwitch);
        Assert.Equal(42, phonon.Seed);

        var ex = Assert.Throws<ArgumentException>(() => kokoro.Require<BlueTtsOptions>("BlueTTS"));
        Assert.Contains("BlueTTS", ex.Message);
        Assert.Contains("KokoroOptions", ex.Message);

        Assert.Throws<ArgumentException>(() => new KokoroOptions(""));
        Assert.Throws<ArgumentException>(() => new PhononOptions("   "));
        Assert.Throws<ArgumentException>(() => new BlueTtsOptions(""));
    }

    [Fact]
    public void PiperVoiceConfig_accepts_phonikud_without_espeak_voice_and_still_rejects_text()
    {
        const string phonikudJson = """
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "phoneme_type": "phonikud",
              "language": { "code": "he_IL" },
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2], "a": [10] },
              "num_speakers": 1
            }
            """;

        var cfg = PiperVoiceConfig.Parse(phonikudJson, "he_IL-shaul-phonikud.onnx.json");
        Assert.Equal(PiperVoiceConfig.PhonikudPhonemeType, cfg.PhonemeType);
        Assert.True(cfg.IsPhonikud);
        Assert.Equal("", cfg.EspeakVoice);
        Assert.Equal("he_IL", cfg.LanguageCode);
        Assert.Equal(22050, cfg.SampleRate);

        string enumRepr = phonikudJson.Replace("\"phonikud\"", "\"PhonemeType.PHONIKUD\"");
        Assert.True(PiperVoiceConfig.Parse(enumRepr).IsPhonikud);

        string bad = phonikudJson.Replace("\"phonikud\"", "\"text\"");
        Assert.Throws<InvalidDataException>(() => PiperVoiceConfig.Parse(bad));
    }

    [Fact]
    public async Task ISynthesizer_SynthesizeDetailed_default_and_IStreamingSynthesizer_contract_work()
    {
        ISynthesizer basic = new FakeSynthesizer(24000) { Produce = _ => [10, 20, 30] };
        var detailed = basic.SynthesizeDetailed("hi", new KokoroOptions("af_heart"));
        Assert.Equal([10, 20, 30], detailed.Pcm);
        Assert.Equal(24000, detailed.SampleRate);
        Assert.Null(detailed.WordTimings);

        IStreamingSynthesizer streamer = new StubStreamingSynth();
        Assert.True(streamer.CanStream(new PhononOptions("en_001")));
        Assert.False(streamer.CanStream(new KokoroOptions("af_heart")));

        var blocks = new List<StreamingAudioBlock>();
        await foreach (var b in streamer.SynthesizeStreamAsync("hello", new PhononOptions("en_001")))
            blocks.Add(b);
        Assert.Equal(2, blocks.Count);
        Assert.False(blocks[0].IsFinal);
        Assert.True(blocks[1].IsFinal);
    }

    private sealed class StubStreamingSynth : IStreamingSynthesizer
    {
        public int SampleRate => 24000;
        public bool CanStream(SynthesisOptions options) => options is PhononOptions;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => [1, 2];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new StreamingAudioBlock([1, 2], 24000, IsFinal: false);
            yield return new StreamingAudioBlock([3, 4], 24000, IsFinal: true);
        }
    }

    // =========================================================================
    // 2. SIMD DSP Parity (FloatToPcm16, NormalizeFloatToPcm16, ApplyGain, EdgeSilence)
    // =========================================================================

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(1023)]
    public void FloatToPcm16_SIMD_matches_scalar_bit_for_bit_including_non_finite(int length)
    {
        var rng = new Random(12345 + length);
        var input = new float[length];
        for (int i = 0; i < length; i++)
            input[i] = (float)(rng.NextDouble() * 3.0 - 1.5);

        if (length >= 5)
        {
            input[0] = float.NaN;
            input[1] = float.PositiveInfinity;
            input[2] = float.NegativeInfinity;
            input[3] = -0.0f;
            input[4] = 1.0f;
        }
        if (length >= 6) input[5] = -1.0f;

        short[] actual = AudioBuffer.FloatToPcm16(input);
        Assert.Equal(length, actual.Length);

        for (int i = 0; i < length; i++)
        {
            float s = input[i];
            if (!float.IsFinite(s)) s = 0f;
            else if (s > 1f) s = 1f;
            else if (s < -1f) s = -1f;
            short expected = (short)(s * 32767f);
            Assert.Equal(expected, actual[i]);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(513)]
    public void NormalizeFloatToPcm16_SIMD_matches_scalar_reference(int length)
    {
        var rng = new Random(777 + length);
        var input = new float[length];
        for (int i = 0; i < length; i++)
            input[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.4);

        if (length >= 4)
        {
            input[0] = float.NaN;
            input[1] = float.PositiveInfinity;
            input[2] = float.NegativeInfinity;
        }

        short[] actual = AudioBuffer.NormalizeFloatToPcm16(input);

        float peak = 0f;
        for (int i = 0; i < length; i++)
            if (float.IsFinite(input[i]) && Math.Abs(input[i]) > peak) peak = Math.Abs(input[i]);
        float gain = peak < 1e-8f ? 0f : 1f / peak;

        for (int i = 0; i < length; i++)
        {
            short expected = float.IsFinite(input[i])
                ? (short)Math.Clamp(input[i] * gain * 32767f, -32767f, 32767f)
                : (short)0;
            Assert.Equal(expected, actual[i]);
        }
    }

    [Fact]
    public void NormalizeFloatToPcm16_returns_zeros_for_sub_threshold_audio()
    {
        float[] tiny = [1e-10f, -1e-10f, float.NaN, 0f];
        short[] pcm = AudioBuffer.NormalizeFloatToPcm16(tiny);
        Assert.All(pcm, s => Assert.Equal((short)0, s));
    }

    [Theory]
    [InlineData(0, 2.0f)]
    [InlineData(1, 2.5f)]
    [InlineData(15, 0.5f)]
    [InlineData(16, 3.0f)]
    [InlineData(17, 1.75f)]
    [InlineData(1025, 0.35f)]
    [InlineData(64, 0.0f)]
    public void ApplyGain_SIMD_saturates_and_matches_scalar_across_lengths(int length, float scale)
    {
        var rng = new Random(999 + length);
        var actual = new short[length];
        var expected = new short[length];
        for (int i = 0; i < length; i++)
        {
            short s = (short)rng.Next(short.MinValue, short.MaxValue + 1);
            actual[i] = s;
            expected[i] = s;
        }

        SpeechRate.ApplyGain(actual, scale);

        for (int i = 0; i < length; i++)
        {
            float v = expected[i] * scale;
            short exp = v >= short.MaxValue ? short.MaxValue
                : v <= short.MinValue ? short.MinValue
                : (short)(int)v;
            Assert.Equal(exp, actual[i]);
        }
    }

    [Fact]
    public void EdgeSilence_SIMD_Quiet_does_not_overflow_at_full_scale_and_TrimWithInfo_reports_exact_offsets()
    {
        // Full-scale -32768 repeated: (-32768)^2 = 2^30; summing >1 in int32 would overflow!
        var fullScale = new short[441];
        Array.Fill(fullScale, short.MinValue);
        Assert.False(EdgeSilence.IsQuiet(fullScale));

        // Exact silence + speech + silence buffer at 24 kHz
        const int rate = 24000;
        var buf = MakeSilenceToneSilence(rate, leadMs: 400, toneMs: 500, trailMs: 600);
        var (start, len) = EdgeSilence.FindBounds(buf, rate, keepLeadMs: 25, keepTrailMs: 150);
        var (trimmed, lead, trimmedLen) = EdgeSilence.TrimWithInfo(buf, rate, keepLeadMs: 25, keepTrailMs: 150);

        Assert.Equal(start, lead);
        Assert.Equal(len, trimmedLen);
        Assert.Equal(trimmedLen, trimmed.Length);
        Assert.Equal((400 - 25) * rate / 1000, lead);
        Assert.Equal((25 + 500 + 150) * rate / 1000, trimmedLen);

        // No-trim fast path returns original array reference with 0 trimmed lead
        var (same, zeroLead, fullLen) = EdgeSilence.TrimWithInfo(buf, rate, -1, -1);
        Assert.Same(buf, same);
        Assert.Equal(0, zeroLead);
        Assert.Equal(buf.Length, fullLen);
    }

    // =========================================================================
    // 3. 4-Tap Catmull-Rom Cubic Resampling Quality
    // =========================================================================

    [Fact]
    public void CatmullRom_24k_to_44k1_vastly_outperforms_linear_interpolation_on_SNR()
    {
        const int fromRate = 24000;
        const int toRate = 44100;
        const double amp = 20000.0;

        static (double CatmullSnr, double LinearSnr) MeasureSnr(double freq)
        {
            var src = new short[fromRate / 2]; // 0.5 s
            for (int i = 0; i < src.Length; i++)
                src[i] = (short)Math.Round(amp * Math.Sin(2.0 * Math.PI * freq * i / fromRate));

            short[] cubic = PitchShift.ResampleToRate(src, fromRate, toRate);

            // 2-tap linear reference for direct comparison
            double factor = (double)fromRate / toRate;
            int n = cubic.Length;
            int last = src.Length - 1;
            var linear = new short[n];
            for (int i = 0; i < n; i++)
            {
                double pos = i * factor;
                int j = pos >= last ? last : (int)pos;
                double frac = pos >= last ? 0.0 : pos - j;
                int a = src[j];
                int b = src[Math.Min(j + 1, last)];
                linear[i] = (short)Math.Clamp((int)Math.Round(a + (b - a) * frac), short.MinValue, short.MaxValue);
            }

            double sigPow = 0, cubicErr = 0, linErr = 0;
            int margin = 16;
            for (int i = margin; i < n - margin; i++)
            {
                double ideal = amp * Math.Sin(2.0 * Math.PI * freq * i / toRate);
                sigPow += ideal * ideal;
                cubicErr += (cubic[i] - ideal) * (cubic[i] - ideal);
                linErr += (linear[i] - ideal) * (linear[i] - ideal);
            }

            return (
                10.0 * Math.Log10(sigPow / Math.Max(cubicErr, 1e-12)),
                10.0 * Math.Log10(sigPow / Math.Max(linErr, 1e-12)));
        }

        // At 1 kHz: Catmull-Rom > 65 dB SNR (vs ~41 dB linear)
        var (snr1k, lin1k) = MeasureSnr(1000.0);
        Assert.True(snr1k > 65.0, $"Expected 1 kHz Catmull-Rom SNR > 65 dB, got {snr1k:F2} dB");
        Assert.True(snr1k - lin1k > 20.0, $"Expected >= 20 dB gain over linear at 1 kHz (cubic={snr1k:F2}, linear={lin1k:F2})");

        // At 4 kHz (6 samples/cycle): Catmull-Rom > 32 dB SNR and >= 12 dB better than linear (~20.2 dB)
        var (snr4k, lin4k) = MeasureSnr(4000.0);
        Assert.True(snr4k > 32.0, $"Expected 4 kHz Catmull-Rom SNR > 32 dB, got {snr4k:F2} dB");
        Assert.True(snr4k - lin4k > 12.0, $"Expected >= 12 dB gain over linear at 4 kHz (cubic={snr4k:F2}, linear={lin4k:F2})");
    }

    // =========================================================================
    // 4. ChunkPostProcessor WordTiming Remapping (Trap 3 Drift Proof)
    // =========================================================================

    [Fact]
    public void ChunkPostProcessor_remaps_WordTimings_within_1ms_across_lead_trim_pitch_stretch_and_resample()
    {
        // 24 kHz raw Kokoro-like audio: 400 ms lead silence + 1200 ms speech + 200 ms trail silence.
        const int srcRate = 24000;
        const int dstRate = 44100;
        const double stretch = 1.4;
        const double pitchSt = 3.0;
        const int keepLeadMs = 25;

        short[] raw = MakeSilenceToneSilence(srcRate, leadMs: 400, toneMs: 1200, trailMs: 200, f0Hz: 170.0);

        // Word 0 starts right at speech onset (400 ms), Word 1 starts 600 ms into speech (1000 ms).
        int w0Raw = 400 * srcRate / 1000;
        int w1Raw = 1000 * srcRate / 1000;
        int w1End = 1600 * srcRate / 1000;
        WordTiming[] rawTimings =
        [
            new(0, 5, w0Raw, w1Raw),
            new(6, 5, w1Raw, w1End),
        ];

        var processed = ChunkPostProcessor.Process(
            raw,
            sourceRate: srcRate,
            targetRate: dstRate,
            stretchFactor: stretch,
            pitchSemitones: pitchSt,
            gain: 1.0f,
            keepLeadMs: keepLeadMs,
            keepTrailMs: -1,
            wordTimings: rawTimings);

        Assert.NotNull(processed.WordTimings);
        Assert.Equal(2, processed.WordTimings!.Count);

        // Expected post-DSP times:
        // Lead kept = 25 ms -> stretched by 1.4x -> 25 / 1.4 = 17.857 ms
        // Word 1 onset = (25 + 600) ms / 1.4 = 446.429 ms
        double w0ActualMs = processed.WordTimings[0].StartFrame * 1000.0 / dstRate;
        double w1ActualMs = processed.WordTimings[1].StartFrame * 1000.0 / dstRate;

        // Expected relative to actual postLen/trimmedLen scaling (within <= 1 ms of ideal stretch!)
        double expectedW0Ms = keepLeadMs / stretch;
        double expectedW1Ms = (keepLeadMs + 600.0) / stretch;

        // Also check actual PCM length matches expected stretched/resampled duration closely.
        double totalTrimmedSec = (raw.Length - (400 - keepLeadMs) * srcRate / 1000) / (double)srcRate;
        double actualPostSec = processed.Pcm.Length / (double)dstRate;
        Assert.InRange(Math.Abs(actualPostSec - totalTrimmedSec / stretch), 0.0, 0.015);

        // And WordTiming coordinate transform matches exact proportional position inside post-DSP audio within <= 1 ms.
        double exactPostW0Ms = (keepLeadMs / 1000.0) * (actualPostSec / totalTrimmedSec) * 1000.0;
        double exactPostW1Ms = ((keepLeadMs + 600.0) / 1000.0) * (actualPostSec / totalTrimmedSec) * 1000.0;
        Assert.InRange(Math.Abs(w0ActualMs - exactPostW0Ms), 0.0, 1.0);
        Assert.InRange(Math.Abs(w1ActualMs - exactPostW1Ms), 0.0, 1.0);
        Assert.InRange(Math.Abs(w0ActualMs - expectedW0Ms), 0.0, 5.0);
        Assert.InRange(Math.Abs(w1ActualMs - expectedW1Ms), 0.0, 5.0);

        // Feed into BoundaryPlanner and verify exact frames land on the events.
        var events = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(
            events, "Hello world", TextOffsetMap.Identity(11),
            sourceBase: 0, chunkFrames: processed.Pcm.Length, streamStartFrame: 5000,
            wordTimings: processed.WordTimings);

        Assert.Equal(3, events.Count);
        Assert.Equal(BoundaryKind.Sentence, events[0].Kind);
        Assert.Equal(5000, events[0].Frame);
        Assert.Equal(5000 + processed.WordTimings[0].StartFrame, events[1].Frame);
        Assert.Equal(5000 + processed.WordTimings[1].StartFrame, events[2].Frame);
    }

    [Fact]
    public void ChunkPostProcessor_tapers_trimmed_non_zero_edges_to_zero_without_altering_untrimmed_edges()
    {
        const int sr = 44100;
        const int f10 = sr / 100;
        // 500 ms low-level non-zero DC wander (260 < SilenceRms=327) + 200 ms speech + 500 ms DC wander (260)
        var pcm = new short[120 * f10];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = 260;
        for (int i = 50 * f10; i < 70 * f10; i++)
            pcm[i] = (short)(12000 * Math.Sin(2 * Math.PI * 300.0 * i / sr));

        short[] trimmed = ChunkPostProcessor.Process(
            pcm, sr, sr, stretchFactor: 1.0, pitchSemitones: 0.0, gain: 1.0f,
            keepLeadMs: 100, keepTrailMs: 100);
        Assert.True(trimmed.Length < pcm.Length);
        // Both trimmed edges must taper cleanly to ~0 (no 260-unit step click into inter-chunk silence).
        Assert.Equal(0, trimmed[0]);
        Assert.Equal(0, trimmed[^1]);

        short[] untrimmed = ChunkPostProcessor.Process(
            pcm, sr, sr, stretchFactor: 1.0, pitchSemitones: 0.0, gain: 1.0f,
            keepLeadMs: -1, keepTrailMs: -1);
        Assert.Equal(260, untrimmed[0]);
        Assert.Equal(260, untrimmed[^1]);
    }

    // =========================================================================
    // 5. StreamingChunkPostProcessor (Click-Free Seams, Parity & Holdback)
    // =========================================================================

    [Fact]
    public void StreamingChunkPostProcessor_resampler_is_bit_exact_with_batch_across_arbitrary_blocks()
    {
        const int srcRate = 24000;
        const int dstRate = 44100;
        short[] full = MakeHarmonicTone(srcRate, durationSec: 1.5, f0Hz: 185.0);

        short[] batch = ChunkPostProcessor.Process(
            full, srcRate, dstRate, stretchFactor: 1.0, pitchSemitones: 0.0, gain: 1.0f, keepLeadMs: -1, keepTrailMs: -1);

        var stream = new StreamingChunkPostProcessor(
            srcRate, dstRate, stretchFactor: 1.0, pitchSemitones: 0.0, gain: 1.0f, keepLeadMs: -1, keepTrailMs: -1);

        int[] blockSizes = [137, 509, 15360, 3, 777, 4096, 15360];
        var collected = new List<short>();
        int offset = 0, b = 0;
        while (offset < full.Length)
        {
            int take = Math.Min(blockSizes[b++ % blockSizes.Length], full.Length - offset);
            collected.AddRange(stream.ProcessBlock(full.AsSpan(offset, take)));
            offset += take;
        }
        collected.AddRange(stream.Flush());

        Assert.Equal(batch, collected.ToArray());
        Assert.Empty(stream.Flush()); // idempotent
        Assert.Throws<InvalidOperationException>(() => stream.ProcessBlock(new short[10]));
    }

    [Fact]
    public void StreamingChunkPostProcessor_preserves_mid_sentence_pause_and_trims_only_lead_and_final_trail()
    {
        const int rate = 24000;
        // 400 ms lead silence + 500 ms speech + 500 ms mid-sentence pause + 500 ms speech + 600 ms trailing silence
        int s400 = 400 * rate / 1000;
        int s500 = 500 * rate / 1000;
        int s600 = 600 * rate / 1000;
        short[] tone = MakeHarmonicTone(rate, 0.5, f0Hz: 160.0);

        var full = new short[s400 + s500 + s500 + s500 + s600];
        Array.Copy(tone, 0, full, s400, s500);
        Array.Copy(tone, 0, full, s400 + s500 + s500, s500);

        var proc = new StreamingChunkPostProcessor(
            sourceRate: rate, targetRate: rate,
            stretchFactor: 1.0, pitchSemitones: 0.0, gain: 1.0f,
            keepLeadMs: 25, keepTrailMs: 150);

        // Stream in 640 ms Phonon-sized blocks (15,360 samples at 24 kHz)
        const int blockSamples = 15360;
        var outBlocks = new List<short[]>();
        for (int off = 0; off < full.Length; off += blockSamples)
        {
            int take = Math.Min(blockSamples, full.Length - off);
            outBlocks.Add(proc.ProcessBlock(full.AsSpan(off, take)));
        }
        // Block 0 (640 ms = 400 ms lead + 240 ms speech) must emit speech IMMEDIATELY without waiting for EOS!
        Assert.True(outBlocks[0].Length > 0, "Block 0 must emit immediately once speech onset is seen");

        outBlocks.Add(proc.Flush());
        short[] streamed = outBlocks.SelectMany(x => x).ToArray();

        // Expected length: 25 ms kept lead + 500 ms speech + 500 ms mid-pause + 500 ms speech + 150 ms kept trail = 1675 ms!
        int expectedLen = (25 + 500 + 500 + 500 + 150) * rate / 1000;
        Assert.Equal(expectedLen, streamed.Length);
        Assert.Equal((400 - 25) * rate / 1000, proc.TrimmedLeadSamples);
    }

    [Fact]
    public void StreamingChunkPostProcessor_has_click_free_seams_with_persistent_Sonic_and_resampler()
    {
        const int srcRate = 24000;
        const int dstRate = 44100;
        short[] tone = MakeHarmonicTone(srcRate, durationSec: 3.2, f0Hz: 165.0);

        var proc = new StreamingChunkPostProcessor(
            srcRate, dstRate, stretchFactor: 1.35, pitchSemitones: 2.0, gain: 1.0f, keepLeadMs: -1, keepTrailMs: -1);

        var chunks = new List<short[]>();
        const int block = 15360; // 640 ms Phonon blocks
        for (int off = 0; off < tone.Length; off += block)
        {
            int take = Math.Min(block, tone.Length - off);
            short[] b = proc.ProcessBlock(tone.AsSpan(off, take));
            if (b.Length > 0) chunks.Add(b);
        }
        short[] tail = proc.Flush();
        if (tail.Length > 0) chunks.Add(tail);

        Assert.True(chunks.Count >= 4);

        // Compute typical max interior adjacent-sample derivative, then verify NO block seam exceeds 2.5x it!
        short[] combined = chunks.SelectMany(c => c).ToArray();
        int maxInteriorStep = 0;
        for (int i = 1; i < combined.Length; i++)
        {
            int diff = Math.Abs(combined[i] - combined[i - 1]);
            if (diff > maxInteriorStep) maxInteriorStep = diff;
        }

        int pos = 0;
        for (int c = 0; c < chunks.Count - 1; c++)
        {
            pos += chunks[c].Length;
            int seamDiff = Math.Abs(combined[pos] - combined[pos - 1]);
            Assert.True(seamDiff <= Math.Max(2500, maxInteriorStep),
                $"Click detected at block seam {c}: delta={seamDiff}, maxInterior={maxInteriorStep}");
        }
    }

    // =========================================================================
    // 6. Hebrew Word Boundaries, Localized SpeechTextCleaner & ScriptDetector
    // =========================================================================

    [Fact]
    public void BoundaryPlanner_keeps_pointed_Hebrew_geresh_gershayim_and_intraword_quotes_whole()
    {
        // Pointed Hebrew + gershayim (״) + geresh (׳) + ASCII intra-word quote (צה"ל) + normal English quoted word
        string text = "שָׁלוֹם צה״ל ג׳אז צה\"ל \"hello\" רח׳";
        var events = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(events, text, TextOffsetMap.Identity(text.Length), 0, 44100, 0);

        var words = events
            .Where(e => e.Kind == BoundaryKind.Word)
            .Select(e => text.Substring(e.SourceOffset, e.SourceLength))
            .ToList();

        Assert.Equal(["שָׁלוֹם", "צה״ל", "ג׳אז", "צה\"ל", "hello", "רח׳"], words);

        // SnapToWordStart clicking on niqqud or intra-word '"' snaps to start of the whole Hebrew word!
        int niqqudIdx = text.IndexOf('\u05B8');
        Assert.True(niqqudIdx > 0);
        Assert.Equal(0, BoundaryPlanner.SnapToWordStart(text, niqqudIdx));

        int asciiGershayim = text.IndexOf("צה\"ל", StringComparison.Ordinal);
        Assert.Equal(asciiGershayim, BoundaryPlanner.SnapToWordStart(text, asciiGershayim + 2)); // on '"'
        Assert.Equal(asciiGershayim, BoundaryPlanner.SnapToWordStart(text, asciiGershayim + 3)); // on 'ל'
    }

    [Fact]
    public void BoundaryPlanner_PlanChunk_with_WordTimings_clamps_and_enforces_monotonic_frames()
    {
        const string source = "Add 5 kg now.";
        var pron = new PronunciationsConfig
        {
            Enabled = true,
            Rules = [new PronunciationRule { Match = "kg", Replace = "kilograms", WholeWord = true }],
        };
        string spoken = SynthTextPipeline.Prepare(source, pron, null, out var map);
        Assert.Equal("Add 5 kilograms now.", spoken);

        // Deliberately include an out-of-order timestamp to verify monotonic clamp for BoundaryScheduler!
        WordTiming[] timings =
        [
            new(0, 3, 1000, 4000),
            new(4, 1, 5000, 7000),
            new(6, 9, 4500, 12000), // backwards raw frame -> must clamp to >= 5000!
            new(16, 3, 15000, 20000),
        ];

        var events = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(events, spoken, map, sourceBase: 0, chunkFrames: 22050, streamStartFrame: 100, timings);

        var scheduler = new BoundaryScheduler();
        scheduler.AddRange(events); // throws if non-monotonic!

        var wordEvents = events.Where(e => e.Kind == BoundaryKind.Word).ToList();
        Assert.Equal(4, wordEvents.Count);
        Assert.Equal(["Add", "5", "kg", "now"],
            wordEvents.Select(e => source.Substring(e.SourceOffset, e.SourceLength)));
        Assert.Equal(100 + 1000, wordEvents[0].Frame);
        Assert.Equal(100 + 5000, wordEvents[1].Frame);
        Assert.Equal(100 + 5000, wordEvents[2].Frame); // clamped monotonic!
        Assert.Equal(100 + 15000, wordEvents[3].Frame);
    }

    [Fact]
    public void SpeechTextCleaner_localizes_default_labels_for_Hebrew_and_honors_custom_overrides()
    {
        string input = "בדוק https://example.com ושלח אל user@example.org עם 550e8400-e29b-41d4-a716-446655440000.";
        var defaults = new TextCleanupOptions();

        string he = SynthTextPipeline.Prepare(input, null, null, out var map, language: "he-IL", textCleanup: defaults);
        Assert.Contains("קישור", he);
        Assert.Contains("כתובת אימייל", he);
        Assert.Contains("מזהה", he);
        Assert.DoesNotContain("URL link", he);
        Assert.DoesNotContain("email address", he);

        // TextOffsetMap maps "קישור" back to the exact URL span in input.
        int urlRewritten = he.IndexOf("קישור", StringComparison.Ordinal);
        int urlSource = input.IndexOf("https://", StringComparison.Ordinal);
        Assert.Equal(urlSource, map.ToSource(urlRewritten));

        // Domain mode in Hebrew
        string heDomain = SpeechTextCleaner.Clean(
            "אתר https://example.com וכתובת user@example.org",
            new TextCleanupOptions { Urls = "domain", Emails = "domain" },
            out _,
            language: "he");
        Assert.Contains("קישור אל example.com", heDomain);
        Assert.Contains("אימייל ב example.org", heDomain);

        // Explicit custom label must win even when language is Hebrew
        string custom = SpeechTextCleaner.Clean(
            "בדוק https://example.com",
            new TextCleanupOptions { UrlLabel = "קישור מותאם" },
            out _,
            language: "he");
        Assert.Contains("קישור מותאם", custom);
    }

    [Fact]
    public void ScriptDetector_supports_Yiddish_on_Hebrew_script()
    {
        Assert.Contains(ScriptDetector.Languages, l => l.Code == "yi" && l.DefaultScript == ScriptDetector.Hebr);
        Assert.Equal(ScriptDetector.Hebr, ScriptDetector.ScriptForLanguage("yi"));
        Assert.Equal("yi", ScriptDetector.ResolveLanguage(ScriptDetector.Hebr, fallbackLanguage: "yi"));
        Assert.Equal("he", ScriptDetector.ResolveLanguage(ScriptDetector.Hebr, fallbackLanguage: "en"));
    }

    // =========================================================================
    // 7. WordPieceTokenizer, UnigramTokenizer & SpeechNumberNormalizer
    // =========================================================================

    [Fact]
    public void WordPieceTokenizer_splits_subwords_tracks_offsets_and_collapses_bad_words_to_UNK()
    {
        string[] lines =
        [
            "[PAD]", "[UNK]", "[CLS]", "[SEP]",
            "un", "##aff", "##able",
            "שלום", "עול", "##ם", ",", "!",
        ];
        var tok = WordPieceTokenizer.FromVocabLines(lines);

        var tokens = tok.EncodeWithOffsets("unaffable, שלום עולם! unknownword", addSpecialTokens: true);
        Assert.Equal("[CLS]", tokens[0].Token);
        Assert.Equal("[SEP]", tokens[^1].Token);

        var words = tokens.Skip(1).Take(tokens.Count - 2).ToList();
        Assert.Equal(["un", "##aff", "##able", ",", "שלום", "עול", "##ם", "!", "[UNK]"],
            words.Select(t => t.Token));

        // Exact character offsets in original text!
        Assert.Equal((0, 2, false), (words[0].Start, words[0].End, words[0].IsContinuation));
        Assert.Equal((2, 5, true), (words[1].Start, words[1].End, words[1].IsContinuation));
        Assert.Equal((5, 9, true), (words[2].Start, words[2].End, words[2].IsContinuation));
        Assert.Equal((9, 10, false), (words[3].Start, words[3].End, words[3].IsContinuation));
        // "unknownword" starts with "un" (in vocab) + "knownword" (not in vocab) -> entire word collapses to single [UNK]!
        Assert.Equal("[UNK]", words[^1].Token);
        Assert.Equal("unknownword", "unaffable, שלום עולם! unknownword"[words[^1].Start..words[^1].End]);

        Assert.Equal("unaffable , שלום עולם !", tok.Decode(tok.Encode("unaffable, שלום עולם!")));
    }

    [Fact]
    public void WordPieceTokenizer_loads_HuggingFace_tokenizer_json()
    {
        const string json = """
            {
              "model": {
                "type": "WordPiece",
                "unk_token": "[UNK]",
                "continuing_subword_prefix": "##",
                "max_input_chars_per_word": 50,
                "vocab": { "[PAD]": 0, "[UNK]": 1, "[CLS]": 2, "[SEP]": 3, "hello": 4, "world": 5 }
              },
              "normalizer": { "lowercase": true, "strip_accents": true }
            }
            """;
        var tok = WordPieceTokenizer.FromTokenizerJson(json);
        Assert.Equal([2, 4, 5, 3], tok.Encode("Héllo WORLD", addSpecialTokens: true));
    }

    [Fact]
    public void UnigramTokenizer_runs_Viterbi_DP_and_lossless_byte_fallback_for_emoji_and_unicode()
    {
        // Build a minimal SentencePiece Unigram vocab with all 256 <0xXX> byte tokens.
        // Viterbi test: "▁abcd" can split as "▁abc" (-5) + "d" (-5) = -10 (greedy picks longest prefix!)
        // OR as "▁ab" (-1) + "cd" (-1) = -2 (Viterbi picks globally optimal higher score!).
        var vocab = new List<(string, double)>
        {
            ("<unk>", 0.0),
            ("<s>", 0.0),
            ("</s>", 0.0),
            ("\u2581", -2.0),
            ("\u2581abc", -5.0),
            ("d", -5.0),
            ("\u2581ab", -1.0),
            ("cd", -1.0),
            ("\u2581hi", -0.5),
        };
        for (int b = 0; b < 256; b++)
            vocab.Add(($"<0x{b:X2}>", -12.0));

        var tok = new UnigramTokenizer(vocab, unkId: 0);
        Assert.True(tok.HasByteFallback);

        // Viterbi beats greedy!
        Assert.Equal(["\u2581ab", "cd"], tok.Tokenize("abcd"));

        // Byte fallback round-trips multi-byte UTF-8 and supplementary-plane emoji losslessly!
        const string text = "hi 🚀 café";
        int[] ids = tok.Encode(text, addBos: true, addEos: true);
        Assert.Equal(1, ids[0]); // <s>
        Assert.Equal(2, ids[^1]); // </s>
        Assert.Contains(ids, id => tok.GetPiece(id) == "<0xF0>"); // first UTF-8 byte of 🚀
        Assert.Equal(text, tok.Decode(ids));
    }

    [Fact]
    public void UnigramTokenizer_loads_HuggingFace_tokenizer_json()
    {
        const string json = """
            {
              "model": {
                "type": "Unigram",
                "unk_id": 0,
                "vocab": [
                  ["<unk>", 0.0],
                  ["\u2581hello", -1.0],
                  ["\u2581world", -1.2]
                ]
              },
              "pre_tokenizer": {
                "type": "Metaspace",
                "replacement": "\u2581",
                "add_prefix_space": true
              }
            }
            """;
        var tok = UnigramTokenizer.FromTokenizerJson(json);
        Assert.Equal([1, 2], tok.Encode("hello world"));
        Assert.Equal("hello world", tok.Decode([1, 2]));
    }

    [Fact]
    public void SpeechNumberNormalizer_expands_currency_percent_version_units_and_keeps_offsets_exact()
    {
        // Identity fast path on plain prose and non-English text
        const string prose = "Plain English without any digits.";
        Assert.Same(prose, SpeechNumberNormalizer.Normalize(prose, out var idMap));
        Assert.True(idMap.IsIdentity);

        const string hebrew = "המחיר הוא $42 ו-50%.";
        Assert.Same(hebrew, SpeechNumberNormalizer.Normalize(hebrew, out var heMap, language: "he"));
        Assert.True(heMap.IsIdentity);

        // Currency, percent, version, units, ordinals, ranges, and identifier preservation
        string text = "Paid $12.50 (up 3.5%) for v2.1.3 at 24 kHz on the 21st for x64 range 50-60.";
        string norm = SpeechNumberNormalizer.Normalize(text, out var map);

        Assert.Contains("twelve dollars and fifty cents", norm);
        Assert.Contains("three point five percent", norm);
        Assert.Contains("version two point one point three", norm);
        Assert.Contains("twenty-four kilohertz", norm);
        Assert.Contains("twenty-first", norm);
        Assert.Contains("x64", norm);         // identifier preserved!
        Assert.Contains("fifty-sixty", norm); // range hyphen NOT turned into "minus"!

        // Offset map maps "$12.50" expansion back to exact source span
        int curRewritten = norm.IndexOf("twelve dollars", StringComparison.Ordinal);
        int curSource = text.IndexOf("$12.50", StringComparison.Ordinal);
        Assert.Equal(curSource, map.ToSource(curRewritten));
        Assert.Equal("$12.50".Length, map.SourceSpanLength(curRewritten, "twelve dollars and fifty cents".Length));

        // Offset map maps trailing word "x64" to its exact original index!
        int x64Rewritten = norm.IndexOf("x64", StringComparison.Ordinal);
        int x64Source = text.IndexOf("x64", StringComparison.Ordinal);
        Assert.Equal(x64Source, map.ToSource(x64Rewritten));
    }

    // =========================================================================
    // 8. EngineCapabilities, SettingsScope, ScopedFields, KnobRanges & VoicePicker
    // =========================================================================

    [Fact]
    public void EngineCapabilities_describes_all_five_engines_and_computes_engine_specific_rates()
    {
        Assert.Equal(5, EngineCapabilities.All.Count);
        Assert.Equal(44100, EngineCapabilities.For(VoiceEngine.Supertonic).DefaultSampleRate);
        Assert.Equal(22050, EngineCapabilities.For(VoiceEngine.Piper).DefaultSampleRate);
        Assert.Equal(24000, EngineCapabilities.For(VoiceEngine.Kokoro).DefaultSampleRate);
        Assert.Equal(24000, EngineCapabilities.For(VoiceEngine.Phonon).DefaultSampleRate);
        Assert.Equal(44100, EngineCapabilities.For(VoiceEngine.BlueTts).DefaultSampleRate);

        // Phonon: 100% DSP speed scaling (SynthSpeed stays 1.0)
        var (phSynth, phStretch) = EngineCapabilities.Phonon.ComputeRate(engineSpeed: 1.4f, dspRate: 1.0f, rateClampCeiling: 1.05f);
        Assert.Equal(1.0f, phSynth);
        Assert.Equal(1.4, phStretch, 4);

        // Kokoro: native speed tensor takes 1.35x directly, Sonic stays 1.0x
        var (koSynth, koStretch) = EngineCapabilities.Kokoro.ComputeRate(engineSpeed: 1.35f, dspRate: 1.0f, rateClampCeiling: 1.05f);
        Assert.Equal(1.35f, koSynth, 4);
        Assert.Equal(1.0, koStretch, 4);

        // BlueTTS: supports TotalStep, CfgScale, Language, Precision, InlineCodeSwitch
        Assert.True(EngineCapabilities.BlueTts.SupportsDiffusionSteps);
        Assert.True(EngineCapabilities.BlueTts.SupportsCfgScale);
        Assert.True(EngineCapabilities.BlueTts.SupportsPrecisionOverride);
        Assert.True(EngineCapabilities.BlueTts.SupportsInlineCodeSwitch);
    }

    [Fact]
    public void SettingsScope_KeyFor_keeps_only_Supertonic_bare_and_AppliesTo_uses_capabilities()
    {
        Assert.Equal("M4", SettingsScope.KeyFor(VoiceId.Parse("supertonic:M4")));
        Assert.Equal("M4", SettingsScope.KeyFor(VoiceId.Parse("M4")));
        Assert.Equal("piper:he_IL-shaul-phonikud", SettingsScope.KeyFor(VoiceId.Parse("piper:he_IL-shaul-phonikud#0")));
        Assert.Equal("kokoro:af_heart", SettingsScope.KeyFor(VoiceId.Parse("kokoro:af_heart")));
        Assert.Equal("phonon:en_001", SettingsScope.KeyFor(VoiceId.Parse("phonon:en_001")));
        Assert.Equal("bluetts:shaul", SettingsScope.KeyFor(VoiceId.Parse("bluetts:shaul")));

        Assert.Equal("kokoro", SettingsScope.EngineNameFor(VoiceId.Parse("kokoro:af_heart")));
        Assert.Equal("phonon", SettingsScope.EngineNameFor(VoiceId.Parse("phonon:en_001")));
        Assert.Equal("bluetts", SettingsScope.EngineNameFor(VoiceId.Parse("bluetts:shaul")));

        // Capability-driven AppliesTo
        Assert.True(SettingsScope.AppliesTo("CfgScale", "bluetts"));
        Assert.False(SettingsScope.AppliesTo("CfgScale", "supertonic"));
        Assert.False(SettingsScope.AppliesTo("CfgScale", "kokoro"));

        Assert.True(SettingsScope.AppliesTo("Precision", "kokoro"));
        Assert.True(SettingsScope.AppliesTo("Precision", "phonon"));
        Assert.True(SettingsScope.AppliesTo("Precision", "bluetts"));
        Assert.False(SettingsScope.AppliesTo("Precision", "supertonic"));
        Assert.False(SettingsScope.AppliesTo("Precision", "piper"));

        Assert.True(SettingsScope.AppliesTo("TotalStep", "bluetts"));
        Assert.False(SettingsScope.AppliesTo("TotalStep", "kokoro"));
        Assert.False(SettingsScope.AppliesTo("TotalStep", "phonon"));

        // ScopedFields exposes capability awareness
        var fields = new ScopedFields("TotalStep", "CfgScale", "Precision");
        fields.Scoped(SettingsScopeKind.Engine, "bluetts", "bluetts:shaul");
        Assert.True(fields.AppliesToCurrentEngine("CfgScale"));
        Assert.True(fields.AppliesToCurrentEngine("TotalStep"));
        fields.Scoped(SettingsScopeKind.Engine, "phonon", "phonon:en_001");
        Assert.False(fields.AppliesToCurrentEngine("CfgScale"));
        Assert.True(fields.AppliesToCurrentEngine("Precision"));
    }

    [Fact]
    public void KnobRanges_validates_v10_knobs_and_engine_aware_checks()
    {
        Assert.Null(KnobRanges.Check("CfgScale", 1.0));
        Assert.Null(KnobRanges.Check("CfgScale", 4.0));
        Assert.Null(KnobRanges.Check("CfgScale", 8.0));
        Assert.NotNull(KnobRanges.Check("CfgScale", 0.4));
        Assert.NotNull(KnobRanges.Check("CfgScale", 8.1));

        Assert.Null(KnobRanges.Check("MaxResidentModelMb", 1500));
        Assert.NotNull(KnobRanges.Check("MaxResidentModelMb", 100));
        Assert.NotNull(KnobRanges.Check("MaxResidentModelMb", 1500.5));

        Assert.Null(KnobRanges.Check("IdleUnloadSeconds", 0));
        Assert.Null(KnobRanges.Check("IdleUnloadSeconds", 300));
        Assert.NotNull(KnobRanges.Check("IdleUnloadSeconds", -1));

        Assert.Null(KnobRanges.CheckString("Precision", "auto"));
        Assert.Null(KnobRanges.CheckString("Precision", "FP32"));
        Assert.Null(KnobRanges.CheckString("Precision", "int8"));
        Assert.Null(KnobRanges.CheckString("Precision", ""));
        Assert.NotNull(KnobRanges.CheckString("Precision", "fp16"));

        // Engine-aware check skips inapplicable knobs
        Assert.Null(KnobRanges.Check("CfgScale", 99.0, "piper"));
        Assert.NotNull(KnobRanges.Check("CfgScale", 99.0, "bluetts"));
    }

    [Fact]
    public void VoicePicker_handles_all_five_engines_without_misrouting_to_piper()
    {
        VoiceEntry[] installed =
        [
            new("supertonic:M1", "supertonic", "Supertonic", true, true, Speakers: 2, SpeakerNames: ["M1", "F1"]),
            new("piper:he_IL-shaul-phonikud", "piper", "shaul", true, false, LanguageCode: "he_IL", Language: "Hebrew (Israel)", LicenceClass: "mit"),
            new("kokoro:af_heart", "kokoro", "Heart", true, false, LanguageCode: "en-us", Language: "English (US)", LicenceClass: "apache"),
            new("phonon:en_001", "phonon", "Alice", true, false, LanguageCode: "en", Language: "English", LicenceClass: "apache"),
            new("bluetts:shaul", "bluetts", "Shaul", true, false, LanguageCode: "he", Language: "Multilingual", LicenceClass: "mit"),
        ];

        var engines = VoicePicker.Engines(installed);
        Assert.Equal(["Supertonic", "Piper", "Kokoro", "Phonon", "BlueTTS"], engines.Select(e => e.Label));

        // Languages level only for Piper & Kokoro; empty for Supertonic, Phonon, BlueTTS
        Assert.Empty(VoicePicker.Languages(installed, "supertonic"));
        Assert.Single(VoicePicker.Languages(installed, "piper"));
        Assert.Single(VoicePicker.Languages(installed, "kokoro"));
        Assert.Empty(VoicePicker.Languages(installed, "phonon"));
        Assert.Empty(VoicePicker.Languages(installed, "bluetts"));

        // TryLocate preserves Kokoro, Phonon, BlueTTS (never rewrites them to piper:!)
        Assert.True(VoicePicker.TryLocate(installed, "kokoro:af_heart", out var koLoc));
        Assert.NotNull(koLoc);
        Assert.Equal("kokoro", koLoc.Engine);
        Assert.Equal("en-us", koLoc.Language);
        Assert.Equal("kokoro:af_heart", koLoc.Voice);

        Assert.True(VoicePicker.TryLocate(installed, "phonon:en_001", out var phLoc));
        Assert.NotNull(phLoc);
        Assert.Equal("phonon", phLoc.Engine);
        Assert.Equal("", phLoc.Language);
        Assert.Equal("phonon:en_001", phLoc.Voice);

        Assert.True(VoicePicker.TryLocate(installed, "bluetts:shaul", out var btLoc));
        Assert.NotNull(btLoc);
        Assert.Equal("bluetts", btLoc.Engine);
        Assert.Equal("", btLoc.Language);
        Assert.Equal("bluetts:shaul", btLoc.Voice);

        // Compose strips stray speaker on non-speaker engines
        Assert.Equal("kokoro:af_heart", VoicePicker.Compose("kokoro:af_heart", 3));
        Assert.Equal("phonon:en_001", VoicePicker.Compose("phonon:en_001", 2));
        Assert.Equal("bluetts:shaul", VoicePicker.Compose("bluetts:shaul", 1));
    }

    // =========================================================================
    // 9. Adversarial Edge-Case Regressions (Review Audit)
    // =========================================================================

    [Fact]
    public void StreamingChunkPostProcessor_preserves_trailing_subframe_speech_when_keepTrailMs_is_zero()
    {
        const int rate = 24000;

        // Sub-frame loud tail with keepTrailMs = 0 must match EdgeSilence.Trim (not drop < 10 ms loud tail).
        int subFrameLen = 240 * 10 + 100; // 2500 samples of pure loud speech
        short[] loud = MakeHarmonicTone(rate, subFrameLen / (double)rate, f0Hz: 175.0);
        short[] batchTrim = EdgeSilence.Trim(loud, rate, keepLeadMs: -1, keepTrailMs: 0);
        var streamTrim = new StreamingChunkPostProcessor(rate, rate, keepLeadMs: -1, keepTrailMs: 0);
        var collectedTrim = new List<short>();
        collectedTrim.AddRange(streamTrim.ProcessBlock(loud));
        collectedTrim.AddRange(streamTrim.Flush());
        Assert.Equal(batchTrim.Length, collectedTrim.Count);
    }

    [Fact]
    public void StreamingChunkPostProcessor_slowdown_preserves_final_syllable_on_flush()
    {
        const int rate = 24000;

        // Slowdown (_sonicFactor < 1.0): 4 s speech ending with a distinct loud burst in the final 25 ms.
        // Sonic integer truncation emits slightly > input/factor samples during streaming; Flush() must
        // still emit the final buffered speech burst instead of dropping it when remaining <= 0!
        int bodySamples = rate * 6;
        int endBurstSamples = 600; // 25 ms (< Sonic.MinGripSamples = 738 at 24 kHz)
        var slowInput = new short[bodySamples + endBurstSamples];
        // Varying-pitch speech-like formant signal (220-340 Hz, so AMDF locks onto ~70-110 sample periods).
        double phase = 0;
        for (int i = 0; i < bodySamples; i++)
        {
            double f0 = 280.0 + 60.0 * Math.Sin(2 * Math.PI * 1.7 * i / rate);
            phase += 2 * Math.PI * f0 / rate;
            slowInput[i] = (short)(14000 * (0.6 * Math.Sin(phase) + 0.3 * Math.Sin(2 * phase + 0.5) + 0.1 * Math.Sin(3 * phase)));
        }
        // Put 120 ms silence right before a loud final 25 ms burst so we can detect if Flush dropped the burst!
        int gapStart = bodySamples - (int)(rate * 0.12);
        Array.Clear(slowInput, gapStart, bodySamples - gapStart);
        for (int i = 0; i < endBurstSamples; i++)
            slowInput[bodySamples + i] = (short)(22000 * Math.Sin(2 * Math.PI * 500 * i / rate));

        var slowProc = new StreamingChunkPostProcessor(
            rate, rate, stretchFactor: 0.5, pitchSemitones: 6.0, gain: 1.0f, keepLeadMs: -1, keepTrailMs: -1);
        var slowOut = new List<short>();
        const int block = 15360;
        for (int off = 0; off < slowInput.Length; off += block)
            slowOut.AddRange(slowProc.ProcessBlock(slowInput.AsSpan(off, Math.Min(block, slowInput.Length - off))));
        short[] flushedTail = slowProc.Flush();
        slowOut.AddRange(flushedTail);

        // The final 25 ms loud burst (at the end of a 6 s utterance after a 120 ms silent gap)
        // must NOT be truncated off by Sonic expectedTotal overshoot!
        int tailWindow = Math.Min(slowOut.Count, 2000);
        int tailPeak = slowOut.GetRange(slowOut.Count - tailWindow, tailWindow).Max(s => Math.Abs((int)s));
        Assert.True(tailPeak > 10000, $"Final loud burst was truncated on slowdown (last {tailWindow} samples peak={tailPeak}, flushedTail={flushedTail.Length})!");
    }

    [Fact]
    public void ChunkPostProcessor_TransformWordTimings_clamps_even_when_lead_is_zero_and_lengths_match()
    {
        WordTiming[] raw =
        [
            new(0, 4, -50, 500),
            new(5, 5, 18000, 22000), // exceeds postLength = 20000 (e.g. after trailing silence trim)
            new(11, 3, 19000, 15000), // inverted EndFrame < StartFrame
        ];

        var mapped = ChunkPostProcessor.TransformWordTimings(raw, trimmedLeadSamples: 0, trimmedLength: 20000, postLength: 20000);
        Assert.Equal(0, mapped[0].StartFrame);
        Assert.Equal(500, mapped[0].EndFrame);
        Assert.Equal(18000, mapped[1].StartFrame);
        Assert.Equal(20000, mapped[1].EndFrame);
        Assert.Equal(19000, mapped[2].StartFrame);
        Assert.Equal(19000, mapped[2].EndFrame);
    }

    [Fact]
    public void BoundaryPlanner_does_not_glue_opening_quote_after_hyphen_or_apostrophe_and_clips_negative_timings()
    {
        const string text = "foo-\"bar\" don't\"hi\" צה\"ל בַּ\"כ";
        var events = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(events, text, TextOffsetMap.Identity(text.Length), 0, 24000, 0);

        var words = events
            .Where(e => e.Kind == BoundaryKind.Word)
            .Select(e => text.Substring(e.SourceOffset, e.SourceLength))
            .ToList();

        Assert.Equal(["foo-", "bar", "don't", "hi", "צה\"ל", "בַּ\"כ"], words);

        // Negative CharOffset in WordTiming clips to the in-bounds portion rather than shifting right.
        var clippedEvents = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(
            clippedEvents, "hello world", TextOffsetMap.Identity(11), 0, 24000, 0,
            wordTimings: [new WordTiming(-2, 5, 100, 500)]); // covers [-2, 3) -> [0, 3) = "hel"
        var clippedWords = clippedEvents.Where(e => e.Kind == BoundaryKind.Word).ToList();
        Assert.Single(clippedWords);
        Assert.Equal((0, 3), (clippedWords[0].SourceOffset, clippedWords[0].SourceLength));

        // All-invalid WordTimings falls back to proportional placement instead of emitting zero word events.
        var fallbackEvents = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(
            fallbackEvents, "hello world", TextOffsetMap.Identity(11), 0, 24000, 0,
            wordTimings: [new WordTiming(0, 0, 0, 100)]);
        Assert.Equal(2, fallbackEvents.Count(e => e.Kind == BoundaryKind.Word));
    }

    [Fact]
    public void UnigramTokenizer_never_matches_control_or_special_tokens_inside_user_text()
    {
        var vocab = new List<(string, double)>
        {
            ("<unk>", 0.0),
            ("<s>", 0.0),
            ("</s>", 0.0),
            ("<pad>", 0.0),
            ("\u2581Use", -2.0),
            ("\u2581tag", -2.0),
            ("\u2581", -2.0),
        };
        for (int b = 0; b < 256; b++)
            vocab.Add(($"<0x{b:X2}>", -12.0));

        var tok = new UnigramTokenizer(vocab, unkId: 0);
        const string input = "Use </s> and <pad> tag";
        int[] ids = tok.Encode(input, addBos: false, addEos: false);

        // Must NEVER inject BOS(1), EOS(2), or PAD(3) control token ids from literal user text!
        Assert.DoesNotContain(1, ids);
        Assert.DoesNotContain(2, ids);
        Assert.DoesNotContain(3, ids);
        Assert.Equal(input, tok.Decode(ids, skipSpecialTokens: true));
    }

    [Fact]
    public void WordPieceTokenizer_defaults_strip_accents_to_lowercase_on_BertNormalizer_and_preserves_special_tokens()
    {
        const string json = """
            {
              "model": {
                "type": "WordPiece",
                "unk_token": "[UNK]",
                "continuing_subword_prefix": "##",
                "vocab": { "[PAD]": 0, "[UNK]": 1, "[CLS]": 2, "[SEP]": 3, "[MASK]": 4, "hello": 5, "world": 6 }
              },
              "added_tokens": [
                { "id": 4, "content": "[MASK]", "special": true }
              ],
              "normalizer": {
                "type": "BertNormalizer",
                "lowercase": true,
                "strip_accents": null
              }
            }
            """;

        var tok = WordPieceTokenizer.FromTokenizerJson(json);
        Assert.True(tok.StripAccents);
        Assert.Equal([5, 4, 6], tok.Encode("Héllo [MASK] WORLD", addSpecialTokens: false));

        var withOffsets = tok.EncodeWithOffsets("Héllo [MASK] WORLD", addSpecialTokens: false);
        Assert.Equal(3, withOffsets.Count);
        Assert.Equal(("[MASK]", 6, 12), (withOffsets[1].Token, withOffsets[1].Start, withOffsets[1].End));

        // handle_chinese_chars: false keeps adjacent CJK characters together as one word instead of isolating each char.
        const string noCjkJson = """
            {
              "model": {
                "type": "WordPiece",
                "unk_token": "[UNK]",
                "vocab": { "[UNK]": 0, "你好": 1, "你": 2, "好": 3 }
              },
              "normalizer": {
                "type": "BertNormalizer",
                "lowercase": false,
                "strip_accents": false,
                "handle_chinese_chars": false
              }
            }
            """;
        var noCjkTok = WordPieceTokenizer.FromTokenizerJson(noCjkJson);
        Assert.False(noCjkTok.HandleChineseChars);
        Assert.Equal([1], noCjkTok.Encode("你好"));
    }

    [Fact]
    public void SpeechNumberNormalizer_handles_long_MinValue_rejects_mismatched_ordinals_and_singular_negative_units()
    {
        // long.MinValue must not overflow -n into StackOverflowException!
        string minCard = SpeechNumberNormalizer.SpeakCardinal(long.MinValue);
        Assert.StartsWith("minus nine quintillion", minCard);
        string minOrd = SpeechNumberNormalizer.SpeakOrdinal(long.MinValue);
        Assert.EndsWith("eighth", minOrd);

        // Invalid ordinal suffixes like "2st" / "1th" / "11st" must not become "second"/"first"/"eleventh".
        string bad = SpeechNumberNormalizer.Normalize("code 2st and 1th and 11st", out _);
        Assert.DoesNotContain("second", bad);
        Assert.DoesNotContain("first", bad);
        Assert.DoesNotContain("eleventh", bad);

        // Negative singular unit matches singular currency grammar ("minus one dollar" / "minus one kilogram").
        string negUnit = SpeechNumberNormalizer.Normalize("-1 kg and -1 °C", out _);
        Assert.Equal("minus one kilogram and minus one degree Celsius", negUnit);
    }

    [Fact]
    public void VoicePicker_rejects_unknown_engine_and_matches_bare_vs_qualified_entries()
    {
        VoiceEntry[] installed =
        [
            new("supertonic:M1", "supertonic", "Supertonic", true, true, Speakers: 2, SpeakerNames: ["M1", "F1"]),
            new("en_US-vctk-medium", "piper", "vctk", true, false, LanguageCode: "en_US", Language: "English (US)", Speakers: 2, SpeakerNames: ["p225", "p226"]),
        ];

        // Unknown engine must NOT fall back to listing Supertonic voices!
        Assert.Empty(VoicePicker.Voices(installed, "unknown_engine", ""));

        // Qualified lookup must find a legacy bare VoiceEntry with Engine="piper" (and vice versa).
        var speakers = VoicePicker.Speakers(installed, "piper:en_US-vctk-medium");
        Assert.Equal(2, speakers.Count);

        Assert.True(VoicePicker.TryLocate(installed, "piper:en_US-vctk-medium#1", out var loc));
        Assert.NotNull(loc);
        Assert.Equal("piper", loc.Engine);
        Assert.Equal("en_US", loc.Language);
        Assert.Equal(1, loc.Speaker);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static short[] MakeHarmonicTone(int sampleRate, double durationSec, double f0Hz)
    {
        int n = (int)Math.Round(sampleRate * durationSec);
        var pcm = new short[n];
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / sampleRate;
            double s = 0.55 * Math.Sin(2 * Math.PI * f0Hz * t)
                     + 0.25 * Math.Sin(2 * Math.PI * 2 * f0Hz * t + 0.4)
                     + 0.15 * Math.Sin(2 * Math.PI * 3 * f0Hz * t + 0.8);
            pcm[i] = (short)Math.Clamp((int)Math.Round(s * 16000), short.MinValue, short.MaxValue);
        }
        return pcm;
    }

    private static short[] MakeSilenceToneSilence(
        int sampleRate, int leadMs, int toneMs, int trailMs, double f0Hz = 160.0)
    {
        int lead = leadMs * sampleRate / 1000;
        int toneLen = toneMs * sampleRate / 1000;
        int trail = trailMs * sampleRate / 1000;
        var buf = new short[lead + toneLen + trail];
        short[] tone = MakeHarmonicTone(sampleRate, toneMs / 1000.0, f0Hz);
        Array.Copy(tone, 0, buf, lead, Math.Min(tone.Length, toneLen));
        return buf;
    }
}
