using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Onnx.Shared;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

public sealed class Stage0BEngineRegistryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-stage0b-daemon-{Guid.NewGuid():N}");

    public Stage0BEngineRegistryTests()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Models);
    }

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void InstallPiperVoice(string id, int sampleRate = 22050)
    {
        string dir = Path.Combine(Models, PiperVoiceStore.FolderName, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, id + ".onnx"), "fake-onnx");
        File.WriteAllText(Path.Combine(dir, id + ".onnx.json"), $$"""
            {
              "audio": { "sample_rate": {{sampleRate}}, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        var curve = new PiperRateCalibration(
            [new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 1.8)],
            "probe",
            DateTimeOffset.UtcNow);
        curve.TrySave(Path.Combine(dir, PiperVoiceStore.CalibrationFileName), out _);
    }

    private sealed class TrackedSynth(
        int sampleRate,
        bool streaming = false,
        IReadOnlyList<WordTiming>? timings = null) : IStreamingSynthesizer
    {
        public int SampleRate => sampleRate;
        public bool Disposed { get; private set; }
        public int SynthesizeCalls { get; private set; }
        public int StreamCalls { get; private set; }

        public bool CanStream(SynthesisOptions options) => streaming;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            SynthesizeDetailed(text, options, cancellationToken).Pcm;

        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            SynthesizeCalls++;
            return new SynthesisResult(new short[sampleRate / 10], sampleRate, timings);
        }

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            StreamCalls++;
            await Task.Delay(5, cancellationToken);
            yield return new StreamingAudioBlock(new short[2400], sampleRate, IsFinal: false);
            await Task.Delay(5, cancellationToken);
            yield return new StreamingAudioBlock(new short[2400], sampleRate, IsFinal: true);
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeProvider : IEngineProvider
    {
        private readonly Func<VoiceId, string?, ISynthesizer> _factory;
        private readonly int _ramMb;
        private readonly int _sampleRate;
        private readonly bool _streaming;
        public int CreateCount;
        public int InvalidateCount;

        public FakeProvider(
            VoiceEngine engine,
            int ramMb,
            int sampleRate,
            Func<VoiceId, string?, ISynthesizer> factory,
            bool streaming = false)
        {
            Engine = engine;
            _ramMb = ramMb;
            _sampleRate = sampleRate;
            _factory = factory;
            _streaming = streaming;
        }

        public VoiceEngine Engine { get; }
        public string Key => EngineCapabilities.KeyFor(Engine);
        public bool SupportsStreaming => _streaming;
        public bool OwnsVoice(VoiceId voice) => voice.Engine == Engine;
        public string SlotKey(VoiceId voice, string? precision) => $"{Key}:{voice.Bare.ToLowerInvariant()}";
        public int EstimatedRamMb(VoiceId voice, string? precision) => _ramMb;
        public int KnownSampleRate(VoiceId voice) => _sampleRate;

        public ISynthesizer Create(VoiceId voice, string? precision)
        {
            Interlocked.Increment(ref CreateCount);
            return _factory(voice, precision);
        }

        public void InvalidateStore() => Interlocked.Increment(ref InvalidateCount);
    }

    // ----------------------------- lock-free load & SemaphoreSlim dedup

    [Fact]
    public async Task EngineRegistry_builds_sessions_outside_gate_and_deduplicates_concurrent_cold_loads()
    {
        using var enteredCreate = new ManualResetEventSlim(false);
        using var releaseCreate = new ManualResetEventSlim(false);

        var kokoroProvider = new FakeProvider(
            VoiceEngine.Kokoro, 300, 24000,
            (_, _) =>
            {
                enteredCreate.Set();
                releaseCreate.Wait(TimeSpan.FromSeconds(5));
                return new TrackedSynth(24000);
            });

        var phononProvider = new FakeProvider(
            VoiceEngine.Phonon, 150, 24000,
            (_, _) => new TrackedSynth(24000, streaming: true),
            streaming: true);

        var supertonic = new TrackedSynth(44100);
        using var registry = new EngineRegistry(
            supertonic, new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        registry.RegisterProvider(kokoroProvider);
        registry.RegisterProvider(phononProvider);

        // Start 6 concurrent threads cold-loading the SAME Kokoro slot.
        var kokoroTasks = Enumerable.Range(0, 6)
            .Select(_ => Task.Run(() => registry.Select("kokoro:af_heart")))
            .ToArray();

        Assert.True(enteredCreate.Wait(TimeSpan.FromSeconds(5)), "Kokoro Create never started.");

        // WHILE Kokoro is blocked inside Create, _gate MUST NOT be held:
        // querying properties AND loading a DIFFERENT engine (Phonon) must complete immediately!
        Assert.Equal("supertonic", registry.Engine);
        var phononSel = await Task.Run(() => registry.Select("phonon:en_default")).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(phononSel.Error);
        Assert.Equal("phonon", registry.Engine);

        // Now unblock Kokoro: all 6 concurrent cold-load callers succeed, and Create ran ONCE!
        releaseCreate.Set();
        var results = await Task.WhenAll(kokoroTasks);
        Assert.All(results, r => Assert.Null(r.Error));
        Assert.Equal(1, Volatile.Read(ref kokoroProvider.CreateCount));
    }

    // ----------------------------------------- RAM-budgeted LRU eviction

    [Fact]
    public void EngineRegistry_evicts_least_recently_used_unpinned_slot_and_protects_pinned_slots()
    {
        long nowMs = 1000;
        var built = new ConcurrentDictionary<string, TrackedSynth>(StringComparer.OrdinalIgnoreCase);

        var kokoro = new FakeProvider(VoiceEngine.Kokoro, 250, 24000, (v, _) =>
        {
            var s = new TrackedSynth(24000);
            built[v.Bare] = s;
            return s;
        });

        using var registry = new EngineRegistry(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            maxResidentModelMb: () => 500,
            idleUnloadSeconds: () => 0,
            nowMs: () => nowMs,
            startIdleTimer: false);
        registry.RegisterProvider(kokoro);

        // Load A (250 MB) at t=1000 and B (250 MB) at t=2000 -> 500 MB (fits budget).
        Assert.Null(registry.Select("kokoro:voiceA").Error);
        nowMs = 2000;
        Assert.Null(registry.Select("kokoro:voiceB").Error);
        Assert.Equal(500, registry.ResidentModelMb);

        // Touch A at t=3000 so B becomes LRU!
        nowMs = 3000;
        Assert.Null(registry.Select("kokoro:voiceA").Error);

        // Load C (250 MB) at t=4000 -> exceeds 500 MB -> B (oldest) MUST be evicted, A & C survive!
        nowMs = 4000;
        Assert.Null(registry.Select("kokoro:voiceC").Error);
        Assert.True(SpinWait.SpinUntil(() => built["voiceB"].Disposed, TimeSpan.FromSeconds(5)),
            "LRU slot voiceB should have been evicted and disposed.");
        Assert.False(built["voiceA"].Disposed);
        Assert.False(built["voiceC"].Disposed);
        Assert.Equal(500, registry.ResidentModelMb);

        // Now pin A via Select(..., out lease) and load D -> A is pinned so C (unpinned) is evicted instead!
        nowMs = 5000;
        Assert.Null(registry.Select("kokoro:voiceA", out var leaseA).Error);
        using (leaseA)
        {
            nowMs = 6000;
            Assert.Null(registry.Select("kokoro:voiceD").Error);
            Assert.False(built["voiceA"].Disposed, "Pinned slot voiceA must never be evicted.");
            Assert.True(SpinWait.SpinUntil(() => built["voiceC"].Disposed, TimeSpan.FromSeconds(5)));
        }
    }

    // ------------------------ Context-aware idle unload + SpeechD suppression

    [Fact]
    public void EngineRegistry_idle_unload_unloads_after_timeout_and_is_suppressed_for_10_min_after_SpeechD_activity()
    {
        long nowMs = 0;
        var builtPiper = new List<TrackedSynth>();
        var builtSupertonic = new List<TrackedSynth>();
        InstallPiperVoice("en_US-lessac-medium");

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        var decision = new ExecutionDecision(2, "cpu", "test", FromProfile: false);
        var initialSt = new TrackedSynth(44100);
        builtSupertonic.Add(initialSt);

        using var switcher = new ProviderSwitchingSynthesizer(
            config, decision, initialSt,
            (_, _) => { var s = new TrackedSynth(44100); builtSupertonic.Add(s); return s; },
            gpuUnavailable: "none", () => SpeechStateProbe.Idle, _ => { });

        using var registry = new EngineRegistry(
            switcher, config.PiperVoices,
            _ => { var s = new TrackedSynth(22050); builtPiper.Add(s); return s; },
            () => SpeechStateProbe.Idle, _ => { },
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            supertonicSwitcher: switcher);

        // Use both Supertonic and Piper at t=0.
        registry.Synthesize("hi", new SupertonicOptions("M1", "en"));
        Assert.True(switcher.IsSessionLoaded);
        Assert.Null(registry.Select("piper:en_US-lessac-medium").Error);
        Assert.Single(builtPiper);

        // At t=299s: not idle long enough -> 0 unloaded.
        nowMs = 299_000;
        Assert.Equal(0, registry.SweepIdleNow());

        // SpeechD activity at t=299s suppresses unload for 10 minutes (until t=899s)!
        registry.NotifySpeechdActivity();
        nowMs = 700_000; // 401s idle (> 300s), but only 401s since SpeechD (< 600s)!
        Assert.Equal(0, registry.SweepIdleNow());
        Assert.False(builtPiper[0].Disposed);
        Assert.True(switcher.IsSessionLoaded);

        // At t=900s (601s after SpeechD, > 600s suppression window AND > 300s idle): BOTH Piper and Supertonic unload!
        nowMs = 900_000;
        int unloaded = registry.SweepIdleNow();
        Assert.Equal(2, unloaded);
        Assert.True(SpinWait.SpinUntil(() => builtPiper[0].Disposed, TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => builtSupertonic[0].Disposed, TimeSpan.FromSeconds(5)));
        Assert.False(switcher.IsSessionLoaded);
    }

    // --------------------- Decorator forwarding (Diagnostic & ProviderSwitch)

    [Fact]
    public async Task DiagnosticSynthesizer_forwards_SynthesizeDetailed_mixed_rate_RTF_and_streaming_TTFB()
    {
        var tracker = new DiagnosticsTracker();
        var timings = new[] { new WordTiming(0, 5, 0, 1200) };

        // Inner declares SampleRate = 44100, but SynthesizeDetailed returns 24000 Hz + WordTimings!
        var fakeInner = new MixedRateStreamingFake(declaredRate: 44100, detailedRate: 24000, timings);
        var diag = new DiagnosticSynthesizer(fakeInner, tracker);

        var detailed = diag.SynthesizeDetailed("Hello", new KokoroOptions("af_heart"));
        Assert.Equal(24000, detailed.SampleRate);
        Assert.NotNull(detailed.WordTimings);
        Assert.Single(detailed.WordTimings);

        var snap1 = tracker.Snapshot(false);
        Assert.True(snap1.LastRtf > 0);

        Assert.True(diag.CanStream(new PhononOptions("en_default")));
        int blocks = 0;
        await foreach (var b in diag.SynthesizeStreamAsync("Stream me", new PhononOptions("en_default")))
            blocks++;
        Assert.Equal(2, blocks);

        var snap2 = tracker.Snapshot(false);
        Assert.True(snap2.LastFirstBlockMs > 0, "Streaming TTFB should be recorded by DiagnosticSynthesizer.");
    }

    private sealed class MixedRateStreamingFake(int declaredRate, int detailedRate, IReadOnlyList<WordTiming> timings)
        : IStreamingSynthesizer
    {
        public int SampleRate => declaredRate;
        public bool CanStream(SynthesisOptions options) => options is PhononOptions;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            new short[detailedRate];

        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
        {
            Thread.Sleep(5);
            return new SynthesisResult(new short[detailedRate], detailedRate, timings);
        }

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(10, cancellationToken);
            yield return new StreamingAudioBlock(new short[2400], detailedRate, IsFinal: false);
            await Task.Delay(5, cancellationToken);
            yield return new StreamingAudioBlock(new short[2400], detailedRate, IsFinal: true);
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public void ProviderSwitchingSynthesizer_forwards_SynthesizeDetailed_and_TryUnloadWhenIdle()
    {
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        var decision = new ExecutionDecision(2, "cpu", "test", FromProfile: false);
        var timings = new[] { new WordTiming(0, 4, 0, 800) };
        var created = new List<TrackedSynth>();
        var first = new TrackedSynth(44100, timings: timings);
        created.Add(first);

        using var switcher = new ProviderSwitchingSynthesizer(
            config, decision, first,
            (_, _) => { var s = new TrackedSynth(44100, timings: timings); created.Add(s); return s; },
            gpuUnavailable: "none", () => SpeechStateProbe.Idle, _ => { });

        // Never loaded yet -> TryUnloadWhenIdle is a no-op (does not build or dispose).
        Assert.False(switcher.TryUnloadWhenIdle());
        Assert.Single(created);

        var res = switcher.SynthesizeDetailed("test", new SupertonicOptions("M1", "en"));
        Assert.NotNull(res.WordTimings);
        Assert.Single(res.WordTimings);
        Assert.True(switcher.IsSessionLoaded);

        // Now TryUnloadWhenIdle swaps in a fresh lazy instance and disposes the old one.
        Assert.True(switcher.TryUnloadWhenIdle());
        Assert.False(switcher.IsSessionLoaded);
        Assert.Equal(2, created.Count);
        Assert.True(SpinWait.SpinUntil(() => first.Disposed, TimeSpan.FromSeconds(5)));
    }

    // --------------------- HostConfig 5-engine routing, BlueTTS coalescing, optcache purge

    [Fact]
    public void HostConfig_handles_all_five_engines_sample_rates_BenchmarkVoiceFor_and_BlueTTS_inline_code_switch()
    {
        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "DefaultVoice": "F2",
              "EngineSpeed": 1.2,
              "DspRate": 1.0,
              "CfgScale": 1.8,
              "AutoDetectLanguage": true,
              "LanguageVoices": {
                "he": "bluetts:he_default",
                "en": "bluetts:he_default"
              }
            }
            """);
        Directory.CreateDirectory(Path.Combine(Models, "bluetts", "voices"));
        File.WriteAllText(Path.Combine(Models, "bluetts", "bluetts.onnx"), "x");
        File.WriteAllText(Path.Combine(Models, "bluetts", "voices", "he_default.json"), "{}");

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        // SampleRateHint across all 5 engines.
        Assert.Equal(44100, config.SampleRateHint("supertonic:M1"));
        Assert.Equal(24000, config.SampleRateHint("kokoro:af_heart"));
        Assert.Equal(24000, config.SampleRateHint("phonon:en_default"));
        Assert.Equal(44100, config.SampleRateHint("bluetts:he_default"));

        // Utterance options per engine.
        var kk = config.Utterance("kokoro:af_heart", null);
        Assert.Equal("kokoro", kk.Engine);
        Assert.IsType<KokoroOptions>(kk.Synthesis);

        var ph = config.Utterance("phonon:en_default", null);
        Assert.Equal("phonon", ph.Engine);
        Assert.IsType<PhononOptions>(ph.Synthesis);
        Assert.Equal(1.2, ph.StretchFactor, 2); // 100% DSP stretch!

        var bt = config.Utterance("bluetts:he_default", "he");
        Assert.Equal("bluetts", bt.Engine);
        var bto = Assert.IsType<BlueTtsOptions>(bt.Synthesis);
        Assert.Equal(1.8f, bto.CfgScale, 2);

        // BenchmarkVoiceFor never leaks non-Supertonic voice IDs!
        Assert.Equal("supertonic:F2", config.BenchmarkVoiceFor("kokoro:af_heart"));
        Assert.Equal("supertonic:F2", config.BenchmarkVoiceFor("phonon:en_default"));
        Assert.Equal("supertonic:F2", config.BenchmarkVoiceFor("bluetts:he_default"));

        // BlueTTS inline code-switch coalescing: adjacent Hebrew + Latin stays ONE run with AllowInlineCodeSwitch = true!
        var runs = config.ResolveScriptRuns("יש לי meeting בשעה 3", null, null, 1.0, out _);
        Assert.Single(runs);
        Assert.Equal("bluetts:he_default", runs[0].Voice);
        Assert.True(((BlueTtsOptions)runs[0].Plan.Synthesis).AllowInlineCodeSwitch);
    }

    [Fact]
    public async Task DaemonServer_allows_Kokoro_only_install_without_Supertonic_onnx_and_VoiceRemove_purges_optcache()
    {
        // No models/onnx/ at all — only Kokoro + one Piper voice!
        Directory.CreateDirectory(Path.Combine(Models, "kokoro", "voices"));
        File.WriteAllText(Path.Combine(Models, "kokoro", "kokoro.onnx"), "x");
        File.WriteAllText(Path.Combine(Models, "kokoro", "voices", "af_heart.bin"), "x");
        InstallPiperVoice("en_US-lessac-medium");

        // Pre-populate models/.optcache/ for piper-en_US-lessac-medium and supertonic.
        string optCache = OptCacheManager.CacheDirectoryFor(Models);
        Directory.CreateDirectory(optCache);
        string piperCacheFile = Path.Combine(optCache, "piper-en_US-lessac-medium__en_US-lessac-medium.optimized-x64-1234.onnx");
        string stCacheFile = Path.Combine(optCache, "supertonic__vocoder.optimized-x64-1234.onnx");
        File.WriteAllText(piperCacheFile, "cached-piper");
        File.WriteAllText(stCacheFile, "cached-st");

        File.WriteAllText(Path.Combine(Data, "settings.json"), """{ "VoiceId": "kokoro:af_heart" }""");
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        var supertonic = new TrackedSynth(44100);
        var kokoroSynth = new TrackedSynth(24000);
        using var registry = new EngineRegistry(
            supertonic, config.PiperVoices, _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        registry.RegisterProvider(new FakeProvider(VoiceEngine.Kokoro, 220, 24000, (_, _) => kokoroSynth));

        using var session = new SpeechSession(registry, new NullSink(24000), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, registry, session, engines: registry);

        // Speak works WITHOUT models/onnx/ because kokoro:af_heart is installed!
        var speakReply = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "Hello Kokoro" });
        Assert.True(speakReply.Ok, speakReply.Error);
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, kokoroSynth.SynthesizeCalls);

        // Voices() lists Kokoro with EstimatedRamMb!
        var voicesReply = server.Invoke(new Request { Verb = RequestVerb.Voices });
        Assert.True(voicesReply.Ok);
        var kkEntry = Assert.Single(voicesReply.Voices!.Installed, v => v.Id == "kokoro:af_heart");
        Assert.True(kkEntry.IsDefault);
        Assert.True(kkEntry.EstimatedRamMb > 0);

        // VoiceRemove purges the removed voice's .optcache/ entries without touching Supertonic's!
        var removeReply = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "piper:en_US-lessac-medium" });
        Assert.True(removeReply.Ok, removeReply.Error);
        Assert.False(File.Exists(piperCacheFile));
        Assert.True(File.Exists(stCacheFile));
    }

    private sealed class NullSink(int rate) : IAudioSink
    {
        public int SampleRate => rate;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) { }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }
}
