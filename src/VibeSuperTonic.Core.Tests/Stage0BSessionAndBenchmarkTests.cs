using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class Stage0BSessionAndBenchmarkTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), $"vst-stage0b-core-{Guid.NewGuid():N}");

    public Stage0BSessionAndBenchmarkTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ------------------------------------------------- streaming SpeechSession

    private sealed class StreamingFakeSynth : IStreamingSynthesizer
    {
        private readonly short[][] _blocks;
        private readonly int _rate;
        private readonly ManualResetEventSlim? _gateBlock1;
        public int SampleRate => _rate;
        public int BlocksYielded { get; private set; }
        public bool EnumeratorDisposed { get; private set; }
        public bool CanStreamResult { get; set; } = true;
        public IReadOnlyList<WordTiming>? BatchWordTimings { get; set; }

        public StreamingFakeSynth(int rate, short[][] blocks, ManualResetEventSlim? gateBlock1 = null)
        {
            _rate = rate;
            _blocks = blocks;
            _gateBlock1 = gateBlock1;
        }

        public bool CanStream(SynthesisOptions options) => CanStreamResult;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            _blocks.SelectMany(b => b).ToArray();

        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            new(Synthesize(text, options, cancellationToken), _rate, BatchWordTimings);

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                for (int i = 0; i < _blocks.Length; i++)
                {
                    if (i == 1 && _gateBlock1 is not null)
                        _gateBlock1.Wait(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    BlocksYielded++;
                    await Task.Yield();
                    yield return new StreamingAudioBlock(
                        _blocks[i],
                        _rate,
                        IsFinal: i == _blocks.Length - 1);
                }
            }
            finally
            {
                EnumeratorDisposed = true;
            }
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class ImmediateSink(int sampleRate, Action<long>? onWrite = null) : IAudioSink
    {
        private long _written;
        public int SampleRate { get; } = sampleRate;
        public long WrittenFrames => Volatile.Read(ref _written);
        public long LatencyUsec => 20_000;
        public List<short> Received { get; } = [];

        public void Write(ReadOnlySpan<short> pcm)
        {
            lock (Received) Received.AddRange(pcm.ToArray());
            long total = Interlocked.Add(ref _written, pcm.Length);
            onWrite?.Invoke(total);
        }

        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private static short[] Tone(int samples, short amp = 3000)
    {
        var buf = new short[samples];
        for (int i = 0; i < samples; i++)
            buf[i] = (short)(amp * Math.Sin(2.0 * Math.PI * 220.0 * i / 24000.0));
        return buf;
    }

    [Fact]
    public async Task Streaming_SpeechSession_emits_first_block_before_second_block_finishes_and_advances_boundaries_monotonically()
    {
        using var allowBlock1 = new ManualResetEventSlim(false);
        using var firstAudioWritten = new ManualResetEventSlim(false);

        // Three ~640 ms blocks at 24 kHz (15,360 samples each)
        var blocks = new[] { Tone(15360), Tone(15360), Tone(15360) };
        var synth = new StreamingFakeSynth(24000, blocks, allowBlock1);
        var sink = new ImmediateSink(24000, total =>
        {
            if (total > 0) firstAudioWritten.Set();
        });

        using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(PrimeMs: 0, StretchFactor: 1.0));
        var wordEvents = new List<SessionEvent>();
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.WordBoundary)
                lock (wordEvents) wordEvents.Add(e);
        };

        const string sentence = "One two three four five six seven eight.";
        Assert.True(session.Speak(sentence, new PhononOptions("en_default")));

        // First block MUST reach the audio sink BEFORE block 1 is even unblocked!
        Assert.True(firstAudioWritten.Wait(TimeSpan.FromSeconds(5)),
            "Streaming SpeechSession waited for later blocks instead of playing block 0 immediately.");

        // And LastBoundary must already track an active WordBoundary inside block 0 (progressive boundaries).
        Assert.True(SpinWait.SpinUntil(() => session.LastBoundary is { Kind: BoundaryKind.Word }, TimeSpan.FromSeconds(2)),
            "Expected progressive WordBoundary during block 0.");

        allowBlock1.Set();
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, synth.BlocksYielded);
        Assert.True(synth.EnumeratorDisposed);
        Assert.Equal(15360 * 3, sink.WrittenFrames);

        // Every word emitted once, strictly in source order and non-decreasing audio time.
        lock (wordEvents)
        {
            Assert.Equal(8, wordEvents.Count);
            for (int i = 1; i < wordEvents.Count; i++)
            {
                Assert.True(wordEvents[i].SourceOffset > wordEvents[i - 1].SourceOffset);
                Assert.True(wordEvents[i].AudioSeconds >= wordEvents[i - 1].AudioSeconds);
            }
        }
    }

    [Fact]
    public async Task Streaming_SpeechSession_resamples_and_stretches_with_StreamingChunkPostProcessor_and_cancels_cleanly()
    {
        using var blockGate = new ManualResetEventSlim(false);
        using var firstAudio = new ManualResetEventSlim(false);
        var blocks = new[] { Tone(15360), Tone(15360), Tone(15360) };
        var synth = new StreamingFakeSynth(24000, blocks, blockGate);
        // Sink at 44100 Hz forces stateful Catmull-Rom resampling + Sonic 1.25x stretch.
        var sink = new ImmediateSink(44100, total => { if (total > 0) firstAudio.Set(); });

        using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(PrimeMs: 0, StretchFactor: 1.25));
        Assert.True(session.Speak("Alpha beta gamma delta epsilon.", new PhononOptions("en_default")));
        Assert.True(firstAudio.Wait(TimeSpan.FromSeconds(5)));

        session.Stop();
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(synth.EnumeratorDisposed);
        Assert.Equal(SpeechState.Idle, session.State);
    }

    [Fact]
    public async Task Batch_SpeechSession_forwards_SynthesizeDetailed_WordTimings_through_ChunkPostProcessor()
    {
        var blocks = new[] { Tone(24000) };
        var synth = new StreamingFakeSynth(24000, blocks)
        {
            CanStreamResult = false,
            BatchWordTimings =
            [
                new WordTiming(0, 5, 0, 6000),      // "Hello"
                new WordTiming(6, 5, 18000, 24000), // "world" (deliberately skewed late vs proportional 50%!)
            ],
        };
        var sink = new ImmediateSink(24000);
        using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(PrimeMs: 0));
        var wordEvents = new List<SessionEvent>();
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.WordBoundary)
                lock (wordEvents) wordEvents.Add(e);
        };

        Assert.True(session.Speak("Hello world", new KokoroOptions("af_heart")));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        lock (wordEvents)
        {
            Assert.Equal(2, wordEvents.Count);
            // Proportional placement would place "world" at ~0.55s; exact WordTiming places it at 18000/24000 = 0.75s!
            Assert.Equal(0.0, wordEvents[0].AudioSeconds!.Value, 3);
            Assert.Equal(0.75, wordEvents[1].AudioSeconds!.Value, 3);
        }
    }

    [Fact]
    public void StreamingBoundaryPlanner_is_strictly_monotonic_for_slow_fast_and_empty_chunks()
    {
        const string text = "First second third fourth fifth";
        var map = TextOffsetMap.Identity(text.Length);

        // Slow speech: audio runs 4x longer than initial estimate
        var slowPlanner = new StreamingBoundaryPlanner(text, map, sourceBase: 10, chunkStartFrame: 1000, sampleRate: 24000);
        var events = new List<BoundaryEvent>();
        long cursor = 1000;
        for (int b = 0; b < 10; b++)
        {
            slowPlanner.PlanBlock(events, cursor, 15360, isFinal: b == 9);
            cursor += 15360;
        }

        Assert.Equal(5, events.Count(e => e.Kind == BoundaryKind.Word));
        for (int i = 1; i < events.Count; i++)
            Assert.True(events[i].Frame >= events[i - 1].Frame);

        // Fast speech: ends in one tiny final block
        var fastPlanner = new StreamingBoundaryPlanner(text, map, sourceBase: 0, chunkStartFrame: 0, sampleRate: 24000);
        var fastEvents = new List<BoundaryEvent>();
        fastPlanner.PlanBlock(fastEvents, 0, 4800, isFinal: true);
        Assert.Equal(5, fastEvents.Count(e => e.Kind == BoundaryKind.Word));
        for (int i = 1; i < fastEvents.Count; i++)
            Assert.True(fastEvents[i].Frame >= fastEvents[i - 1].Frame);

        // Zero-audio chunk emits nothing (matches Batch PlanChunk)
        var emptyPlanner = new StreamingBoundaryPlanner(text, map, sourceBase: 0, chunkStartFrame: 0, sampleRate: 24000);
        var emptyEvents = new List<BoundaryEvent>();
        emptyPlanner.PlanBlock(emptyEvents, 0, 0, isFinal: true);
        Assert.Empty(emptyEvents);
    }

    // ---------------------------------- Multi-engine BenchmarkStore & ModelSet

    [Fact]
    public void BenchmarkStore_TrySaveFor_and_LoadFor_store_multiple_engines_and_precisions_without_clobbering()
    {
        string path = Path.Combine(_dir, BenchmarkStore.FileName);
        var rows = new[] { new BenchmarkRow("4", 4, "cpu", 100, 0.25, 3.8, 0.38) };

        var stMachine = new BenchmarkMachine("m1", "cpu", 8, "fp-st", 8, "supertonic:M1", "en", "ac", 2, "supertonic", "fp32");
        var kkFp32Machine = new BenchmarkMachine("m1", "cpu", 8, "fp-kk", 0, "kokoro:af_heart", "en-us", "ac", 2, "kokoro", "fp32");
        var kkInt8Machine = new BenchmarkMachine("m1", "cpu", 8, "fp-kk", 0, "kokoro:af_heart", "en-us", "ac", 2, "kokoro", "int8");

        var stProfile = new BenchmarkProfile(4, "cpu", "2026-12-25T00:00:00Z", stMachine, rows, [], 2.0, 0.05);
        var kkFp32 = new BenchmarkProfile(6, "cpu", "2026-12-25T00:01:00Z", kkFp32Machine, rows, [], 2.0, 0.05);
        var kkInt8 = new BenchmarkProfile(2, "cpu", "2026-12-25T00:02:00Z", kkInt8Machine, rows, [], 2.0, 0.05);

        Assert.True(BenchmarkStore.TrySaveFor(path, stProfile, out var err1), err1);
        Assert.True(BenchmarkStore.TrySaveFor(path, kkFp32, out var err2), err2);
        Assert.True(BenchmarkStore.TrySaveFor(path, kkInt8, out var err3), err3);

        Assert.Equal(4, BenchmarkStore.LoadFor(path, stMachine)!.Threads);
        Assert.Equal(6, BenchmarkStore.LoadFor(path, kkFp32Machine)!.Threads);
        Assert.Equal(2, BenchmarkStore.LoadFor(path, kkInt8Machine)!.Threads);

        // Legacy Load(path) still works cleanly.
        Assert.NotNull(BenchmarkStore.Load(path));
    }

    [Fact]
    public void BenchmarkProfile_StalenessAgainst_checks_precision_and_skips_TotalStep_for_non_diffusion_engines()
    {
        var rows = new[] { new BenchmarkRow("4", 4, "cpu", 100, 0.25, 3.8, 0.38) };
        var measured = new BenchmarkMachine("m1", "cpu", 8, "fp1", 8, "kokoro:af_heart", "en-us", "ac", 2, "kokoro", "fp32");
        var profile = new BenchmarkProfile(4, "cpu", "2026-12-25T00:00:00Z", measured, rows, [], 2.0, 0.05);

        // Different TotalStep does NOT make Kokoro stale.
        Assert.Empty(profile.StalenessAgainst(measured with { TotalStep = 12 }));

        // Different Precision DOES make Kokoro stale.
        var reasons = profile.StalenessAgainst(measured with { Precision = "int8" });
        Assert.Single(reasons);
        Assert.Contains("precision", reasons[0], StringComparison.OrdinalIgnoreCase);

        // Different TotalStep STILL makes Supertonic stale.
        var stMeasured = measured with { Engine = "supertonic" };
        var stProfile = profile with { Machine = stMeasured };
        Assert.Contains(stProfile.StalenessAgainst(stMeasured with { TotalStep = 12 }), r => r.Contains("TotalStep"));
    }

    [Fact]
    public void ModelSet_FingerprintFor_hashes_each_engine_folder_and_ignores_optimized_graphs()
    {
        string models = Path.Combine(_dir, "models");
        Directory.CreateDirectory(Path.Combine(models, "kokoro"));
        File.WriteAllText(Path.Combine(models, "kokoro", "model.onnx"), "weights-v1");
        string fp1 = ModelSet.FingerprintFor(models, VoiceEngine.Kokoro);
        Assert.NotEqual("none", fp1);

        // Adding an .optimized-*.onnx file must NOT change the model fingerprint.
        File.WriteAllText(Path.Combine(models, "kokoro", "model.optimized-x64-abc.onnx"), "cache");
        Assert.Equal(fp1, ModelSet.FingerprintFor(models, VoiceEngine.Kokoro));

        // Changing weight size DOES change the fingerprint.
        File.WriteAllText(Path.Combine(models, "kokoro", "model.onnx"), "weights-v2-longer");
        Assert.NotEqual(fp1, ModelSet.FingerprintFor(models, VoiceEngine.Kokoro));
    }

    // ----------------------------------------- VoiceSampleText & Diagnostics

    [Fact]
    public void VoiceSampleText_returns_hebrew_for_he_IL_and_localized_text_for_other_languages()
    {
        string heSample = VoiceSampleText.ForLanguage("he_IL", tuneTest: false);
        string heTune = VoiceSampleText.ForLanguage("he", tuneTest: true);
        Assert.Contains('ש', heSample);
        Assert.Contains('ק', heTune);
        Assert.NotEqual(VoiceSampleText.DefaultSample, heSample);
        Assert.Contains('א', VoiceSampleText.ForLanguage("yi", tuneTest: true));
        Assert.Equal(VoiceSampleText.DefaultSample, VoiceSampleText.ForLanguage(null));
    }

    [Fact]
    public void Diagnostics_and_Protocol_round_trip_Stage0B_telemetry_fields_via_source_generated_context()
    {
        var tracker = new DiagnosticsTracker();
        tracker.UtteranceStarting("hello");
        tracker.FirstAudio();
        tracker.RecordFirstBlock(145.6);
        tracker.RecordFirstBlock(double.NaN);
        tracker.RecordFirstBlock(-5);

        var snap = tracker.Snapshot(includeSnippet: false);
        snap.Engine = "phonon";
        snap.Precision = "int8";
        snap.ResidentModelMb = 350;
        snap.MaxResidentModelMb = 1500;
        snap.LoadedEngines = "phonon:int8, piper:he_IL-shaul";
        snap.EngineRssMb = 420;
        snap.FirstByteLatencyMs = 180;

        Assert.Equal(145.6, snap.LastFirstBlockMs, 1);
        var rows = DiagnosticsFormat.Rows(snap, DateTime.UtcNow);
        Assert.Contains(rows, r => r.Label == "Engine" && r.Value == "phonon (int8)");
        Assert.Contains(rows, r => r.Label == "Loaded models" && r.Value.Contains("phonon:int8"));
        Assert.Contains(rows, r => r.Label == "Memory" && r.Value.Contains("350 / 1500 MB budget"));
        Assert.Contains(rows, r => r.Label == "Pipeline latency" && r.Value.Contains("146 ms"));

        var statusReply = new Response
        {
            Ok = true,
            Status = new StatusPayload(
                SpeechState.Idle, false, true, "kokoro:af_heart", "en", "0.3.2",
                Engine: "kokoro", Precision: "fp32", ResidentModelMb: 710, MaxResidentModelMb: 1500,
                LoadedEngines: ["kokoro:fp32"]),
            Voices = new VoicesPayload(
                [new VoiceEntry("kokoro:af_heart", "kokoro", "af_heart", true, true, EstimatedRamMb: 710)],
                [], "/tmp/store"),
        };

        string encoded = Protocol.Encode(statusReply);
        var decoded = Protocol.TryDecode<Response>(encoded)!;
        Assert.Equal("fp32", decoded.Status!.Precision);
        Assert.Equal(710, decoded.Status.ResidentModelMb);
        Assert.Equal(1500, decoded.Status.MaxResidentModelMb);
        Assert.Equal(["kokoro:fp32"], decoded.Status.LoadedEngines);
        Assert.Equal(710, decoded.Voices!.Installed[0].EstimatedRamMb);
    }

    // ----------------------------- Stage 0B audit regression tests

    private sealed class StreamingTimingsAndMixedSynth : IStreamingSynthesizer
    {
        public int SampleRate
        {
            get
            {
                Interlocked.Increment(ref SampleRateAccessCount);
                return 44100;
            }
        }
        public int SampleRateAccessCount;

        public bool CanStream(SynthesisOptions options) => options is PhononOptions;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            SynthesizeDetailed(text, options, cancellationToken).Pcm;

        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
        {
            if (options is KokoroOptions)
            {
                return new SynthesisResult(
                    Tone(24000),
                    24000,
                    [new WordTiming(0, Math.Min(text.Length, 5), 12000, 24000)]);
            }
            return new SynthesisResult(Tone(22050), 44100, WordTimings: null);
        }

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Block 0: 300 ms of pure silence + WordTiming for word 0!
            // With TrimLeadingSilence = true, StreamingChunkPostProcessor holds block 0 (outPcm = []).
            await Task.Yield();
            yield return new StreamingAudioBlock(
                new short[7200],
                24000,
                IsFinal: false,
                WordTimings: [new WordTiming(0, 5, 1000, 5000)]);

            // Block 1: 500 ms of tone + WordTiming for word 1.
            await Task.Yield();
            yield return new StreamingAudioBlock(
                Tone(12000),
                24000,
                IsFinal: true,
                WordTimings: [new WordTiming(6, 5, 2000, 10000)]);
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task Streaming_SpeechSession_preserves_WordTimings_held_across_lead_silence_and_supports_mixed_streaming_and_batch_runs()
    {
        var synth = new StreamingTimingsAndMixedSynth();
        var sink = new ImmediateSink(44100);
        var words = new List<SessionEvent>();

        // 1. Lead silence holds block 0 -> word 0 timing must NOT be dropped when block 1 releases audio!
        var opts = new SpeechSessionOptions(PrimeMs: 0, TrimLeadingSilence: true);
        using (var session = new SpeechSession(synth, sink, opts))
        {
            session.Emitted += e =>
            {
                if (e.Kind == SessionEventKind.WordBoundary)
                    lock (words) words.Add(e);
            };
            Assert.True(session.Speak("Alpha bravo", new PhononOptions("en_default")));
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }

        lock (words)
        {
            Assert.Equal(2, words.Count);
            Assert.Equal(0, words[0].SourceOffset);
            Assert.Equal(6, words[1].SourceOffset);
            Assert.True(words[1].AudioSeconds >= words[0].AudioSeconds);
        }
        Assert.Equal(0, Volatile.Read(ref synth.SampleRateAccessCount));

        // 2. Mixed streaming (Phonon 24 kHz) + batch Kokoro (24 kHz + WordTimings) + batch Supertonic (44.1 kHz) in ONE utterance!
        var mixedWords = new List<SessionEvent>();
        const string mixedText = "Alpha bravo. Gamma. Delta.";
        var mixedOpts = new SpeechSessionOptions(
            PrimeMs: 0,
            TrimLeadingSilence: false,
            PlanRuns: _ =>
            [
                new SpeechUtteranceRun(0, 13, new PhononOptions("en_default"), "en", 1.0, 0, 1f, 0, false, false, 24000),
                new SpeechUtteranceRun(13, 7, new KokoroOptions("af_heart"), "en", 1.0, 0, 1f, 0, false, false, 24000),
                new SpeechUtteranceRun(20, 6, new SupertonicOptions("M1", "en"), "en", 1.0, 0, 1f, 0, false, false, 44100),
            ]);

        var mixedSink = new ImmediateSink(44100);
        using (var session2 = new SpeechSession(synth, mixedSink, mixedOpts))
        {
            session2.Emitted += e =>
            {
                if (e.Kind == SessionEventKind.WordBoundary)
                    lock (mixedWords) mixedWords.Add(e);
            };
            Assert.True(session2.Speak(mixedText, new PhononOptions("en_default")));
            await session2.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(mixedSink.WrittenFrames > 44100, "Expected combined resampled audio from all three runs.");
        lock (mixedWords)
        {
            Assert.True(mixedWords.Count >= 4);
            for (int i = 1; i < mixedWords.Count; i++)
            {
                Assert.True(mixedWords[i].SourceOffset >= mixedWords[i - 1].SourceOffset);
                Assert.True(mixedWords[i].AudioSeconds >= mixedWords[i - 1].AudioSeconds);
            }
        }
    }

    private sealed class ThrowingDisposeStreamSynth : IStreamingSynthesizer
    {
        public int SampleRate => 24000;
        public bool DisposeAsyncCalled { get; private set; }
        public bool CanStream(SynthesisOptions options) => true;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => [];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }

        public IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            new FaultingEnumerable(this);

        private sealed class FaultingEnumerable(ThrowingDisposeStreamSynth owner) : IAsyncEnumerable<StreamingAudioBlock>
        {
            public IAsyncEnumerator<StreamingAudioBlock> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
                new FaultingEnumerator(owner);
        }

        private sealed class FaultingEnumerator(ThrowingDisposeStreamSynth owner) : IAsyncEnumerator<StreamingAudioBlock>
        {
            private int _step;
            public StreamingAudioBlock Current { get; private set; } = null!;

            public ValueTask<bool> MoveNextAsync()
            {
                if (_step++ == 0)
                {
                    Current = new StreamingAudioBlock(Tone(4800), 24000, IsFinal: false);
                    return ValueTask.FromResult(true);
                }
                throw new InvalidOperationException("primary streaming synthesis failure");
            }

            public ValueTask DisposeAsync()
            {
                owner.DisposeAsyncCalled = true;
                throw new IOException("secondary dispose failure that must not mask primary error");
            }
        }
    }

    [Fact]
    public async Task Streaming_SpeechSession_reports_primary_error_when_stream_throws_mid_block_even_if_dispose_throws()
    {
        var synth = new ThrowingDisposeStreamSynth();
        var sink = new ImmediateSink(24000);
        var errors = new List<string>();

        using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(PrimeMs: 0));
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.Error && e.Message is not null)
                lock (errors) errors.Add(e.Message);
        };

        Assert.True(session.Speak("Alpha bravo", new PhononOptions("en_default")));
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(synth.DisposeAsyncCalled);
        Assert.Equal(SpeechState.Idle, session.State);
        var err = Assert.Single(errors);
        Assert.Contains("primary streaming synthesis failure", err);
    }

    [Fact]
    public void ModelSet_FingerprintFor_ignores_path_traversal_voice_ids()
    {
        string models = Path.Combine(_dir, "models-sec");
        string escaped = Path.Combine(models, "escaped");
        Directory.CreateDirectory(escaped);
        File.WriteAllText(Path.Combine(escaped, "secret.onnx"), "secret-weights");
        Directory.CreateDirectory(Path.Combine(models, "piper"));

        // Must NOT traverse out of models/piper/ to fingerprint models/escaped/!
        Assert.Equal("none", ModelSet.FingerprintFor(models, VoiceEngine.Piper, "piper:../escaped"));
        Assert.Equal("none", ModelSet.FingerprintFor(models, VoiceEngine.Piper, "piper:/etc"));
    }
}
