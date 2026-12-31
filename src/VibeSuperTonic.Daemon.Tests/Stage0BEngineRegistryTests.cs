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
        using var registry = TestRegistryFactory.Create(
            supertonic, new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        registry.RegisterProvider(kokoroProvider);
        registry.RegisterProvider(phononProvider);

        // Pre-select Supertonic so registry.Engine is initially "supertonic" while Kokoro loads.
        Assert.Null(registry.Select("M1").Error);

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

        using var registry = TestRegistryFactory.Create(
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

        using var switcher = new ResilientSynthesizer(
            "supertonic",
            decision,
            interOpThreads: 1,
            (_, _, _) => { var s = new TrackedSynth(44100); builtSupertonic.Add(s); return s; },
            cpuFallbackDecision: () => decision,
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: initialSt);

        using var registry = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { },
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(switcher, modelsRoot: Models),
                new PiperEngineProvider(config.PiperVoices, _ => { var s = new TrackedSynth(22050); builtPiper.Add(s); return s; }),
            ]);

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
    public void ResilientSynthesizer_forwards_SynthesizeDetailed_and_TryUnloadWhenIdle()
    {
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        var decision = new ExecutionDecision(2, "cpu", "test", FromProfile: false);
        var timings = new[] { new WordTiming(0, 4, 0, 800) };
        var created = new List<TrackedSynth>();
        var first = new TrackedSynth(44100, timings: timings);
        created.Add(first);

        using var switcher = new ResilientSynthesizer(
            "supertonic",
            decision,
            interOpThreads: 1,
            (_, _, _) => { var s = new TrackedSynth(44100, timings: timings); created.Add(s); return s; },
            cpuFallbackDecision: () => decision,
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: first);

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
        using var registry = TestRegistryFactory.Create(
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

    // ----------------------------- Stage 0B audit regression tests

    private sealed class ThrowingRateSynth : ISynthesizer
    {
        public int SampleRate => throw new DirectoryNotFoundException("no Supertonic models on disk");
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => [];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public void EngineRegistry_Select_never_throws_when_busy_and_Supertonic_SampleRate_fails_and_unloads_external_off_gate()
    {
        // 1. Busy session + warm Kokoro slot + throwing Supertonic SampleRate: Select MUST NOT throw!
        SpeechStateProbe state = SpeechStateProbe.Idle;
        var kokoroProvider = new FakeProvider(VoiceEngine.Kokoro, 220, 24000, (_, _) => new TrackedSynth(24000));
        using var registry = TestRegistryFactory.Create(
            new ThrowingRateSynth(), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => state, _ => { }, startIdleTimer: false);
        registry.RegisterProvider(kokoroProvider);

        // Warm Kokoro while idle, switch back to Supertonic, then mark Busy.
        Assert.Null(registry.Select("kokoro:af_heart").Error);
        Assert.True(registry.UnloadVoice("kokoro:af_heart"));
        Assert.Null(registry.Select("kokoro:af_heart").Error);
        // Simulate another slot warm while Supertonic is active: pin kokoro via PinVoice without making it current.
        using (var reg2 = TestRegistryFactory.Create(
                   new ThrowingRateSynth(), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
                   () => state, _ => { }, startIdleTimer: false))
        {
            reg2.RegisterProvider(kokoroProvider);
            Assert.Null(reg2.SelectAtStartup("supertonic:M1").Error);
            using (reg2.PinVoice("kokoro:af_heart")) { } // slot is now warm while _current is ThrowingRateSynth!
            state = SpeechStateProbe.Busy;

            // Calling Select on warm slot while Busy must return an Error Selection, NEVER throw!
            var sel = reg2.Select("kokoro:af_heart");
            Assert.NotNull(sel.Error);
        }

        // 2. Evicting Supertonic slot during RAM-budget eviction MUST run Dispose outside _gate (querying registry.Engine from another thread inside Dispose must not deadlock!).
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        EngineRegistry? regRef = null;
        bool checkedGateFree = false;
        var stFirst = new DisposeCallbackSynth(44100, () =>
        {
            string active = Task.Run(() => regRef!.Engine).WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            checkedGateFree = active == "kokoro";
        });

        using var budgetReg = regRef = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { },
            maxResidentModelMb: () => 500, // Supertonic (650 MB) + Kokoro (300 MB) exceeds 500 MB!
            idleUnloadSeconds: () => 0,
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(stFirst, modelsRoot: Models),
                new PiperEngineProvider(config.PiperVoices, _ => new TrackedSynth(22050)),
                new FakeProvider(VoiceEngine.Kokoro, 300, 24000, (_, _) => new TrackedSynth(24000)),
            ]);

        // Load Supertonic, then switch to Kokoro -> triggers EnforceRamBudgetLocked -> off-gate Dispose!
        budgetReg.Synthesize("hi", new SupertonicOptions("M1", "en"));
        Assert.Null(budgetReg.Select("kokoro:af_heart").Error);
        Assert.True(SpinWait.SpinUntil(() => stFirst.Disposed, TimeSpan.FromSeconds(5)));
        Assert.True(checkedGateFree, "Eviction Dispose should run outside EngineRegistry._gate without deadlocking.");
    }

    private sealed class DisposeCallbackSynth(int sampleRate, Action onDispose) : ISynthesizer
    {
        private bool _disposed;
        public int SampleRate { get; } = sampleRate;
        public bool Disposed => Volatile.Read(ref _disposed);
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => new short[SampleRate / 10];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose()
        {
            onDispose();
            Volatile.Write(ref _disposed, true);
        }
    }

    private sealed class PrecisionKeyedKokoroProvider(
        Func<VoiceId, string?, ISynthesizer> factory,
        Func<VoiceId, bool>? owns = null) : IEngineProvider
    {
        public VoiceEngine Engine => VoiceEngine.Kokoro;
        public string Key => "kokoro";
        public bool OwnsVoice(VoiceId voice) => voice.Engine == VoiceEngine.Kokoro && (owns?.Invoke(voice) ?? true);
        public string SlotKey(VoiceId voice, string? precision) => $"kokoro:{EngineCapabilities.Kokoro.ResolvePrecision(precision)}";
        public int EstimatedRamMb(VoiceId voice, string? precision) => 220;
        public int KnownSampleRate(VoiceId voice) => 24000;
        public ISynthesizer Create(VoiceId voice, string? precision) => factory(voice, precision);
    }

    [Fact]
    public async Task EngineRegistry_EngineLease_honors_precision_slots_and_VoiceRemove_during_cold_load_prevents_resurrection()
    {
        var fp32Synth = new TrackedSynth(24000);
        var int8Synth = new TrackedSynth(24000);

        using var reg = TestRegistryFactory.Create(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => v.Contains("bf_emma", StringComparison.OrdinalIgnoreCase) ? "int8" : "fp32",
            startIdleTimer: false);
        reg.RegisterProvider(new PrecisionKeyedKokoroProvider((_, p) => p == "int8" ? int8Synth : fp32Synth));

        // Pin af_heart (fp32), then synthesize bf_emma (int8) through that lease -> MUST route to int8Synth!
        var sel = reg.Select("kokoro:af_heart", out var lease);
        Assert.Null(sel.Error);
        using (lease)
        {
            lease!.SynthesizeDetailed("hello", new KokoroOptions("af_heart"));
            lease.SynthesizeDetailed("hello", new KokoroOptions("bf_emma"));
        }

        Assert.Equal(1, fp32Synth.SynthesizeCalls);
        Assert.Equal(1, int8Synth.SynthesizeCalls);

        // Concurrent removal while provider.Create is running must discard the built instance instead of resurrecting it!
        using var enteredCreate = new ManualResetEventSlim(false);
        using var allowFinish = new ManualResetEventSlim(false);
        bool installed = true;
        TrackedSynth? staleBuilt = null;

        using var reg2 = TestRegistryFactory.Create(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        reg2.RegisterProvider(new PrecisionKeyedKokoroProvider(
            (_, _) =>
            {
                enteredCreate.Set();
                allowFinish.Wait(TimeSpan.FromSeconds(5));
                staleBuilt = new TrackedSynth(24000);
                return staleBuilt;
            },
            owns: _ => Volatile.Read(ref installed)));

        var loadTask = Task.Run(() => reg2.Select("kokoro:af_heart"));
        Assert.True(enteredCreate.Wait(TimeSpan.FromSeconds(5)));

        Volatile.Write(ref installed, false);
        reg2.UnloadVoice("kokoro:af_heart");
        reg2.InvalidateStores();
        allowFinish.Set();

        var removedSel = await loadTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(removedSel.Error);
        Assert.NotNull(staleBuilt);
        Assert.True(SpinWait.SpinUntil(() => staleBuilt!.Disposed, TimeSpan.FromSeconds(5)),
            "Stale synthesizer built for a voice removed mid-load must be disposed.");
        Assert.Empty(reg2.LoadedEnginesSnapshot);
    }

    private sealed class BlockingSynth : ISynthesizer
    {
        public readonly ManualResetEventSlim Entered = new(false);
        public readonly ManualResetEventSlim Release = new(false);
        public bool Disposed { get; private set; }
        public int SampleRate => 44100;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(5));
            ObjectDisposedException.ThrowIf(Disposed, this);
            return new short[441];
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task ResilientSynthesizer_TryUnloadWhenIdle_refuses_while_call_is_active()
    {
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        var decision = new ExecutionDecision(2, "cpu", "test", FromProfile: false);
        var blocking = new BlockingSynth();

        using var switcher = new ResilientSynthesizer(
            "supertonic",
            decision,
            interOpThreads: 1,
            (_, _, _) => new TrackedSynth(44100),
            cpuFallbackDecision: () => decision,
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle, // Session is Idle, simulating a SpeechD Render call!
            initialSynth: blocking);

        // First call loads the session.
        blocking.Release.Set();
        switcher.SynthesizeDetailed("warm", new SupertonicOptions("M1", "en"));
        Assert.True(switcher.IsSessionLoaded);

        // Second call blocks mid-synthesis while SpeechStateProbe is still Idle.
        blocking.Entered.Reset();
        blocking.Release.Reset();
        var activeCall = Task.Run(() => switcher.SynthesizeDetailed("rendering", new SupertonicOptions("M1", "en")));
        Assert.True(blocking.Entered.Wait(TimeSpan.FromSeconds(5)));

        // TryUnloadWhenIdle MUST refuse while SynthesizeDetailed is active!
        Assert.False(switcher.TryUnloadWhenIdle());
        Assert.False(blocking.Disposed);

        blocking.Release.Set();
        await activeCall.WaitAsync(TimeSpan.FromSeconds(5));

        // Once the active call completes, TryUnloadWhenIdle succeeds!
        Assert.True(switcher.TryUnloadWhenIdle());
        Assert.True(SpinWait.SpinUntil(() => blocking.Disposed, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void HostConfig_and_Voices_enforce_disk_truth_path_safety_Yiddish_preservation_and_Phonon_Apache_licence()
    {
        // Install ONLY Kokoro (en) + Phonon (.json voice) + BlueTTS (.bin voice) — NO Supertonic onnx/ or voice_styles/!
        Directory.CreateDirectory(Path.Combine(Models, "kokoro", "voices"));
        File.WriteAllText(Path.Combine(Models, "kokoro", "kokoro.onnx"), "x");
        File.WriteAllText(Path.Combine(Models, "kokoro", "voices", "af_heart.bin"), "x");

        Directory.CreateDirectory(Path.Combine(Models, "phonon", "voices"));
        File.WriteAllText(Path.Combine(Models, "phonon", "phonon.onnx"), "x");
        File.WriteAllText(Path.Combine(Models, "phonon", "voices", "en_speaker.json"), "{}");

        Directory.CreateDirectory(Path.Combine(Models, "bluetts", "voices"));
        File.WriteAllText(Path.Combine(Models, "bluetts", "bluetts.onnx"), "x");
        File.WriteAllText(Path.Combine(Models, "bluetts", "voices", "he_bin.bin"), "x");

        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "DefaultVoice": "M1",
              "VoiceId": "kokoro:af_heart",
              "AutoDetectLanguage": true,
              "ScriptLanguages": { "Hebr": "yi" },
              "LanguageVoices": {
                "yi": "bluetts:he_bin",
                "en": "bluetts:he_bin"
              }
            }
            """);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        // Supertonic is NOT installed on disk!
        Assert.False(config.IsVoiceInstalled("supertonic:M1"));
        // Traversal IDs are rejected!
        Assert.False(config.IsVoiceInstalled("kokoro:../../etc/passwd"));
        Assert.False(config.IsVoiceInstalled("phonon:../secret"));
        // .json Phonon and .bin BlueTTS ARE installed!
        Assert.True(config.IsVoiceInstalled("phonon:en_speaker"));
        Assert.True(config.IsVoiceInstalled("bluetts:he_bin"));

        // BlueTTS Yiddish + English inline code-switch preserves "yi" instead of clobbering to "he"!
        var yiRuns = config.ResolveScriptRuns("שלום עליכם hello world", null, null, 1.0, out _);
        Assert.Single(yiRuns);
        Assert.Equal("yi", yiRuns[0].Language);
        Assert.True(((BlueTtsOptions)yiRuns[0].Plan.Synthesis).AllowInlineCodeSwitch);

        // Unmapped Russian on Kokoro-only + BlueTTS install routes to installed BlueTTS (which speaks ru!), NOT uninstalled Supertonic!
        var ruRuns = config.ResolveScriptRuns("Привет мир", null, null, 1.0, out _);
        Assert.Single(ruRuns);
        Assert.Equal("bluetts:he_bin", ruRuns[0].Voice);

        // Voices() reports Phonon as Apache-2.0, discovers .json Phonon & .bin BlueTTS,
        // and warns when default voice is uninstalled Supertonic M1!
        File.WriteAllText(Path.Combine(Data, "settings.json"), """{ "DefaultVoice": "M1" }""");
        config.Reload(force: true);
        var synth = new TrackedSynth(44100);
        using var session = new SpeechSession(synth, new NullSink(44100), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, synth, session);

        var voicesReply = server.Invoke(new Request { Verb = RequestVerb.Voices });
        Assert.True(voicesReply.Ok);
        var phEntry = Assert.Single(voicesReply.Voices!.Installed, v => v.Id == "phonon:en_speaker");
        Assert.Equal("Apache-2.0", phEntry.Licence);
        Assert.Equal("apache", phEntry.LicenceClass);
        Assert.Contains(voicesReply.Voices.Installed, v => v.Id == "bluetts:he_bin");
        Assert.Contains(voicesReply.Voices.Notes!, n => n.Contains("configured default voice", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EngineRegistry_Dispose_drains_background_PreloadAsync_before_disposing_synthesizers()
    {
        using var preloadEntered = new ManualResetEventSlim(false);
        using var releasePreload = new ManualResetEventSlim(false);
        var preloadSynth = new BlockingPreloadSynth(24000, preloadEntered, releasePreload);

        var kokoroProvider = new FakeProvider(
            VoiceEngine.Kokoro, 200, 24000,
            (_, _) => preloadSynth);

        var registry = TestRegistryFactory.Create(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        registry.RegisterProvider(kokoroProvider);

        Assert.Null(registry.Select("kokoro:af_heart").Error);
        var preloadTask = Task.Run(() => registry.PreloadAsync());
        Assert.True(preloadEntered.Wait(TimeSpan.FromSeconds(5)), "PreloadAsync did not enter synth.");

        var disposeTask = Task.Run(() => registry.Dispose());
        await Task.Delay(50);

        Assert.False(preloadSynth.Disposed, "EngineRegistry.Dispose() must drain background PreloadAsync before disposing synth.");

        releasePreload.Set();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        await preloadTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(preloadSynth.Disposed);
        Assert.False(preloadSynth.DisposedWhilePreloading);
    }

    [Fact]
    public void EngineRegistry_CanStream_invokes_precisionForVoice_outside_gate()
    {
        EngineRegistry? registry = null;
        bool gateContended = false;
        int callbackCount = 0;

        registry = TestRegistryFactory.Create(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: _ =>
            {
                Interlocked.Increment(ref callbackCount);
                // Accessing registry.Engine acquires EngineRegistry._gate; if CanStream
                // holds _gate while calling _precisionForVoice, this Task deadlocks.
                var probe = Task.Run(() => registry!.Engine);
                if (!probe.Wait(TimeSpan.FromMilliseconds(300)))
                    gateContended = true;
                return "int8";
            },
            startIdleTimer: false);
        using (registry)
        {
            registry.RegisterProvider(new FakeProvider(
                VoiceEngine.Phonon, 150, 24000, (_, _) => new TrackedSynth(24000, streaming: true), streaming: true));

            Assert.True(registry.CanStream(new PhononOptions("en_default")));
            Assert.True(callbackCount > 0);
            Assert.False(gateContended, "CanStream invoked _precisionForVoice while holding EngineRegistry._gate.");
        }
    }

    private sealed class BlockingPreloadSynth(
        int sampleRate,
        ManualResetEventSlim entered,
        ManualResetEventSlim release) : ISynthesizer
    {
        public int SampleRate => sampleRate;
        public bool Disposed { get; private set; }
        public bool DisposedWhilePreloading { get; private set; }

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => [];

        public Task PreloadAsync(CancellationToken ct = default) => Task.Run(() =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            if (Disposed) DisposedWhilePreloading = true;
        });

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void PhononVoiceStore_FoldFileNameHashes_is_order_independent()
    {
        long h1 = PhononVoiceStore.FoldFileNameHashes(["a.bin", "b.bin", "c.bin"]);
        long h2 = PhononVoiceStore.FoldFileNameHashes(["c.bin", "a.bin", "b.bin"]);
        long h3 = PhononVoiceStore.FoldFileNameHashes(["a.bin", "b.bin", "d.bin"]);

        Assert.Equal(h1, h2);
        Assert.NotEqual(h1, h3);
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
