using System.Diagnostics;
using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Deterministic fail-before / pass-after regression tests for the Pre-Swarm
/// Audit findings in Core (MEDIUM-1, MEDIUM-2, MEDIUM-5, MEDIUM-9, LOW-9, LOW-12).
/// </summary>
public sealed class PreSwarmAuditRegressionTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), $"vst-audit-core-{Guid.NewGuid():N}");

    public PreSwarmAuditRegressionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ----------------------------------------- MEDIUM-1: HyperPhonemesRx ReDoS

    [Fact]
    public void PhonikudG2p_HyperPhonemesRx_handles_hostile_unclosed_markup_in_linear_time()
    {
        // Warm up regex compilation on a trivial string.
        Assert.Equal("ʃaˈlom", PhonikudG2p.Phonemize("[שלום](/ʃaˈlom/)"));

        // Geometric ramp: O(N^3) blows past 200 ms around n=500..1000 without hanging
        // for hours at n=10_000, while NonBacktracking finishes every size in < 20 ms.
        foreach (int n in new[] { 400, 800, 1600, 10_000 })
        {
            string hostile = string.Concat(Enumerable.Repeat("[a](/", n));
            var sw = Stopwatch.StartNew();
            _ = PhonikudG2p.Phonemize(hostile);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 200,
                $"PhonikudG2p took {sw.ElapsedMilliseconds} ms on {n} repeated '[a](/' (limit 200 ms)");
        }

        string hostile2 = new('[', 50_000);
        var sw2 = Stopwatch.StartNew();
        _ = PhonikudG2p.Phonemize(hostile2);
        sw2.Stop();
        Assert.True(sw2.ElapsedMilliseconds < 200,
            $"PhonikudG2p took {sw2.ElapsedMilliseconds} ms on 50,000 '[' (limit 200 ms)");

        // Valid hyperphonemes still behave identically after NonBacktracking switch.
        Assert.Equal("a b", PhonikudG2p.Phonemize("[one](/a/) [two](/b/)"));
        Assert.Equal("b", PhonikudG2p.Phonemize("[[a](/b/)"));
    }

    // ----------------------------- MEDIUM-2: Calibration save must not recreate deleted dir

    [Fact]
    public void PiperRateCalibration_TrySave_does_not_create_missing_parent_directory()
    {
        var curve = new PiperRateCalibration(
            [new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 1.8)],
            PiperCalibrator.ProbeText,
            DateTimeOffset.UtcNow);

        string deletedVoiceDir = Path.Combine(_dir, "piper", "deleted_voice");
        string calPath = Path.Combine(deletedVoiceDir, "calibration.json");
        Assert.False(Directory.Exists(deletedVoiceDir));

        bool ok = curve.TrySave(calPath, out string? error);

        Assert.False(ok, "TrySave must fail rather than resurrecting a deleted voice directory.");
        Assert.NotNull(error);
        Assert.False(Directory.Exists(deletedVoiceDir),
            "TrySave recreated the missing voice directory!");
        Assert.False(File.Exists(calPath));
    }

    // ----------------------------- MEDIUM-5: Streaming WordTimings under holdback/DSP

    private sealed class TimedStreamingSynth : IStreamingSynthesizer
    {
        private readonly int _rate;
        private readonly Func<string, IReadOnlyList<StreamingAudioBlock>> _blocksForChunk;

        public TimedStreamingSynth(int rate, Func<string, IReadOnlyList<StreamingAudioBlock>> blocksForChunk)
        {
            _rate = rate;
            _blocksForChunk = blocksForChunk;
        }

        public int SampleRate => _rate;
        public bool CanStream(SynthesisOptions options) => true;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            _blocksForChunk(text).SelectMany(b => b.Pcm).ToArray();

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var blocks = _blocksForChunk(text);
            foreach (var b in blocks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return b;
            }
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class CapturingSink(int sampleRate) : IAudioSink
    {
        private long _written;
        public int SampleRate { get; } = sampleRate;
        public long WrittenFrames => Volatile.Read(ref _written);
        public long LatencyUsec => 0;

        public void Write(ReadOnlySpan<short> pcm) => Interlocked.Add(ref _written, pcm.Length);
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private static short[] Tone(int samples, int rate = 24000, short amp = 4000)
    {
        var buf = new short[samples];
        for (int i = 0; i < samples; i++)
            buf[i] = (short)(amp * Math.Sin(2.0 * Math.PI * 220.0 * i / rate));
        return buf;
    }

    private static short[] Concat(params short[][] parts) => parts.SelectMany(p => p).ToArray();

    [Fact]
    public async Task Streaming_SpeechSession_WordTimings_do_not_compress_or_drift_under_holdback_stretch_pitch_and_resample()
    {
        const int srcRate = 24000;
        const int dstRate = 44100;
        const double stretch = 1.25;
        const double pitchSemi = 2.0;

        // Chunk 0 ("Alpha bravo charlie.") has two blocks:
        // - Block 0: 14,400 samples (600 ms tone) + 3,600 samples (150 ms trailing silence held in _trailBuf)
        //   Total raw block 0 = 18,000 samples (750 ms).
        //   Words: "Alpha" at raw [0, 4800), "bravo" at raw [12000, 14400) -> expected output time = 12000 / (24000 * 1.25) = 0.400 s.
        // - Block 1: 14,400 samples (600 ms tone).
        //   Word: "charlie" at block-local [4800, 12000) -> chunk raw = 18000 + 4800 = 22800
        //   -> expected output time = 22800 / (24000 * 1.25) = 0.760 s.
        // Chunk 1 ("Delta.") forces keepTrailMs = EdgeSilence.SentenceKeepMs (40 ms) on Chunk 0 via TrimChunkEdges = true!
        int chunksSynthesized = 0;
        var synth = new TimedStreamingSynth(srcRate, chunkText =>
        {
            Interlocked.Increment(ref chunksSynthesized);
            if (chunkText.StartsWith("Alpha", StringComparison.Ordinal))
            {
                return
                [
                    new StreamingAudioBlock(
                        Concat(Tone(14400, srcRate), new short[3600]),
                        srcRate,
                        IsFinal: false,
                        WordTimings:
                        [
                            new WordTiming(0, 5, 0, 4800),
                            new WordTiming(6, 5, 12000, 14400),
                        ]),
                    new StreamingAudioBlock(
                        Tone(14400, srcRate),
                        srcRate,
                        IsFinal: true,
                        WordTimings:
                        [
                            new WordTiming(12, 7, 4800, 12000),
                        ]),
                ];
            }

            return
            [
                new StreamingAudioBlock(
                    Tone(9600, srcRate),
                    srcRate,
                    IsFinal: true,
                    WordTimings: [new WordTiming(0, 5, 0, 8000)]),
            ];
        });

        var sink = new CapturingSink(dstRate);
        const string fullText = "Alpha bravo charlie. Delta.";
        var opts = new SpeechSessionOptions(
            PrimeMs: 0,
            StretchFactor: stretch,
            PitchSemitones: pitchSemi,
            TrimChunkEdges: true,
            TrimLeadingSilence: false,
            // Two explicit runs guarantee chunks.Count == 2 so Chunk 0 engages keepTrailMs = EdgeSilence.SentenceKeepMs (40 ms).
            PlanRuns: _ =>
            [
                new SpeechUtteranceRun(0, 20, new PhononOptions("en_default"), "en", stretch, pitchSemi, 1f, 0, true, false, srcRate),
                new SpeechUtteranceRun(21, 6, new PhononOptions("en_default"), "en", stretch, pitchSemi, 1f, 0, true, false, srcRate),
            ]);

        using var session = new SpeechSession(synth, sink, opts);
        var words = new List<SessionEvent>();
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.WordBoundary)
                lock (words) words.Add(e);
        };

        Assert.True(session.Speak(fullText, new PhononOptions("en_default")));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref chunksSynthesized));

        lock (words)
        {
            Assert.Equal(4, words.Count);
            Assert.Equal(0, words[0].SourceOffset);  // "Alpha"
            Assert.Equal(6, words[1].SourceOffset);  // "bravo"
            Assert.Equal(12, words[2].SourceOffset); // "charlie"
            Assert.Equal(21, words[3].SourceOffset); // "Delta"

            double tAlpha = words[0].AudioSeconds!.Value;
            double tBravo = words[1].AudioSeconds!.Value;
            double tCharlie = words[2].AudioSeconds!.Value;
            double tDelta = words[3].AudioSeconds!.Value;

            Assert.InRange(tAlpha, 0.0, 0.02);
            // Expected exact DSP times: 12000 / (24000 * 1.25) = 0.400s and 22800 / (24000 * 1.25) = 0.760s.
            // Before the fix, trailing holdback + Sonic buffering crushed bravo early (~0.24s) and charlie (~0.47s)!
            Assert.InRange(tBravo, 0.37, 0.43);
            Assert.InRange(tCharlie, 0.73, 0.79);
            Assert.True(tDelta > tCharlie, $"Expected Delta ({tDelta:F3}s) after charlie ({tCharlie:F3}s)");
        }
    }

    [Fact]
    public void StreamingBoundaryPlanner_does_not_duplicate_word_0_when_late_model_timings_arrive_after_untimed_block()
    {
        const string text = "Alpha bravo charlie";
        var map = TextOffsetMap.Identity(text.Length);
        var planner = new StreamingBoundaryPlanner(text, map, sourceBase: 0, chunkStartFrame: 0, sampleRate: 24000);
        var events = new List<BoundaryEvent>();

        // Block 0 arrives WITHOUT word timings -> proportional emits word 0 ("Alpha", offset 0).
        planner.PlanBlock(events, blockStartFrame: 0, blockFrames: 8000, isFinal: false, wordTimings: null);
        Assert.Contains(events, e => e.Kind == BoundaryKind.Word && e.SourceOffset == 0);

        // Block 1 arrives WITH late model timings that include word 0 AND word 1 ("bravo", offset 6).
        planner.PlanBlock(
            events,
            blockStartFrame: 8000,
            blockFrames: 12000,
            isFinal: true,
            wordTimings:
            [
                new WordTiming(0, 5, 0, 2000),
                new WordTiming(6, 5, 2000, 6000),
                new WordTiming(12, 7, 6000, 11000),
            ]);

        var wordEvents = events.Where(e => e.Kind == BoundaryKind.Word).ToList();
        Assert.Equal(1, wordEvents.Count(e => e.SourceOffset == 0));
        Assert.Equal([0, 6, 12], wordEvents.Select(e => e.SourceOffset).ToArray());
        for (int i = 1; i < events.Count; i++)
            Assert.True(events[i].Frame >= events[i - 1].Frame);
    }

    [Fact]
    public void StreamingBoundaryPlanner_does_not_jump_ahead_proportionally_when_late_timing_block_contains_only_already_emitted_word()
    {
        const string text = "Alpha bravo charlie";
        var map = TextOffsetMap.Identity(text.Length);
        var planner = new StreamingBoundaryPlanner(text, map, sourceBase: 0, chunkStartFrame: 0, sampleRate: 24000);
        var events = new List<BoundaryEvent>();

        // Block 0 arrives untimed -> proportional emits word 0 ("Alpha", offset 0).
        planner.PlanBlock(events, blockStartFrame: 0, blockFrames: 8000, isFinal: false, wordTimings: null);
        Assert.Equal([0], events.Where(e => e.Kind == BoundaryKind.Word).Select(e => e.SourceOffset).ToArray());

        // Block 1 arrives with model timing for word 0 only (already emitted). Even when direct caller
        // leaves suppressProportional=false, receiving valid model timings must engage model-timing mode
        // rather than falling back to proportional and emitting word 1 prematurely at block 1's frame.
        planner.PlanBlock(
            events,
            blockStartFrame: 8000,
            blockFrames: 12000,
            isFinal: false,
            wordTimings: [new WordTiming(0, 5, 0, 2000)]);

        // Word 1 must NOT have been emitted proportionally during block 1!
        Assert.Equal([0], events.Where(e => e.Kind == BoundaryKind.Word).Select(e => e.SourceOffset).ToArray());

        // Block 2 delivers true model timings for word 1 ("bravo") and word 2 ("charlie") at frame 24000 / 28000.
        planner.PlanBlock(
            events,
            blockStartFrame: 20000,
            blockFrames: 12000,
            isFinal: true,
            wordTimings:
            [
                new WordTiming(6, 5, 4000, 8000),
                new WordTiming(12, 7, 8000, 11000),
            ]);

        var wordEvents = events.Where(e => e.Kind == BoundaryKind.Word).ToList();
        Assert.Equal([0, 6, 12], wordEvents.Select(e => e.SourceOffset).ToArray());
        Assert.Equal(24000, wordEvents[1].Frame);
        Assert.Equal(28000, wordEvents[2].Frame);
    }

    // ----------------------------- MEDIUM-9: Clean-room Hebrew number coverage

    [Theory]
    [InlineData("0", "ʔˈefes")]
    [InlineData("1", "ʔaχˈat")]
    [InlineData("2", "ʃtˈajim")]
    [InlineData("10", "ʔˈeseʁ")]
    [InlineData("11", "ʔaχˈat ʔesʁˈe")]
    [InlineData("12", "ʃˈtm ʔesʁˈe")]
    [InlineData("19", "teʃˈa ʔesʁˈe")]
    [InlineData("42", "ʔaʁbaʔˈim veʃtˈajim")]
    [InlineData("100", "mˈeʔa")]
    [InlineData("200", "matˈajim")]
    [InlineData("567", "χamˈeʃ meʔˈot ʃiʃˈim veʃˈeva")]
    [InlineData("1000", "ʔˈelef")]
    [InlineData("2000", "ʔalpˈajim")]
    [InlineData("3000", "ʃlˈoʃet ʔalafˈim")]
    [InlineData("10000", "ʔasˈeʁet ʔalafˈim")]
    [InlineData("21000", "ʔesʁˈim veʔeχˈad ʔˈelef")]
    [InlineData("101000", "mˈeʔa veʔeχˈad ʔˈelef")]
    [InlineData("2026", "ʔalpˈajim ʔesʁˈim veʃˈeʃ")]
    [InlineData("12345", "ʃˈnm ʔˈeseʁ ʔˈelef ʃalˈoʃ meʔˈot ʔaʁbaʔˈim veχamˈeʃ")]
    [InlineData("1000000", "miljˈon")]
    [InlineData("2000000", "ʃnˈej miljˈon")]
    [InlineData("1001000", "miljˈon veʔˈelef")]
    [InlineData("1001001", "miljˈon ʔˈelef veʔaχˈat")]
    [InlineData("1001345", "miljˈon ʔˈelef ʃalˈoʃ meʔˈot ʔaʁbaʔˈim veχamˈeʃ")]
    [InlineData("1020500", "miljˈon ʔesʁˈim ʔˈelef veχamˈeʃ meʔˈot")]
    [InlineData("1001001001", "miljˈaʁd miljˈon ʔˈelef veʔaχˈat")]
    [InlineData("-5", "mˈinus χamˈeʃ")]
    [InlineData("-0.0", "ʔˈefes")]
    [InlineData("-0.5", "mˈinus ʔˈefes nekudˈa χamˈeʃ")]
    [InlineData("0.05", "ʔˈefes nekudˈa ʔˈefes χamˈeʃ")]
    [InlineData("3.0", "ʃalˈoʃ")]
    [InlineData("3.14", "ʃalˈoʃ nekudˈa ʔaχˈat ʔˈaʁba")]
    [InlineData("0.5", "ʔˈefes nekudˈa χamˈeʃ")]
    public void PhonikudG2p_clean_room_Hebrew_number_expansion_matches_expected_phonemes(string input, string expected)
    {
        Assert.Equal(expected, PhonikudG2p.Phonemize(input));
    }

    [Fact]
    public void PhonikudG2p_clean_room_Hebrew_number_speller_handles_extreme_scale_bounds_safely()
    {
        // 10^65 (100 vigintillion) is the highest supported triad — must succeed cleanly without IndexOutOfRangeException.
        string maxScale = "1" + new string('0', 65);
        string maxIpa = PhonikudG2p.Phonemize(maxScale);
        Assert.NotEmpty(maxIpa);
        Assert.Contains("mˈeʔa", maxIpa);

        // 10^66 exceeds MaxHebrewNumber — caught cleanly by ExpandText without crashing.
        string overScale = "1" + new string('0', 66);
        _ = PhonikudG2p.Phonemize(overScale);
    }

    // ----------------------------- LOW-9: PiperCatalog.Sanitised hardening

    [Fact]
    public void PiperCatalog_Sanitised_skips_null_entries_without_dropping_valid_voices()
    {
        const string jsonWithNulls = """
        {
          "version": "1",
          "voices": [
            null,
            {
              "id": "en_US-broken-medium",
              "name": "broken",
              "quality": "medium",
              "language": { "code": "en_US", "english": "English", "native": "English", "country": "US" },
              "sampleRate": 22050,
              "licence": { "name": "MIT", "class": "public", "url": "https://example.com" },
              "files": [ null ]
            },
            {
              "id": "en_US-valid-medium",
              "name": "valid",
              "quality": "medium",
              "language": { "code": "en_US", "english": "English", "native": "English", "country": "US" },
              "sampleRate": 22050,
              "licence": { "name": "MIT", "class": "public", "url": "https://example.com" },
              "files": [
                { "name": "en_US-valid-medium.onnx", "url": "https://example.com/a.onnx", "sha256": "aa", "bytes": 10 }
              ]
            }
          ]
        }
        """;

        var catalog = PiperCatalog.TryParse(jsonWithNulls);
        Assert.NotNull(catalog);
        var voice = Assert.Single(catalog!.Voices);
        Assert.Equal("en_US-valid-medium", voice.Id);
    }

    [Fact]
    public void PiperCatalog_Sanitised_rejects_unsafe_voice_ids_and_non_http_urls()
    {
        const string hostile = """
        {
          "version": "1",
          "sharedDependencies": {
            "badSchemeDep": {
              "id": "badSchemeDep",
              "folder": "phonikud",
              "files": [ { "name": "a.onnx", "url": "file:///etc/passwd", "sha256": "aa", "bytes": 10 } ]
            }
          },
          "voices": [
            {
              "id": "../escape",
              "name": "evil",
              "quality": "medium",
              "language": { "code": "en_US", "english": "English", "native": "English", "country": "US" },
              "sampleRate": 22050,
              "licence": { "name": "MIT", "class": "public", "url": "https://example.com" },
              "files": [
                { "name": "a.onnx", "url": "https://example.com/a.onnx", "sha256": "aa", "bytes": 10 }
              ]
            },
            {
              "id": "en_US-fileurl-medium",
              "name": "fileurl",
              "quality": "medium",
              "language": { "code": "en_US", "english": "English", "native": "English", "country": "US" },
              "sampleRate": 22050,
              "licence": { "name": "MIT", "class": "public", "url": "https://example.com" },
              "files": [
                { "name": "en_US-fileurl-medium.onnx", "url": "file:///etc/passwd", "sha256": "aa", "bytes": 10 }
              ]
            }
          ]
        }
        """;

        var catalog = PiperCatalog.TryParse(hostile)!;
        Assert.Empty(catalog.SharedDependencies);
        Assert.Empty(catalog.Voices);
    }

    // ----------------------------- LOW-12: WordPieceTokenizer maxId cap

    [Fact]
    public void WordPieceTokenizer_rejects_excessive_sparse_vocab_id()
    {
        var hostile = new Dictionary<string, int>
        {
            ["[UNK]"] = 0,
            ["giant"] = 5_000_000,
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => new WordPieceTokenizer(hostile));
    }
}
