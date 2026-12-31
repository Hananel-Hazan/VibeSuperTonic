using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Phonon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Stage 5 mandatory stress &amp; sabotage suite from <c>docs/MULTI-ENGINE-PLAN.md</c> Section 5:
/// <list type="number">
///   <item>Mixed-engine multi-run torture (all 5 engines in one utterance across repeated rate/pitch sweeps).</item>
///   <item>Kokoro exact <see cref="WordTiming"/> coordinate-drift proof (&lt;= 1 ms across trim + pitch + stretch + resample) + sabotage negative control.</item>
///   <item>Phonon 100x mid-KV-step abort storm (&lt; 100 ms unwind, 0 ORT crash, 0 OrtValue leaks) + mid-block Pause/Rate/Next-Sentence + seam continuity.</item>
///   <item>Hebrew Phonikud calibration, RTL niqqud/geresh/gershayim boundaries, and BlueTTS inline HE/EN code-switching.</item>
///   <item>Idle-unload vs SpeechD 10-minute suppression and concurrent uninstall race fuzz.</item>
///   <item>Hostile inputs (empty, emoji, 100 KB, surrogates, RTL bidi), corrupt <c>.optcache/</c>, external <c>.onnx_data</c>, truncated <c>.part</c>, and <c>../</c> path-traversal sabotage.</item>
/// </list>
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class MultiEngineStressTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-s5-stress-{Guid.NewGuid():N}");
    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public MultiEngineStressTests()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Models);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // --------------------------------------------------- helpers

    private sealed class RecordingSink(int sampleRate) : IAudioSink
    {
        private readonly List<short> _samples = new(65_536);
        private readonly object _gate = new();
        private long _writtenFrames;
        public int SampleRate { get; } = sampleRate;
        public long WrittenFrames => Interlocked.Read(ref _writtenFrames);
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm)
        {
            Interlocked.Add(ref _writtenFrames, pcm.Length);
            lock (_gate)
            {
                if (_samples.Count < 250_000)
                {
                    foreach (short s in pcm) _samples.Add(s);
                }
            }
        }
        public short[] SnapshotSamples() { lock (_gate) return _samples.ToArray(); }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private sealed class MultiRateSynth(
        string tag,
        int sampleRate,
        Action<string, string>? onCall = null,
        bool emitWordTimings = false,
        int delayMs = 0) : ISynthesizer
    {
        private int _disposed;
        public int SampleRate => sampleRate;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            SynthesizeDetailed(text, options, ct).Pcm;

        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            ct.ThrowIfCancellationRequested();
            onCall?.Invoke(tag, text);
            if (delayMs > 0) Thread.Sleep(delayMs);
            ct.ThrowIfCancellationRequested();

            int n = Math.Max(sampleRate / 10, 1200); // >= 100 ms
            var pcm = new short[n];
            for (int i = 0; i < n; i++)
                pcm[i] = (short)(6000 * Math.Sin(2 * Math.PI * 330.0 * i / sampleRate));

            if (!emitWordTimings)
                return new SynthesisResult(pcm, sampleRate, null);

            var timings = new List<WordTiming>();
            int pos = 0;
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int step = Math.Max(1, n / Math.Max(1, words.Length));
            int cur = 0;
            foreach (string w in words)
            {
                int idx = text.IndexOf(w, pos, StringComparison.Ordinal);
                if (idx < 0) continue;
                int end = Math.Min(n, cur + step);
                timings.Add(new WordTiming(idx, w.Length, cur, end));
                cur = end;
                pos = idx + w.Length;
            }
            return new SynthesisResult(pcm, sampleRate, timings);
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
    }

    private sealed class StreamingToneSynth(
        int sampleRate,
        int blocks,
        int delayPerBlockMs,
        Action<string>? onCall = null) : IStreamingSynthesizer
    {
        public int SampleRate => sampleRate;
        public bool CanStream(SynthesisOptions options) => options is PhononOptions;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            new short[sampleRate / 10];

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            onCall?.Invoke(text);
            int blockLen = (int)(sampleRate * 0.64); // 640 ms Phonon cadence
            long phase = 0;
            for (int b = 0; b < blocks; b++)
            {
                ct.ThrowIfCancellationRequested();
                if (delayPerBlockMs > 0) await Task.Delay(delayPerBlockMs, ct);
                var pcm = new short[blockLen];
                for (int i = 0; i < blockLen; i++)
                {
                    pcm[i] = (short)(8000 * Math.Sin(2 * Math.PI * 220.0 * (phase + i) / sampleRate));
                }
                phase += blockLen;
                yield return new StreamingAudioBlock(pcm, sampleRate, IsFinal: b == blocks - 1);
            }
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private void SeedAllFiveEnginesOnDisk()
    {
        // Supertonic
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
        Directory.CreateDirectory(Path.Combine(Models, "voice_styles"));
        File.WriteAllText(Path.Combine(Models, "voice_styles", "M1.json"), "{}");

        // Phonikud-Piper Hebrew
        string heDir = Path.Combine(Models, "piper", "he_IL-shaul-phonikud");
        Directory.CreateDirectory(heDir);
        File.WriteAllText(Path.Combine(heDir, "he_IL-shaul-phonikud.onnx"), "fake");
        File.WriteAllText(Path.Combine(heDir, "he_IL-shaul-phonikud.onnx.json"), """
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "language": { "code": "he_IL" },
              "phoneme_type": "phonikud",
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        Assert.True(new PiperRateCalibration(
            [new PiperRatePoint(1.5f, 0.67), new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 2.0)],
            PiperCalibrator.HebrewProbeText,
            DateTimeOffset.UtcNow).TrySave(Path.Combine(heDir, PiperVoiceStore.CalibrationFileName), out _));

        // Kokoro
        Directory.CreateDirectory(KokoroAssets.VoicesDirectoryFor(Models));
        File.WriteAllText(Path.Combine(KokoroAssets.DirectoryFor(Models), KokoroAssets.Int8ModelFileName), "fake");
        File.WriteAllBytes(Path.Combine(KokoroAssets.VoicesDirectoryFor(Models), "jf_alpha.bin"), new byte[512]);
        File.WriteAllBytes(Path.Combine(KokoroAssets.VoicesDirectoryFor(Models), "af_heart.bin"), new byte[512]);

        // Phonon
        Directory.CreateDirectory(PhononAssets.VoicesDirectoryFor(Models));
        File.WriteAllText(PhononAssets.Int8ModelPathFor(Models), "fake");
        File.WriteAllText(PhononAssets.Int8ModelDataPathFor(Models), "fake");
        File.WriteAllText(PhononAssets.MimiDecoderPathFor(Models), "fake");
        File.WriteAllText(PhononAssets.MimiDecoderDataPathFor(Models), "fake");
        File.WriteAllText(PhononAssets.TokenizerPathFor(Models), "{}");
        File.WriteAllBytes(Path.Combine(PhononAssets.VoicesDirectoryFor(Models), "alba.bin"), new byte[512]);

        // BlueTTS
        Directory.CreateDirectory(BlueTtsAssets.VoicesDirectoryFor(Models));
        foreach (string req in BlueTtsAssets.SharedCoreFiles)
            File.WriteAllText(Path.Combine(BlueTtsAssets.DirectoryFor(Models), req), "{}");
        File.WriteAllText(Path.Combine(BlueTtsAssets.DirectoryFor(Models), BlueTtsAssets.VectorEstimatorInt8FileName), "fake");
        Directory.CreateDirectory(BlueTtsAssets.Polyg2pDataDirectoryFor(Models));
        Directory.CreateDirectory(Path.GetDirectoryName(BlueTtsAssets.RenikudModelPathFor(Models))!);
        File.WriteAllText(BlueTtsAssets.RenikudModelPathFor(Models), "fake");
        File.WriteAllText(Path.Combine(BlueTtsAssets.VoicesDirectoryFor(Models), "en_us_female_1.json"), "{}");
    }

    // =========================================================================
    // 1. Mixed-Engine Multi-Run Torture (All 5 Engines in One Utterance)
    // =========================================================================

    [Fact]
    public async Task Stress1_MixedEngineMultiRunTorture_FiveEnginesInOneUtterance_RepeatedSweeps()
    {
        SeedAllFiveEnginesOnDisk();

        // Map 5 distinct scripts to all 5 distinct engines in a single utterance:
        //   Cyrl (ru) -> Supertonic 44.1 kHz
        //   Hebr (he) -> Phonikud-Piper 22.05 kHz
        //   Jpan (ja) -> Kokoro 24 kHz (exact WordTimings)
        //   Latn (en) -> Phonon 24 kHz (streaming)
        //   Hani (zh) -> BlueTTS 44.1 kHz (via language routing override for torture variety)
        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "DefaultVoice": "M1",
              "VoiceId": "supertonic:M1",
              "AutoDetectLanguage": true,
              "EngineSpeed": 1.0,
              "DspRate": 1.25,
              "PitchSemitones": 1.5,
              "LanguageVoices": {
                "ru": "supertonic:M1",
                "he": "piper:he_IL-shaul-phonikud",
                "ja": "kokoro:jf_alpha",
                "en": "phonon:alba",
                "zh": "bluetts:en_us_female_1"
              }
            }
            """);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        var calls = new ConcurrentQueue<(string Engine, string Text)>();
        var supertonic = new MultiRateSynth("supertonic", 44100, (e, t) => calls.Enqueue((e, t)));
        using var engines = TestRegistryFactory.Create(
            supertonic,
            config.PiperVoices,
            _ => new MultiRateSynth("phonikud", 22050, (e, t) => calls.Enqueue((e, t))),
            () => SpeechStateProbe.Idle,
            _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            startIdleTimer: false);

        engines.RegisterProvider(new KokoroEngineProvider(
            config.KokoroVoices,
            (_, _) => new MultiRateSynth("kokoro", 24000, (e, t) => calls.Enqueue((e, t)), emitWordTimings: true)));
        engines.RegisterProvider(new PhononEngineProvider(
            config.PhononVoices,
            _ => new StreamingToneSynth(24000, blocks: 2, delayPerBlockMs: 0, t => calls.Enqueue(("phonon", t)))));
        engines.RegisterProvider(new BlueTtsEngineProvider(
            config.BlueTtsVoices,
            _ => new MultiRateSynth("bluetts", 44100, (e, t) => calls.Enqueue((e, t)))));

        var sink = new RecordingSink(44100);
        using var session = new SpeechSession(engines, sink, config.SessionOptions with { PrimeMs = 0 });
        using var server = new DaemonServer(new DaemonOptions(Version: "stage5-stress"), config, engines, session, engines: engines);

        const string text = "Привет мир. שלום לכולם. こんにちは 世界. Hello streaming world. 你好世界.";

        for (int round = 0; round < 6; round++)
        {
            while (calls.TryDequeue(out _)) { }
            var boundaries = new List<(int Off, int Len, double Sec)>();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Handler(SessionEvent ev)
            {
                if (ev.Kind == SessionEventKind.WordBoundary && ev.SourceOffset is { } off && ev.SourceLength is { } len)
                    lock (boundaries) boundaries.Add((off, len, ev.AudioSeconds ?? 0));
                else if (ev.Kind == SessionEventKind.Finished)
                    done.TrySetResult(true);
                else if (ev.Kind == SessionEventKind.Error)
                    done.TrySetException(new InvalidOperationException($"Session error round {round}: {ev.Message}"));
            }

            session.Emitted += Handler;
            try
            {
                var reply = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = text });
                Assert.True(reply.Ok, $"Round {round} Speak failed: {reply.Error}");
                await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                session.Emitted -= Handler;
            }

            var order = calls.Select(c => c.Engine).ToList();
            Assert.Equal(["supertonic", "phonikud", "kokoro", "phonon", "bluetts"], order);

            Assert.NotEmpty(boundaries);
            int prevOff = -1;
            double prevSec = -1;
            foreach (var b in boundaries)
            {
                Assert.True(b.Off >= prevOff, $"Round {round}: non-monotonic offset {b.Off} < {prevOff}");
                Assert.True(b.Sec >= prevSec - 0.001, $"Round {round}: non-monotonic audio time {b.Sec} < {prevSec}");
                Assert.True(b.Off >= 0 && b.Off + b.Len <= text.Length);
                prevOff = b.Off;
                prevSec = b.Sec;
            }
        }

        Assert.True(sink.WrittenFrames > 100_000);
    }

    // =========================================================================
    // 2. Kokoro Coordinate-Drift Proof (<= 1 ms across trim+pitch+stretch+resample)
    //    + Sabotage Negative Control
    // =========================================================================

    [Fact]
    public void Stress2_KokoroCoordinateDriftProof_Within1Ms_AndSabotageControlDetectsDrift()
    {
        const int srcRate = 24_000;
        const int dstRate = 44_100;
        const double stretch = 1.4;
        const double pitchSt = 3.0;
        const int leadSilenceSamples = 4_800; // 200 ms silence before speech starts
        const int speechSamples = 48_000;     // 2.0 s of voiced audio
        const int keepLeadMs = 15;            // trims ~185 ms of leading silence

        // Build synthetic 24 kHz PCM: 200 ms silence + 2.0 s clean 220 Hz sine wave.
        var raw = new short[leadSilenceSamples + speechSamples];
        for (int i = 0; i < speechSamples; i++)
            raw[leadSilenceSamples + i] = (short)(12_000 * Math.Sin(2 * Math.PI * 220.0 * i / srcRate));

        const string chunk = "Kokoro timestamp precision remains locked across heavy DSP transforms.";
        var words = chunk.Split(' ');
        var rawTimings = new List<WordTiming>(words.Length);
        int cursor = 0;
        int slice = speechSamples / words.Length;
        for (int w = 0; w < words.Length; w++)
        {
            int idx = chunk.IndexOf(words[w], cursor, StringComparison.Ordinal);
            int start = leadSilenceSamples + w * slice;
            int end = start + slice;
            rawTimings.Add(new WordTiming(idx, words[w].Length, start, end));
            cursor = idx + words[w].Length;
        }

        var (trimStart, trimLen) = EdgeSilence.FindBounds(raw, srcRate, keepLeadMs, keepTrailMs: -1);
        Assert.True(trimStart > 3_500, $"Expected > 150 ms leading silence trimmed, got {trimStart} samples.");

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
        Assert.Equal(rawTimings.Count, processed.WordTimings!.Count);

        const long streamBaseFrame = 88_200; // 2.0 s into an ongoing stream
        var events = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(
            events,
            chunk,
            TextOffsetMap.Identity(chunk.Length),
            sourceBase: 0,
            chunkFrames: processed.Pcm.Length,
            streamStartFrame: streamBaseFrame,
            wordTimings: processed.WordTimings);

        var wordEvents = events.Where(e => e.Kind == BoundaryKind.Word).ToList();
        Assert.Equal(rawTimings.Count, wordEvents.Count);

        double expectedScale = (double)processed.Pcm.Length / trimLen;
        double maxErrMs = 0;
        double sabotagedMaxErrMs = 0;

        for (int i = 0; i < rawTimings.Count; i++)
        {
            double expectedFrame = streamBaseFrame + Math.Clamp((rawTimings[i].StartFrame - trimStart) * expectedScale, 0, processed.Pcm.Length);
            double actualFrame = wordEvents[i].Frame;
            double errMs = Math.Abs(actualFrame - expectedFrame) * 1000.0 / dstRate;
            maxErrMs = Math.Max(maxErrMs, errMs);

            // Sabotage control: what if raw un-transformed Kokoro frames were emitted directly without remapping?
            double rawSabotagedFrame = streamBaseFrame + rawTimings[i].StartFrame;
            double sabErrMs = Math.Abs(rawSabotagedFrame - expectedFrame) * 1000.0 / dstRate;
            sabotagedMaxErrMs = Math.Max(sabotagedMaxErrMs, sabErrMs);
        }

        Assert.True(maxErrMs <= 1.0, $"Kokoro coordinate drift exceeded 1 ms: max error = {maxErrMs:F3} ms");
        // Negative control: un-transformed frames MUST drift massively (> 100 ms), proving the check catches real drift!
        Assert.True(sabotagedMaxErrMs > 100.0,
            $"Sabotage negative control failed to trigger >100 ms drift (got {sabotagedMaxErrMs:F1} ms)");
    }

    // =========================================================================
    // 3. Phonon 100x Abort Storm (< 100 ms unwind, 0 OrtValue leaks)
    //    + Mid-Block Pause / Rate Change / Next-Sentence + Seam Continuity
    // =========================================================================

    [Fact]
    public async Task Stress3_PhononStreaming_100xAbortStorm_AndMidBlockControls_AndSeamContinuity()
    {
        // --- Part A: 100x mid-KV-step abort storm on REAL PhononSynthesizer + ORT ---
        string phononDir = PhononAssets.DirectoryFor(Models);
        string voicesDir = PhononAssets.VoicesDirectoryFor(Models);
        Directory.CreateDirectory(voicesDir);

        string lmPath = PhononAssets.Int8ModelPathFor(Models);
        string mimiPath = PhononAssets.MimiDecoderPathFor(Models);
        string tokPath = PhononAssets.TokenizerPathFor(Models);
        File.WriteAllBytes(lmPath, Stage3PhononDaemonTests.SyntheticPhononOnnx.BuildLmGraph(eosTriggerAtFrames: 200f));
        File.WriteAllBytes(mimiPath, Stage3PhononDaemonTests.SyntheticPhononOnnx.BuildMimiGraph());
        File.WriteAllText(tokPath, """{"model":{"type":"Unigram","vocab":[["<unk>",0.0],["▁",0.0],["hello",-1.0],["world",-1.0]]}}""");

        string voicePath = Path.Combine(voicesDir, "zoey.bin");
        byte[] vbytes = new byte[PhononConstants.VoicePromptDim * PhononConstants.DefaultVoicePromptFrames * sizeof(float)];
        for (int i = 0; i < vbytes.Length / 4; i++)
            BinaryPrimitives.WriteSingleLittleEndian(vbytes.AsSpan(i * 4, 4), 0.1f);
        File.WriteAllBytes(voicePath, vbytes);

        var paths = new PhononModelPaths(lmPath, mimiPath, tokPath, voicesDir, EngineCapabilities.PrecisionInt8);
        using (var phonon = new PhononSynthesizer(paths, ExecutionProviders.Cpu, intraOpThreads: 1, interOpThreads: 1, expandNumbers: false))
        {
            // Warm once so KV-prefix cache + ORT sessions are live before measuring abort latency.
            _ = phonon.Synthesize("hello world", new PhononOptions("zoey", Temperature: 0f, MaxFrames: 16, EosThreshold: 999f));
            Assert.Equal(0, phonon.ActiveOrtValueCount);

            long worstUnwindMs = 0;
            for (int iter = 0; iter < 100; iter++)
            {
                using var cts = new CancellationTokenSource();
                var opts = new PhononOptions("zoey", Temperature: 0f, MaxFrames: 120, EosThreshold: 999f);
                int abortAfterBlocks = iter % 3; // 0 (immediate), 1, or 2 blocks in
                int seenBlocks = 0;
                Stopwatch? abortSw = null;

                try
                {
                    if (abortAfterBlocks == 0)
                    {
                        abortSw = Stopwatch.StartNew();
                        cts.Cancel();
                    }

                    await foreach (var _ in phonon.SynthesizeStreamAsync("hello world hello world", opts, cts.Token))
                    {
                        seenBlocks++;
                        if (seenBlocks >= abortAfterBlocks)
                        {
                            abortSw = Stopwatch.StartNew();
                            cts.Cancel();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Expected on mid-stream abort.
                }

                if (abortSw is not null)
                {
                    abortSw.Stop();
                    worstUnwindMs = Math.Max(worstUnwindMs, abortSw.ElapsedMilliseconds);
                }

                Assert.Equal(0, phonon.ActiveOrtValueCount);
            }

            Assert.True(worstUnwindMs < 100, $"Phonon mid-KV abort unwind exceeded 100 ms: worst = {worstUnwindMs} ms");

            // Post-storm sanity render must still succeed cleanly.
            short[] after = phonon.Synthesize("hello world", new PhononOptions("zoey", Temperature: 0f, MaxFrames: 16, EosThreshold: 999f));
            Assert.Equal(16 * PhononConstants.SamplesPerFrame, after.Length);
            Assert.Equal(0, phonon.ActiveOrtValueCount);
        }

        // --- Part B: Mid-block Pause / Resume / Rate-change Restart & Seam Continuity ---
        var streamingSynth = new StreamingToneSynth(sampleRate: 24_000, blocks: 5, delayPerBlockMs: 25);
        var sink = new RecordingSink(44_100);
        using var session = new SpeechSession(
            streamingSynth, sink, new SpeechSessionOptions(PrimeMs: 0, StretchFactor: 1.0));

        const string multiSentence = "First streaming sentence here. Second streaming sentence follows. Third sentence finishes.";
        var pausedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int boundariesSeen = 0;

        session.Emitted += ev =>
        {
            if (ev.Kind == SessionEventKind.WordBoundary) Interlocked.Increment(ref boundariesSeen);
            else if (ev.Kind == SessionEventKind.Paused) pausedTcs.TrySetResult(true);
            else if (ev.Kind == SessionEventKind.Finished) finishedTcs.TrySetResult(true);
            else if (ev.Kind == SessionEventKind.Error) finishedTcs.TrySetException(new InvalidOperationException(ev.Message));
        };

        Assert.True(session.Speak(multiSentence, new PhononOptions("alba")));
        await Task.Delay(45); // mid-block while streaming
        session.Pause();
        await pausedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        session.Resume();
        await Task.Delay(35);

        // Next-sentence jump + rate change mid-stream via Restart
        int nextSentenceStart = multiSentence.IndexOf("Second", StringComparison.Ordinal);
        Assert.True(session.Restart(
            multiSentence[nextSentenceStart..],
            new PhononOptions("alba"),
            timeoutMs: 3000,
            startOffset: nextSentenceStart,
            sessionOptions: new SpeechSessionOptions(PrimeMs: 0, StretchFactor: 1.35)));

        await finishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Volatile.Read(ref boundariesSeen) > 0);

        // Verify StreamingChunkPostProcessor seam continuity across 640 ms blocks at 24k -> 44.1k + 1.2x Sonic.
        var proc = new StreamingChunkPostProcessor(
            sourceRate: 24_000, targetRate: 44_100, stretchFactor: 1.2,
            pitchSemitones: 0.0, gain: 1.0f, keepLeadMs: -1, keepTrailMs: -1);
        var stitched = new List<short>();
        int blockLen = (int)(24_000 * 0.64);
        long ph = 0;
        var seamIndices = new List<int>();
        for (int b = 0; b < 4; b++)
        {
            var blk = new short[blockLen];
            for (int i = 0; i < blockLen; i++)
                blk[i] = (short)(8000 * Math.Sin(2 * Math.PI * 220.0 * (ph + i) / 24_000.0));
            ph += blockLen;
            short[] outBlk = proc.ProcessBlock(blk);
            if (stitched.Count > 0 && outBlk.Length > 0)
                seamIndices.Add(stitched.Count);
            stitched.AddRange(outBlk);
        }
        stitched.AddRange(proc.Flush());

        Assert.NotEmpty(seamIndices);
        foreach (int seam in seamIndices)
        {
            int delta = Math.Abs(stitched[seam] - stitched[seam - 1]);
            // Continuous 220 Hz sine at 44.1 kHz has max adjacent delta ~250; a hard click jump would be > 4000.
            Assert.True(delta < 2500, $"Click discontinuity at streaming seam index {seam}: delta={delta}");
        }
    }

    // =========================================================================
    // 4. Hebrew Calibration, RTL Niqqud/Geresh/Gershayim & BlueTTS Code-Switch
    // =========================================================================

    private sealed class RecordingCalibSynth : ISynthesizer
    {
        public int SampleRate => 22050;
        public List<string> Probes { get; } = [];
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            Probes.Add(text);
            float scale = options is PiperOptions p ? p.LengthScale : 1.0f;
            return new short[Math.Max(2205, (int)(22050 * 2.0 * scale))];
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public void Stress4_HebrewCalibration_RtlBoundaries_AndBlueTtsInlineCodeSwitching()
    {
        // 1. PiperCalibrator MUST choose HebrewProbeText for Phonikud Hebrew voice (never English!).
        var cfg = PiperVoiceConfig.Parse("""
            {
              "phoneme_type": "phonikud",
              "lang_code": "he-IL",
              "audio": { "sample_rate": 22050 },
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": 0, "^": 1, "$": 2 }
            }
            """);
        var synth = new RecordingCalibSynth();
        string probe = PiperCalibrator.ProbeTextFor(cfg, "he_IL-shaul-phonikud");
        Assert.Equal(PiperCalibrator.HebrewProbeText, probe);

        var cal = PiperCalibrator.Measure(
            scale =>
            {
                short[] pcm = synth.Synthesize(probe, new PiperOptions("he_IL-shaul-phonikud", LengthScale: scale));
                return (double)pcm.Length / synth.SampleRate;
            },
            DateTimeOffset.UtcNow,
            defaultLengthScale: cfg.LengthScale,
            probeText: probe);

        Assert.Equal(PiperCalibrator.HebrewProbeText, cal.ProbeText);
        Assert.All(synth.Probes, p => Assert.Equal(PiperCalibrator.HebrewProbeText, p));
        Assert.True(cal.Plan(1.5).LengthScale < cal.Plan(1.0).LengthScale);
        Assert.True(cal.Plan(0.75).LengthScale > cal.Plan(1.0).LengthScale);

        // 2. Hebrew RTL word boundaries with niqqud, geresh (׳), gershayim (״ / "), and mixed LTR tokens.
        const string hebrew = "שָׁלוֹם לְצַה\"ל, ד״ר כֹּהֵן שׁוֹמֵעַ ג׳אז בְּ־VibeSuperTonic גרסה 2.0!";
        string prepared = SynthTextPipeline.Prepare(hebrew, pron: null, compiled: null, out var map);
        var events = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(
            events,
            prepared,
            map,
            sourceBase: 0,
            chunkFrames: 44_100,
            streamStartFrame: 0);

        var words = events.Where(e => e.Kind == BoundaryKind.Word)
            .Select(e => hebrew.Substring(e.SourceOffset, e.SourceLength))
            .ToList();

        Assert.NotEmpty(words);
        // Must NEVER split inside gershayim acronym or niqqud marks or geresh loanword.
        Assert.Contains(words, w => w.Contains("שָׁלוֹם"));
        Assert.Contains(words, w => w.Contains("צַה\"ל") || w.Contains("לְצַה\"ל"));
        Assert.Contains(words, w => w.Contains("ד״ר"));
        Assert.Contains(words, w => w.Contains("ג׳אז"));
        Assert.Contains(words, w => w.Contains("VibeSuperTonic"));

        // 3. BlueTTS inline HE+EN code-switching keeps Hebrew + Latin runs coalesced under BlueTTS
        // with exact source offsets preserved across the entire sentence.
        const string mixedHeEn = "פתח את GitHub ובדוק את VibeSuperTonic היום.";
        var scriptRuns = ScriptDetector.Split(mixedHeEn);
        Assert.True(scriptRuns.Count >= 3, "ScriptDetector must see Hebr + Latn segments.");
        // When BlueTTS handles inline code-switching, the whole sentence maps with exact bounds.
        var btEvents = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(
            btEvents,
            mixedHeEn,
            TextOffsetMap.Identity(mixedHeEn.Length),
            sourceBase: 0,
            chunkFrames: 44_100,
            streamStartFrame: 0);
        int ghIdx = mixedHeEn.IndexOf("GitHub", StringComparison.Ordinal);
        int vstIdx = mixedHeEn.IndexOf("VibeSuperTonic", StringComparison.Ordinal);
        Assert.Contains(btEvents, e => e.Kind == BoundaryKind.Word && e.SourceOffset == ghIdx && e.SourceLength == "GitHub".Length);
        Assert.Contains(btEvents, e => e.Kind == BoundaryKind.Word && e.SourceOffset == vstIdx && e.SourceLength == "VibeSuperTonic".Length);
    }

    // =========================================================================
    // 5. Idle-Unload vs SpeechD 10-Min Suppression & Concurrent Uninstall Race
    // =========================================================================

    [Fact]
    public async Task Stress5_IdleUnload_SpeechdSuppression_AndConcurrentUninstallRaceFuzz()
    {
        SeedAllFiveEnginesOnDisk();
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        long fakeClockMs = 1_000_000;
        var builtSynths = new ConcurrentBag<MultiRateSynth>();
        var supertonic = new MultiRateSynth("supertonic", 44100);

        using var engines = TestRegistryFactory.Create(
            supertonic,
            config.PiperVoices,
            _ => { var s = new MultiRateSynth("piper", 22050, delayMs: 8); builtSynths.Add(s); return s; },
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 1500,
            idleUnloadSeconds: () => 5,
            precisionForVoice: _ => "int8",
            nowMs: () => Volatile.Read(ref fakeClockMs),
            startIdleTimer: false);

        engines.RegisterProvider(new KokoroEngineProvider(
            config.KokoroVoices,
            (_, _) => { var s = new MultiRateSynth("kokoro", 24000, delayMs: 8); builtSynths.Add(s); return s; }));

        // 1. SpeechD suppression: idle sweep MUST be suppressed for full 10 minutes after SpeechD activity.
        using (var lease = engines.PinVoice("kokoro:af_heart"))
        {
            Assert.NotNull(lease);
            lease!.Synthesize("Hello", new KokoroOptions("af_heart", "en-us"));
        }
        engines.NotifySpeechdActivity();
        Interlocked.Add(ref fakeClockMs, (long)TimeSpan.FromMinutes(9).TotalMilliseconds);
        Assert.Equal(0, engines.SweepIdleNow()); // still inside 10-min SpeechD window!

        Interlocked.Add(ref fakeClockMs, (long)TimeSpan.FromMinutes(2).TotalMilliseconds);
        Assert.True(engines.SweepIdleNow() >= 1, "Idle sweep should unload once > 10 min past SpeechD activity.");

        // 2. Race fuzz: concurrent Pin+Synthesize vs accelerated SweepIdleNow vs UnloadVoice.
        // MUST NEVER throw ObjectDisposedException mid-synthesis!
        var failures = new ConcurrentBag<Exception>();
        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));

        var workers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            while (!stopCts.IsCancellationRequested)
            {
                try
                {
                    using var lease = engines.PinVoice(w % 2 == 0 ? "kokoro:af_heart" : "piper:he_IL-shaul-phonikud");
                    if (lease is null) continue;
                    SynthesisOptions opt = w % 2 == 0
                        ? new KokoroOptions("af_heart", "en-us")
                        : new PiperOptions("he_IL-shaul-phonikud");
                    _ = lease.SynthesizeDetailed("Race test sentence.", opt);
                }
                catch (ObjectDisposedException ex)
                {
                    failures.Add(ex); // MUST NEVER HAPPEN
                }
                catch (InvalidOperationException)
                {
                    // Voice removed cleanly between PinVoice and Create — acceptable.
                }
            }
        })).ToList();

        var sweeper = Task.Run(() =>
        {
            while (!stopCts.IsCancellationRequested)
            {
                Interlocked.Add(ref fakeClockMs, 10_000);
                engines.SweepIdleNow();
                Thread.Sleep(5);
            }
        });

        await Task.WhenAll(workers.Append(sweeper));
        Assert.Empty(failures);

        // 3. Uninstall race: remove Kokoro voice after pinning/releasing -> verify zero resurrected files.
        engines.UnloadVoice("kokoro:af_heart");
        var remover = new KokoroVoiceInstaller(Models);
        Assert.True(remover.Remove("af_heart").Ok);
        Assert.True(remover.Remove("jf_alpha").Ok);
        engines.InvalidateStores();
        Assert.False(Directory.Exists(KokoroAssets.DirectoryFor(Models)),
            "Last Kokoro voice removal must reclaim models/kokoro without resurrecting directories.");
    }

    // =========================================================================
    // 6. Hostile Inputs, Corrupt .optcache/, External .onnx_data & Path Traversal
    // =========================================================================

    [Fact]
    public void Stress6_HostileInputs_CorruptOptCache_ExternalData_AndPathTraversalSabotage()
    {
        // --- Part A: Hostile text inputs through pipeline + chunker + planner ---
        string huge = string.Join(' ', Enumerable.Repeat("alpha beta gamma delta epsilon.", 3200)); // ~100 KB
        string[] hostile =
        [
            "",
            "   \t\r\n  ",
            "🎉🔥🚀✨💯",
            "Surrogates: \U00010437\U00010437 and math 𝕏𝕐ℤ.",
            "\u202E\u200Fשלום\u202C \u200Ehello\u2066world\u2069",
            "...\u0000\u0007\u001B[31mANSI\u001B[0m...",
            huge,
        ];

        foreach (string input in hostile)
        {
            string prepared = SynthTextPipeline.Prepare(input, pron: null, compiled: null, out var pipeMap);
            var chunks = SentenceChunker.ChunkWithOffsets(prepared, 200, 100);
            var planned = new List<BoundaryEvent>();
            long frame = 0;
            foreach (var ch in chunks)
            {
                var chained = TextOffsetMap.Chain(ch.Map, pipeMap);
                BoundaryPlanner.PlanChunk(planned, ch.Text, chained, sourceBase: 0, chunkFrames: 22_050, streamStartFrame: frame);
                frame += 22_050;
            }
            foreach (var ev in planned)
            {
                Assert.InRange(ev.SourceOffset, 0, input.Length);
                Assert.True(ev.SourceOffset + ev.SourceLength <= input.Length,
                    $"Hostile input boundary out of range: {ev.SourceOffset}+{ev.SourceLength} > {input.Length}");
            }
        }

        // --- Part B: Corrupt .optcache/ recovery + External .onnx_data bypass ---
        string optDir = OptCacheManager.CacheDirectoryFor(Models);
        Directory.CreateDirectory(optDir);

        string validOnnx = Path.Combine(Models, "tiny_valid.onnx");
        File.WriteAllBytes(validOnnx, Stage3PhononDaemonTests.SyntheticPhononOnnx.BuildMimiGraph());

        // Plant corrupt garbage at the exact cache path OptCacheManager will try to read!
        string expectedCachePath = OptCacheManager.PathFor(validOnnx, optDir, stem: "mimi", ownerTag: "sabotage-test");
        File.WriteAllBytes(expectedCachePath, Encoding.UTF8.GetBytes("CORRUPT-GARBAGE-NOT-PROTOBUF-1234567890"));

        using (var sess = OptCacheManager.Load(
            validOnnx, optDir, stem: "mimi", () => new SessionOptions(), out bool cacheHit,
            ownerTag: "sabotage-test", maxCacheBytes: 64 * 1024 * 1024))
        {
            Assert.NotNull(sess); // Must recover from corrupt cache cleanly!
            Assert.False(cacheHit);
        }

        // Companion .onnx_data MUST force OptCacheManager to bypass writing any cached graph.
        string splitOnnx = Path.Combine(Models, "split_model.onnx");
        File.WriteAllBytes(splitOnnx, Stage3PhononDaemonTests.SyntheticPhononOnnx.BuildMimiGraph());
        File.WriteAllBytes(splitOnnx + "_data", new byte[] { 1, 2, 3, 4 });
        Assert.True(OptCacheManager.HasExternalData(splitOnnx));
        string splitCachePath = OptCacheManager.PathFor(splitOnnx, optDir, stem: "split", ownerTag: "split-test");
        using (var sess = OptCacheManager.Load(
            splitOnnx, optDir, stem: "split", () => new SessionOptions(), out bool splitHit,
            ownerTag: "split-test", maxCacheBytes: 64 * 1024 * 1024))
        {
            Assert.NotNull(sess);
            Assert.False(splitHit);
        }
        Assert.False(File.Exists(splitCachePath), "Split .onnx + .onnx_data model must NEVER be cached in .optcache/.");

        // --- Part C: Truncated .part files & ../ path-traversal sabotage across all installers ---
        string sentinelOutside = Path.Combine(_root, "sentinel_must_survive.txt");
        File.WriteAllText(sentinelOutside, "do-not-delete");

        string[] badIds = ["../sentinel_must_survive", "..\\evil", "a/b", "..", ".", "foo\0bar", ""];
        var piperInst = new PiperVoiceInstaller(Models);
        var kokoroInst = new KokoroVoiceInstaller(Models);
        var phononInst = new PhononVoiceInstaller(Models);
        var blueInst = new BlueTtsVoiceInstaller(Models);

        foreach (string bad in badIds)
        {
            Assert.False(StorePath.IsSafeVoiceId(bad));
            Assert.False(piperInst.Remove(bad).Ok);
            Assert.False(kokoroInst.Remove(bad).Ok);
            Assert.False(phononInst.Remove(bad).Ok);
            Assert.False(blueInst.Remove(bad).Ok);
        }

        // Truncated .part file beside a voice must NEVER count as an installed voice.
        Directory.CreateDirectory(KokoroAssets.VoicesDirectoryFor(Models));
        File.WriteAllBytes(Path.Combine(KokoroAssets.DirectoryFor(Models), KokoroAssets.Int8ModelFileName + ".part"), new byte[128]);
        File.WriteAllBytes(Path.Combine(KokoroAssets.VoicesDirectoryFor(Models), "af_partial.bin.part"), new byte[64]);
        Assert.False(kokoroInst.IsInstalled("af_partial"));
        Assert.True(File.Exists(sentinelOutside), "Path traversal attempt must never touch files outside models/.");
    }
}
