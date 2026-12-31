using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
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
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Linux.Audio;
using VibeSuperTonic.Onnx.Shared;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

public sealed class EngineExecutionAndPreloadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-boost-{Guid.NewGuid():N}");
    private string DataDir => Path.Combine(_root, "data");
    private string ModelsRoot => Path.Combine(_root, "models");

    public EngineExecutionAndPreloadTests()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ModelsRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private HostConfig LoadedConfig(string? settingsJson = null)
    {
        if (settingsJson is not null)
            File.WriteAllText(Path.Combine(DataDir, "settings.json"), settingsJson);
        var config = new HostConfig(DataDir, ModelsRoot);
        config.Reload(force: true);
        return config;
    }

    private void InstallFakeKokoro(string voice = "af_alloy", bool includeFp32 = true, bool includeInt8 = false)
    {
        string dir = KokoroAssets.DirectoryFor(ModelsRoot);
        string voicesDir = KokoroAssets.VoicesDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(voicesDir);
        if (includeFp32) File.WriteAllBytes(Path.Combine(dir, KokoroAssets.Fp32ModelFileName), [1, 2, 3]);
        if (includeInt8) File.WriteAllBytes(Path.Combine(dir, KokoroAssets.Int8ModelFileName), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(voicesDir, voice + ".bin"), new byte[64]);
    }

    private void InstallFakePhonon(string voice = "default")
    {
        string dir = PhononAssets.DirectoryFor(ModelsRoot);
        string voicesDir = PhononAssets.VoicesDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(voicesDir);
        File.WriteAllBytes(PhononAssets.Int8ModelPathFor(ModelsRoot), [1, 2, 3]);
        File.WriteAllBytes(PhononAssets.MimiDecoderPathFor(ModelsRoot), [1, 2, 3]);
        File.WriteAllText(PhononAssets.TokenizerPathFor(ModelsRoot), "{}");
        File.WriteAllBytes(Path.Combine(voicesDir, voice + ".bin"), new byte[64]);
    }

    private void InstallFakePiper(string voice = "he_IL-shaul-phonikud", bool phonikud = true)
    {
        string dir = Path.Combine(ModelsRoot, PiperVoiceStore.FolderName, voice);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, voice + ".onnx"), "fake");
        string phonType = phonikud ? "phonikud" : "espeak";
        File.WriteAllText(Path.Combine(dir, voice + ".onnx.json"), $$"""
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "phoneme_type": "{{phonType}}",
              "espeak": { "voice": "he" },
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        var curve = new PiperRateCalibration(
            [new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 1.8)], "probe", DateTimeOffset.UtcNow);
        curve.TrySave(Path.Combine(dir, PiperVoiceStore.CalibrationFileName), out _);
    }

    private void InstallFakeBlueTts(string voice = "noa", bool includeHebrewPack = false)
    {
        string dir = BlueTtsAssets.DirectoryFor(ModelsRoot);
        string voicesDir = BlueTtsAssets.VoicesDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(voicesDir);
        foreach (string f in BlueTtsAssets.SharedCoreFiles)
            File.WriteAllText(Path.Combine(dir, f), "{}");
        File.WriteAllBytes(Path.Combine(dir, BlueTtsAssets.VectorEstimatorInt8FileName), [1, 2, 3]);
        File.WriteAllText(Path.Combine(voicesDir, voice + ".json"), "{}");
        if (includeHebrewPack)
        {
            Directory.CreateDirectory(BlueTtsAssets.RenikudDirectoryFor(ModelsRoot));
            File.WriteAllBytes(BlueTtsAssets.RenikudModelPathFor(ModelsRoot), [1, 2, 3]);
        }
    }

    private void InstallFakeSupertonic(string voice = "M1")
    {
        string onnxDir = Path.Combine(ModelsRoot, "onnx");
        string stylesDir = Path.Combine(ModelsRoot, "voice_styles");
        Directory.CreateDirectory(onnxDir);
        Directory.CreateDirectory(stylesDir);
        File.WriteAllText(Path.Combine(onnxDir, "tts.json"), "{}");
        File.WriteAllBytes(Path.Combine(onnxDir, "vocoder.onnx"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(stylesDir, voice + ".json"), "{}");
    }

    private sealed class FakeBlueTtsHebrewPhonemizer : IBlueTtsHebrewPhonemizer
    {
        public Func<bool>? OnUnload;
        public bool IsLoaded { get; set; }
        public int ResidentRamMb => IsLoaded ? BlueTtsAssets.RenikudEstimatedRamMb : 0;
        public string Phonemize(string text, CancellationToken cancellationToken = default) => text;
        public bool TryUnloadWhenIdle(Func<bool>? canUnload = null)
        {
            if (canUnload is not null && !canUnload()) return false;
            bool ok = OnUnload?.Invoke() ?? true;
            if (ok) IsLoaded = false;
            return ok;
        }
        public void Dispose() { }
    }

    private sealed class FakeSynth(
        int sampleRate = 24000,
        Func<short[]>? onSynth = null,
        Action? onPreload = null,
        bool streaming = false,
        Func<IAsyncEnumerable<StreamingAudioBlock>>? onStream = null,
        Action<string, SynthesisOptions>? onSynthInput = null,
        Action? onDispose = null,
        Action<string, SynthesisOptions, CancellationToken>? onSynthInputCt = null) : IStreamingSynthesizer
    {
        public int SampleRate => sampleRate;
        public int SynthCalls;
        public int PreloadCalls;
        public bool Disposed;

        public bool CanStream(SynthesisOptions options) => streaming;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            SynthesizeDetailed(text, options, ct).Pcm;

        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            Interlocked.Increment(ref SynthCalls);
            onSynthInput?.Invoke(text, options);
            onSynthInputCt?.Invoke(text, options, ct);
            short[] pcm = onSynth is not null ? onSynth() : [10, 20, 30];
            return new SynthesisResult(pcm, sampleRate, null);
        }

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (onStream is not null)
            {
                await foreach (var b in onStream().WithCancellation(ct))
                    yield return b;
                yield break;
            }
            var res = SynthesizeDetailed(text, options, ct);
            yield return new StreamingAudioBlock(res.Pcm, res.SampleRate, IsFinal: true);
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.Run(() =>
        {
            Interlocked.Increment(ref PreloadCalls);
            onPreload?.Invoke();
        }, ct);

        public void Dispose()
        {
            onDispose?.Invoke();
            Disposed = true;
        }
    }

    private sealed class NullSink : IAudioSink
    {
        public int SampleRate => 24000;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) { }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    // --------------------------------------------------- ResilientSynthesizer

    [Fact]
    public void ResilientSynthesizer_recovers_mid_render_and_latches_engine_gpu_off()
    {
        var log = new List<string>();
        string? latched = null;
        int unlatched = 0;
        var builtProviders = new List<(string Provider, int Threads)>();

        var gpu = new FakeSynth(24000, onSynth: () => throw new InvalidOperationException(
            "CUDA failure 100: no CUDA-capable device is detected"));
        var cpu = new FakeSynth(24000, onSynth: () => [7, 8, 9]);

        using var sut = new ResilientSynthesizer(
            "kokoro",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU pack active", FromProfile: false),
            interOpThreads: 1,
            build: (prov, thr, _) =>
            {
                builtProviders.Add((prov, thr));
                return prov == ExecutionProviders.Cuda ? gpu : cpu;
            },
            cpuFallbackDecision: () => new ExecutionDecision(4, ExecutionProviders.Cpu, "GPU fallback", FromProfile: false),
            onGpuLatchedOff: why => latched = why,
            onGpuUnlatched: () => unlatched++,
            log: log.Add);

        var r1 = sut.SynthesizeDetailed("hello", new KokoroOptions("af_alloy", "en-us"));
        var r2 = sut.SynthesizeDetailed("again", new KokoroOptions("af_alloy", "en-us"));

        Assert.Equal([7, 8, 9], r1.Pcm);
        Assert.Equal([7, 8, 9], r2.Pcm);
        Assert.Equal(ExecutionProviders.Cpu, sut.CurrentDecision.Provider);
        Assert.Equal(4, sut.CurrentDecision.Threads);
        Assert.NotNull(latched);
        Assert.Contains("CUDA failure 100", latched);
        Assert.Equal(0, unlatched);
        Assert.Equal(1, gpu.SynthCalls);
        Assert.Equal(2, cpu.SynthCalls);
        Assert.Equal([(ExecutionProviders.Cuda, 4), (ExecutionProviders.Cpu, 4)], builtProviders);
        Assert.True(SpinWait.SpinUntil(() => gpu.Disposed, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ResilientSynthesizer_recovers_during_PreloadAsync_and_build_failure()
    {
        string? latched = null;

        // Case 1: constructor build throws on GPU -> builds CPU immediately.
        var cpuBuilt = new FakeSynth(24000);
        using (var sut = new ResilientSynthesizer(
            "piper",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU pack active", FromProfile: false),
            interOpThreads: 1,
            build: (prov, _, _) => prov == ExecutionProviders.Cuda
                ? throw new InvalidOperationException("CUDA out of memory")
                : cpuBuilt,
            cpuFallbackDecision: () => new ExecutionDecision(4, ExecutionProviders.Cpu, "GPU fallback", FromProfile: false),
            onGpuLatchedOff: why => latched = why,
            onGpuUnlatched: () => { },
            log: _ => { }))
        {
            Assert.Equal(ExecutionProviders.Cpu, sut.CurrentDecision.Provider);
            Assert.Contains("out of memory", latched);
        }

        // Case 2: PreloadAsync fails on GPU -> falls back and preloads CPU.
        latched = null;
        var gpuPreload = new FakeSynth(24000, onPreload: () => throw new InvalidOperationException("CUDA driver version insufficient"));
        var cpuPreload = new FakeSynth(24000);
        using (var sut = new ResilientSynthesizer(
            "kokoro",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU pack active", FromProfile: false),
            interOpThreads: 1,
            build: (prov, _, _) => prov == ExecutionProviders.Cuda ? gpuPreload : cpuPreload,
            cpuFallbackDecision: () => new ExecutionDecision(4, ExecutionProviders.Cpu, "GPU fallback", FromProfile: false),
            onGpuLatchedOff: why => latched = why,
            onGpuUnlatched: () => { },
            log: _ => { }))
        {
            await sut.PreloadAsync();
            Assert.Equal(ExecutionProviders.Cpu, sut.CurrentDecision.Provider);
            Assert.Equal(1, cpuPreload.PreloadCalls);
            Assert.NotNull(latched);
        }
    }

    [Fact]
    public void ResilientSynthesizer_does_not_latch_on_cancellation_missing_file_or_same_cpu_error()
    {
        int latchedCount = 0;
        int unlatchedCount = 0;

        // FileNotFoundException must NOT fall back or latch.
        var missingFileGpu = new FakeSynth(24000, onSynth: () => throw new FileNotFoundException("missing.bin"));
        using (var sut = new ResilientSynthesizer(
            "kokoro",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            1,
            (prov, _, _) => prov == ExecutionProviders.Cuda ? missingFileGpu : throw new Exception("must not build CPU"),
            () => new ExecutionDecision(4, ExecutionProviders.Cpu, "fb", FromProfile: false),
            _ => latchedCount++,
            () => unlatchedCount++,
            _ => { }))
        {
            Assert.Throws<FileNotFoundException>(() => sut.Synthesize("hi", new KokoroOptions("af_alloy", "en-us")));
            Assert.Equal(0, latchedCount);
            Assert.Equal(ExecutionProviders.Cuda, sut.CurrentDecision.Provider);
        }

        // Same exception type on both GPU and CPU (corrupt graph) -> unlatches false GPU blame!
        var corruptGpu = new FakeSynth(24000, onSynth: () => throw new InvalidDataException("corrupt onnx"));
        var corruptCpu = new FakeSynth(24000, onSynth: () => throw new InvalidDataException("corrupt onnx"));
        using (var sut = new ResilientSynthesizer(
            "kokoro",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            1,
            (prov, _, _) => prov == ExecutionProviders.Cuda ? corruptGpu : corruptCpu,
            () => new ExecutionDecision(4, ExecutionProviders.Cpu, "fb", FromProfile: false),
            _ => latchedCount++,
            () => unlatchedCount++,
            _ => { }))
        {
            Assert.Throws<InvalidDataException>(() => sut.Synthesize("hi", new KokoroOptions("af_alloy", "en-us")));
            Assert.Equal(1, latchedCount);
            Assert.Equal(1, unlatchedCount);
        }
    }

    [Fact]
    public async Task ResilientSynthesizer_streaming_failure_before_first_block_falls_back_to_cpu()
    {
        static async IAsyncEnumerable<StreamingAudioBlock> FailingStream()
        {
            await Task.Yield();
            throw new InvalidOperationException("CUDA kernel failed");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        static async IAsyncEnumerable<StreamingAudioBlock> CpuStream()
        {
            await Task.Yield();
            yield return new StreamingAudioBlock([1, 2], 24000, IsFinal: false);
            yield return new StreamingAudioBlock([3, 4], 24000, IsFinal: true);
        }

        string? latched = null;
        var gpu = new FakeSynth(24000, streaming: true, onStream: FailingStream);
        var cpu = new FakeSynth(24000, streaming: true, onStream: CpuStream);

        using var sut = new ResilientSynthesizer(
            "stream-test",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            1,
            (prov, _, _) => prov == ExecutionProviders.Cuda ? gpu : cpu,
            () => new ExecutionDecision(4, ExecutionProviders.Cpu, "GPU fallback", FromProfile: false),
            why => latched = why,
            () => { },
            _ => { });

        var blocks = new List<StreamingAudioBlock>();
        await foreach (var b in sut.SynthesizeStreamAsync("hello", new PhononOptions("default")))
            blocks.Add(b);

        Assert.Equal(2, blocks.Count);
        Assert.Equal([1, 2], blocks[0].Pcm);
        Assert.Equal([3, 4], blocks[1].Pcm);
        Assert.Equal(ExecutionProviders.Cpu, sut.CurrentDecision.Provider);
        Assert.NotNull(latched);
    }

    [Fact]
    public void After_mid_render_gpu_fallback_next_Select_reuses_latched_cpu_slot_without_rebuilding()
    {
        InstallFakeKokoro("af_alloy", includeFp32: true);
        var config = LoadedConfig("""{ "VoiceId": "kokoro:af_alloy" }""");
        int factoryBuilds = 0;

        var coordinator = new EngineExecutionCoordinator(
            config,
            gpuProvider: ExecutionProviders.Cuda,
            startupGpuUnavailable: null,
            log: _ => { },
            processorCount: () => 20,
            powerState: () => PowerStates.Ac);

        using var registry = TestRegistryFactory.Create(
            new FakeSynth(44100), config.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            startIdleTimer: false);

        registry.RegisterProvider(new KokoroEngineProvider(
            config.KokoroVoices,
            (_, precision) =>
            {
                factoryBuilds++;
                return coordinator.BuildWithFallback(
                    VoiceEngine.Kokoro,
                    precision,
                    (prov, _, _) => prov == ExecutionProviders.Cuda
                        ? new FakeSynth(24000, onSynth: () => throw new InvalidOperationException("CUDA failure 100"))
                        : new FakeSynth(24000, onSynth: () => [42]));
            },
            resolveExecution: p => coordinator.Decide(VoiceEngine.Kokoro, p),
            resolveInterOp: () => coordinator.InterOpThreads));

        Assert.Null(registry.Select("kokoro:af_alloy").Error);
        Assert.Equal(1, factoryBuilds);

        // First synthesis triggers mid-render CUDA -> CPU fallback and latches Kokoro GPU off.
        short[] pcm = registry.Synthesize("hello", new KokoroOptions("af_alloy", "en-us"));
        Assert.Equal([42], pcm);
        Assert.True(coordinator.IsEngineGpuLatchedOff(VoiceEngine.Kokoro));

        // Next Select sees live slot is ALREADY running CPU|4|1 matching the latched policy -> ZERO rebuilds!
        Assert.Null(registry.Select("kokoro:af_alloy").Error);
        Assert.Equal(1, factoryBuilds);
    }

    // ---------------------------------------- Coordinator + Registry AC/Battery & Status/Diagnostics

    [Fact]
    public void EngineRegistry_rebuilds_idle_slot_on_AC_to_battery_transition_and_keeps_pinned_slot_safe()
    {
        InstallFakeKokoro("af_alloy", includeFp32: true);
        var config = LoadedConfig("""{ "VoiceId": "kokoro:af_alloy" }""");
        string power = PowerStates.Ac;
        var built = new List<(string Provider, int Threads, FakeSynth Synth)>();

        var coordinator = new EngineExecutionCoordinator(
            config,
            gpuProvider: ExecutionProviders.Cuda,
            startupGpuUnavailable: null,
            log: _ => { },
            processorCount: () => 20,
            powerState: () => power);

        using var registry = TestRegistryFactory.Create(
            new FakeSynth(44100), config.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            startIdleTimer: false);

        registry.RegisterProvider(new KokoroEngineProvider(
            config.KokoroVoices,
            (_, precision) => coordinator.BuildWithFallback(
                VoiceEngine.Kokoro,
                precision,
                (prov, intra, _) =>
                {
                    var s = new FakeSynth(24000);
                    built.Add((prov, intra, s));
                    return s;
                }),
            resolveExecution: p => coordinator.Decide(VoiceEngine.Kokoro, p),
            resolveInterOp: () => coordinator.InterOpThreads));

        // 1. On AC -> builds CUDA with 4 threads!
        Assert.Null(registry.Select("kokoro:af_alloy").Error);
        Assert.Single(built);
        Assert.Equal((ExecutionProviders.Cuda, 4), (built[0].Provider, built[0].Threads));

        // 2. While pinned, transitioning to battery MUST NOT evict the active CUDA slot mid-render!
        Assert.Null(registry.Select("kokoro:af_alloy", out var lease).Error);
        power = PowerStates.Battery;
        using (lease)
        {
            Assert.Null(registry.Select("kokoro:af_alloy").Error);
            Assert.Single(built); // still pinned, no rebuild!
            Assert.False(built[0].Synth.Disposed);
        }

        // 3. Once unpinned and idle, next Select rebuilds cleanly on CPU with 4 threads!
        Assert.Null(registry.Select("kokoro:af_alloy").Error);
        Assert.Equal(2, built.Count);
        Assert.Equal((ExecutionProviders.Cpu, 4), (built[1].Provider, built[1].Threads));
        Assert.True(SpinWait.SpinUntil(() => built[0].Synth.Disposed, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Status_config_and_diagnostics_truthfully_report_active_engine_provider_and_threads()
    {
        InstallFakeKokoro("af_alloy", includeFp32: true, includeInt8: true);
        InstallFakePhonon("default");
        var config = LoadedConfig("""{ "VoiceId": "kokoro:af_alloy", "OnnxInterOpThreads": 2 }""");

        // Supertonic runs CUDA with 2 threads (from Supertonic benchmark).
        var supertonicDecision = new ExecutionDecision(2, ExecutionProviders.Cuda, "benchmark 2026-09-01", FromProfile: true);
        using var switcher = new ResilientSynthesizer(
            "supertonic",
            supertonicDecision,
            interOpThreads: 1,
            (_, _, _) => new FakeSynth(44100),
            cpuFallbackDecision: () => supertonicDecision,
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: new FakeSynth(44100));

        var coordinator = new EngineExecutionCoordinator(
            config,
            ExecutionProviders.Cuda,
            startupGpuUnavailable: null,
            log: _ => { },
            processorCount: () => 20,
            powerState: () => PowerStates.Ac);

        using var registry = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(
                    switcher,
                    modelsRoot: ModelsRoot,
                    resolveExecution: _ => supertonicDecision,
                    resolveInterOp: () => coordinator.InterOpThreads),
                new PiperEngineProvider(config.PiperVoices, _ => new FakeSynth(22050)),
            ]);

        registry.RegisterProvider(new KokoroEngineProvider(
            config.KokoroVoices,
            (_, p) => coordinator.BuildWithFallback(VoiceEngine.Kokoro, p, (_, _, _) => new FakeSynth(24000)),
            resolveExecution: p => coordinator.Decide(VoiceEngine.Kokoro, p),
            resolveInterOp: () => coordinator.InterOpThreads));

        registry.RegisterProvider(new PhononEngineProvider(
            config.PhononVoices,
            paths => coordinator.BuildWithFallback(VoiceEngine.Phonon, paths.Precision, (_, _, _) => new FakeSynth(24000, streaming: true)),
            resolveExecution: p => coordinator.Decide(VoiceEngine.Phonon, p),
            resolveInterOp: () => coordinator.InterOpThreads));

        var tracker = new DiagnosticsTracker();
        var wrapped = new DiagnosticSynthesizer(registry, tracker);
        using var session = new SpeechSession(wrapped, new NullSink());
        using var server = new DaemonServer(
            new DaemonOptions(Version: "0.4.0"), config, wrapped, session,
            engines: registry, diagnostics: tracker);

        // 1. Active voice = Kokoro FP32 -> CUDA, 4 threads (NOT Supertonic's 2 threads!).
        var stKokoro = server.Invoke(new Request { Verb = RequestVerb.Status }).Status!;
        var cfgKokoro = server.Invoke(new Request { Verb = RequestVerb.Config }).Config!;
        var diagKokoro = server.Invoke(new Request { Verb = RequestVerb.Diagnostics }).Diagnostics!;

        Assert.Equal("kokoro", stKokoro.Engine);
        Assert.Contains("CUDA, 4 threads", stKokoro.Inference);
        Assert.Equal(ExecutionProviders.Cuda, cfgKokoro.Provider);
        Assert.Equal(4, cfgKokoro.IntraOpThreads);
        Assert.Equal(ExecutionProviders.Cuda, diagKokoro.Provider);
        Assert.Equal(4, diagKokoro.OnnxThreads);
        Assert.Equal(2, diagKokoro.OnnxInterOpThreads);
        Assert.False(diagKokoro.ProfileApplied);

        // 2. Switch configured voice to Phonon (INT8) -> CPU, 4 threads!
        File.WriteAllText(Path.Combine(DataDir, "settings.json"), """{ "VoiceId": "phonon:default", "OnnxInterOpThreads": 2 }""");
        config.Reload(force: true);

        var stPhonon = server.Invoke(new Request { Verb = RequestVerb.Status }).Status!;
        var cfgPhonon = server.Invoke(new Request { Verb = RequestVerb.Config }).Config!;
        var diagPhonon = server.Invoke(new Request { Verb = RequestVerb.Diagnostics }).Diagnostics!;

        Assert.Equal("phonon", stPhonon.Engine);
        Assert.Contains("CPU, 4 threads", stPhonon.Inference);
        Assert.Equal(ExecutionProviders.Cpu, cfgPhonon.Provider);
        Assert.Equal(4, cfgPhonon.IntraOpThreads);
        Assert.Equal(ExecutionProviders.Cpu, diagPhonon.Provider);
        Assert.Equal(4, diagPhonon.OnnxThreads);

        // 3. Switch configured voice to Supertonic M1 -> CUDA, 2 threads (Supertonic benchmark)!
        File.WriteAllText(Path.Combine(DataDir, "settings.json"), """{ "VoiceId": "supertonic:M1", "OnnxInterOpThreads": 2 }""");
        config.Reload(force: true);

        var stSuper = server.Invoke(new Request { Verb = RequestVerb.Status }).Status!;
        var diagSuper = server.Invoke(new Request { Verb = RequestVerb.Diagnostics }).Diagnostics!;

        Assert.Equal("supertonic", stSuper.Engine);
        Assert.Contains("CUDA, 2 threads", stSuper.Inference);
        Assert.Equal(ExecutionProviders.Cuda, diagSuper.Provider);
        Assert.Equal(2, diagSuper.OnnxThreads);
        Assert.True(diagSuper.ProfileApplied);
    }

    // --------------------------------------------------- Budgets & Preload

    [Fact]
    public void Default_budgets_fit_mixed_language_kokoro_piper_phonikud_and_supertonic_without_eviction()
    {
        Assert.Equal(1536L * 1024 * 1024, OptCacheManager.DefaultMaxBytes);
        var cfg = LoadedConfig();
        Assert.Equal(1536, cfg.Settings.MaxOptCacheMb);
        if (Environment.Is64BitProcess)
            Assert.Equal(2560, EngineRegistry.DefaultMaxResidentModelMb);

        InstallFakeKokoro("af_alloy", includeFp32: true);
        InstallFakePiper("he_IL-shaul-phonikud", phonikud: true);

        var kokoroSynth = new FakeSynth(24000);
        var piperSynth = new FakeSynth(22050);
        bool phonikudLoaded = true;
        int phonikudUnloads = 0;

        using var registry = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            precisionForVoice: v => cfg.PrecisionFor(v),
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(new FakeSynth(44100)),
                new PiperEngineProvider(
                    cfg.PiperVoices,
                    _ => piperSynth,
                    isPhonikudResident: () => phonikudLoaded,
                    tryUnloadPhonikudGuarded: _ => { phonikudUnloads++; phonikudLoaded = false; return true; },
                    phonikudRamMb: () => 640),
            ]);

        registry.RegisterProvider(new KokoroEngineProvider(cfg.KokoroVoices, (_, _) => kokoroSynth));

        // Load Kokoro FP32 (710 MB) + Hebrew Piper (180 MB) + Phonikud (640 MB) = 1530 MB:
        // Previously exceeded 1500 MB and thrashed Kokoro 3x inside a single mixed-language utterance!
        Assert.Null(registry.Select("kokoro:af_alloy").Error);
        Assert.Null(registry.Select("piper:he_IL-shaul-phonikud").Error);
        Assert.Null(registry.Select("kokoro:af_alloy").Error);

        Assert.False(kokoroSynth.Disposed, "Kokoro FP32 should not be evicted during mixed-language HE/EN reading.");
        Assert.False(piperSynth.Disposed, "Hebrew Piper should remain resident alongside Kokoro FP32.");
        Assert.Equal(0, phonikudUnloads);
        Assert.Equal(1530, registry.ResidentModelMb);
    }

    [Fact]
    public async Task PreloadActiveIfInstalledAsync_skips_missing_models_and_preloads_installed_kokoro()
    {
        // Case 1: Fresh install with NO models on disk -> no-op, zero preload calls.
        var emptyCfg = LoadedConfig("""{ "DefaultVoice": "M1" }""");
        var stSynth = new FakeSynth(44100);
        using (var emptyReg = TestRegistryFactory.Create(
            stSynth, emptyCfg.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false))
        using (var emptySession = new SpeechSession(emptyReg, new NullSink()))
        using (var emptyServer = new DaemonServer(new DaemonOptions(), emptyCfg, emptyReg, emptySession, engines: emptyReg))
        {
            emptyServer.RunStartupSelection();
            await emptyServer.PreloadActiveIfInstalledAsync(CancellationToken.None);
            Assert.Equal(0, stSynth.PreloadCalls);
            Assert.False(emptyServer.Invoke(new Request { Verb = RequestVerb.Status }).Status!.ModelLoaded);
        }

        // Case 2: Kokoro installed and selected -> PreloadActiveIfInstalledAsync warms it!
        InstallFakeKokoro("af_alloy", includeFp32: true);
        var kokoroCfg = LoadedConfig("""{ "VoiceId": "kokoro:af_alloy" }""");
        var kokoroSynth = new FakeSynth(24000);
        using (var reg = TestRegistryFactory.Create(
            stSynth, kokoroCfg.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => kokoroCfg.PrecisionFor(v), startIdleTimer: false))
        {
            reg.RegisterProvider(new KokoroEngineProvider(kokoroCfg.KokoroVoices, (_, _) => kokoroSynth));
            using var session = new SpeechSession(reg, new NullSink());
            using var server = new DaemonServer(new DaemonOptions(), kokoroCfg, reg, session, engines: reg);

            server.RunStartupSelection();
            await server.PreloadActiveIfInstalledAsync(CancellationToken.None);

            Assert.Equal(1, kokoroSynth.PreloadCalls);
            Assert.True(server.Invoke(new Request { Verb = RequestVerb.Status }).Status!.ModelLoaded);
        }
    }

    // --------------------------------------------------- PortalCopyKey warm restore

    [Fact]
    public void PortalCopyKey_TryWarmSavedSession_starts_only_when_token_exists()
    {
        string noTokDir = Path.Combine(_root, "notok");
        string withTokDir = Path.Combine(_root, "withtok");
        Directory.CreateDirectory(noTokDir);
        Directory.CreateDirectory(withTokDir);
        File.WriteAllText(Path.Combine(withTokDir, "remotedesktop.token"), "saved-token-123");

        int noTokCalls = 0;
        using (var p1 = new PortalCopyKey(noTokDir, _ => { }, () => { Interlocked.Increment(ref noTokCalls); return Task.CompletedTask; }))
        {
            p1.TryWarmSavedSession();
            Thread.Sleep(50);
            Assert.Equal(0, Volatile.Read(ref noTokCalls));
        }

        using var warmed = new ManualResetEventSlim(false);
        using (var p2 = new PortalCopyKey(withTokDir, _ => { }, () => { warmed.Set(); return Task.CompletedTask; }))
        {
            p2.TryWarmSavedSession();
            Assert.True(warmed.Wait(TimeSpan.FromSeconds(5)), "TryWarmSavedSession should restore saved token in background.");
        }
    }

    // --------------------------------------------------- Review regression tests

    [Fact]
    public async Task ResilientSynthesizer_mid_stream_failure_after_first_block_latches_gpu_off_without_double_audio()
    {
        static async IAsyncEnumerable<StreamingAudioBlock> FailAfterFirstBlock()
        {
            await Task.Yield();
            yield return new StreamingAudioBlock([10, 20], 24000, IsFinal: false);
            throw new InvalidOperationException("CUDA out of memory mid-stream");
        }

        static async IAsyncEnumerable<StreamingAudioBlock> CpuStream()
        {
            await Task.Yield();
            yield return new StreamingAudioBlock([30, 40], 24000, IsFinal: true);
        }

        string? latched = null;
        int gpuStreamCalls = 0;
        var gpu = new FakeSynth(24000, streaming: true, onStream: () =>
        {
            Interlocked.Increment(ref gpuStreamCalls);
            return FailAfterFirstBlock();
        });
        var cpu = new FakeSynth(24000, streaming: true, onStream: CpuStream);

        using var sut = new ResilientSynthesizer(
            "stream-mid-fail",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            1,
            (prov, _, _) => prov == ExecutionProviders.Cuda ? gpu : cpu,
            () => new ExecutionDecision(4, ExecutionProviders.Cpu, "GPU fallback", FromProfile: false),
            why => latched = why,
            () => { },
            _ => { });

        // Utterance 1: yields block 1 once, then propagates mid-stream GPU error (no replay/double audio)
        // while still latching GPU off and swapping _current to CPU.
        var firstBlocks = new List<StreamingAudioBlock>();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var b in sut.SynthesizeStreamAsync("hello", new PhononOptions("default")))
                firstBlocks.Add(b);
        });

        Assert.Single(firstBlocks);
        Assert.Equal([10, 20], firstBlocks[0].Pcm);
        Assert.NotNull(latched);
        Assert.Contains("out of memory", latched);
        Assert.Equal(ExecutionProviders.Cpu, sut.CurrentDecision.Provider);
        Assert.True(SpinWait.SpinUntil(() => gpu.Disposed, TimeSpan.FromSeconds(5)));

        // Utterance 2: immediately runs on CPU without touching GPU again.
        var secondBlocks = new List<StreamingAudioBlock>();
        await foreach (var b in sut.SynthesizeStreamAsync("again", new PhononOptions("default")))
            secondBlocks.Add(b);

        Assert.Single(secondBlocks);
        Assert.Equal([30, 40], secondBlocks[0].Pcm);
        Assert.Equal(1, Volatile.Read(ref gpuStreamCalls));
    }

    [Fact]
    public void ResilientSynthesizer_unlatches_on_same_cpu_build_error_and_clears_false_fallback_reason()
    {
        // Case A: GPU fails with InvalidDataException AND CPU _build fails with InvalidDataException -> must unlatch!
        int latchedA = 0, unlatchedA = 0;
        var badGpuA = new FakeSynth(24000, onSynth: () => throw new InvalidDataException("corrupt model"));
        using (var sutA = new ResilientSynthesizer(
            "kokoro",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            1,
            (prov, _, _) => prov == ExecutionProviders.Cuda
                ? badGpuA
                : throw new InvalidDataException("corrupt model on cpu build"),
            () => new ExecutionDecision(4, ExecutionProviders.Cpu, "GPU fallback — corrupt", FromProfile: false),
            _ => latchedA++,
            () => unlatchedA++,
            _ => { }))
        {
            Assert.Throws<InvalidDataException>(() => sutA.Synthesize("hi", new KokoroOptions("af_alloy", "en-us")));
            Assert.Equal(1, latchedA);
            Assert.Equal(1, unlatchedA);
        }

        // Case B: GPU fails with InvalidDataException, CPU builds then fails with InvalidDataException ->
        // must unlatch AND clear the false "GPU fallback" blame from CurrentDecision.Reason.
        int latchedB = 0, unlatchedB = 0;
        var badGpuB = new FakeSynth(24000, onSynth: () => throw new InvalidDataException("corrupt"));
        var badCpuB = new FakeSynth(24000, onSynth: () => throw new InvalidDataException("corrupt"));
        using (var sutB = new ResilientSynthesizer(
            "kokoro",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            1,
            (prov, _, _) => prov == ExecutionProviders.Cuda ? badGpuB : badCpuB,
            () => new ExecutionDecision(4, ExecutionProviders.Cpu, "GPU fallback — corrupt", FromProfile: false),
            _ => latchedB++,
            () => unlatchedB++,
            _ => { }))
        {
            Assert.Throws<InvalidDataException>(() => sutB.Synthesize("hi", new KokoroOptions("af_alloy", "en-us")));
            Assert.Equal(1, latchedB);
            Assert.Equal(1, unlatchedB);
            Assert.DoesNotContain("GPU fallback", sutB.CurrentDecision.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("unlatched", sutB.CurrentDecision.Reason, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void EngineExecutionCoordinator_recomputes_machine_freshly_when_settings_TotalStep_changes()
    {
        var config = LoadedConfig("""{ "DefaultVoice": "M1", "TotalStep": 8 }""");
        var benchMachine = MachineFacts.Current(
            ModelsRoot, totalStep: 8, voice: "M1", language: "en",
            engine: EngineCapabilities.Supertonic.Key,
            precision: EngineCapabilities.Supertonic.DefaultPrecision) with
        {
            LogicalProcessors = 20,
            PowerState = PowerStates.Ac,
        };
        var cpuBeatGpu = new BenchmarkProfile(
            Threads: 4,
            Provider: ExecutionProviders.Cpu,
            MeasuredUtc: "2026-09-01T12:00:00Z",
            Machine: benchMachine,
            Table:
            [
                new BenchmarkRow("4", 4, ExecutionProviders.Cpu, 300, 0.12, 4.0, 1.2),
                new BenchmarkRow("cuda (2)", 2, ExecutionProviders.Cuda, 800, 0.32, 1.0, 0.8),
            ],
            NotVaried: ["inter-op=1"],
            SampleSeconds: 4.0);
        Assert.True(BenchmarkStore.TrySaveFor(LinuxDataPaths.BenchmarkFile(DataDir), cpuBeatGpu, out _));

        var coordinator = new EngineExecutionCoordinator(
            config,
            gpuProvider: ExecutionProviders.Cuda,
            startupGpuUnavailable: null,
            log: _ => { },
            processorCount: () => 20,
            powerState: () => PowerStates.Ac);

        // At TotalStep=8, Supertonic's benchmark matches and says CUDA was slower -> Supertonic stays on CPU.
        // Kokoro ignores Supertonic's stored profile and uses CUDA.
        var at8 = coordinator.Decide(VoiceEngine.Supertonic, EngineCapabilities.PrecisionFp32);
        Assert.Equal(ExecutionProviders.Cpu, at8.Provider);
        Assert.True(at8.FromProfile);
        Assert.Contains("slower", at8.Reason);

        var kokoroAt8 = coordinator.Decide(VoiceEngine.Kokoro, EngineCapabilities.PrecisionFp32);
        Assert.Equal(ExecutionProviders.Cuda, kokoroAt8.Provider);
        Assert.False(kokoroAt8.FromProfile);

        // Edit settings.json to TotalStep=12 WITHOUT modifying benchmark.json ->
        // Supertonic's benchmark is now stale and no longer applies, while Kokoro continues to ignore it.
        File.WriteAllText(Path.Combine(DataDir, "settings.json"), """{ "DefaultVoice": "M1", "TotalStep": 12 }""");
        config.Reload(force: true);

        var at12 = coordinator.Decide(VoiceEngine.Supertonic, EngineCapabilities.PrecisionFp32);
        Assert.False(at12.FromProfile);
        Assert.Contains("does not apply", at12.Reason);
        Assert.DoesNotContain("slower", at12.Reason);

        var kokoroAt12 = coordinator.Decide(VoiceEngine.Kokoro, EngineCapabilities.PrecisionFp32);
        Assert.Equal(ExecutionProviders.Cuda, kokoroAt12.Provider);
        Assert.False(kokoroAt12.FromProfile);
    }

    [Fact]
    public void EngineRegistry_retires_unpinned_auxiliary_slot_on_AC_to_battery_while_primary_is_busy()
    {
        InstallFakeKokoro("af_alloy", includeFp32: true);
        var config = LoadedConfig("""{ "DefaultVoice": "M1" }""");
        string power = PowerStates.Ac;
        SpeechStateProbe probe = SpeechStateProbe.Idle;
        var built = new List<(string Provider, int Threads, FakeSynth Synth)>();

        var coordinator = new EngineExecutionCoordinator(
            config,
            gpuProvider: ExecutionProviders.Cuda,
            startupGpuUnavailable: null,
            log: _ => { },
            processorCount: () => 20,
            powerState: () => power);

        using var registry = TestRegistryFactory.Create(
            new FakeSynth(44100), config.PiperVoices, _ => new FakeSynth(22050),
            () => probe, _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            startIdleTimer: false);

        registry.RegisterProvider(new KokoroEngineProvider(
            config.KokoroVoices,
            (_, precision) => coordinator.BuildWithFallback(
                VoiceEngine.Kokoro,
                precision,
                (prov, intra, _) =>
                {
                    var s = new FakeSynth(24000);
                    built.Add((prov, intra, s));
                    return s;
                }),
            resolveExecution: p => coordinator.Decide(VoiceEngine.Kokoro, p),
            resolveInterOp: () => coordinator.InterOpThreads));

        // Load auxiliary Kokoro slot on AC (primary remains Supertonic).
        using (var firstLease = registry.PinVoice("kokoro:af_alloy"))
            Assert.NotNull(firstLease);
        Assert.Single(built);
        Assert.Equal(ExecutionProviders.Cuda, built[0].Provider);

        // Transition to battery while primary Supertonic utterance is actively speaking (Busy),
        // then pin unpinned auxiliary Kokoro for Run 2 -> must retire stale CUDA slot and rebuild CPU!
        power = PowerStates.Battery;
        probe = SpeechStateProbe.Busy;
        using (var secondLease = registry.PinVoice("kokoro:af_alloy"))
            Assert.NotNull(secondLease);

        Assert.Equal(2, built.Count);
        Assert.Equal((ExecutionProviders.Cpu, 4), (built[1].Provider, built[1].Threads));
        Assert.True(SpinWait.SpinUntil(() => built[0].Synth.Disposed, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task PreloadActiveIfInstalledAsync_skips_empty_supertonic_onnx_directory()
    {
        Directory.CreateDirectory(Path.Combine(ModelsRoot, "onnx"));
        var cfg = LoadedConfig("""{ "DefaultVoice": "M1" }""");
        var stSynth = new FakeSynth(44100);
        using var reg = TestRegistryFactory.Create(
            stSynth, cfg.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        using var session = new SpeechSession(reg, new NullSink());
        using var server = new DaemonServer(new DaemonOptions(), cfg, reg, session, engines: reg);

        server.RunStartupSelection();
        await server.PreloadActiveIfInstalledAsync(CancellationToken.None);

        Assert.Equal(0, stSynth.PreloadCalls);
        Assert.False(server.Invoke(new Request { Verb = RequestVerb.Status }).Status!.ModelLoaded);
    }

    // --------------------------------------------------- Startup warmup across all GPU engines

    [Fact]
    public void BuildStartupWarmupSteps_bluetts_en_only_skips_hebrew_and_bilingual_warms_en_then_he()
    {
        // 1. Without Hebrew pack: EN-only step, zero Hebrew step.
        InstallFakeBlueTts("noa", includeHebrewPack: false);
        var cfgNoHe = LoadedConfig("""{ "VoiceId": "bluetts:noa", "AutoDetectLanguage": true, "LanguageVoices": { "he": "bluetts:noa", "en": "bluetts:noa" } }""");
        var stepsNoHe = cfgNoHe.BuildStartupWarmupSteps(VoiceEngine.BlueTts, "noa");
        Assert.Single(stepsNoHe);
        var enOnlyOpt = Assert.IsType<BlueTtsOptions>(stepsNoHe[0].Options);
        Assert.Equal("en", enOnlyOpt.Language);
        Assert.Equal(1, enOnlyOpt.TotalStep);
        Assert.Equal("Hi.", stepsNoHe[0].Text);

        // 2. Language=he WITHOUT Hebrew pack: safely falls back to EN warmup instead of failing on missing RenikudPlus.
        var cfgHeNoPack = LoadedConfig("""{ "VoiceId": "bluetts:noa", "Language": "he", "AutoDetectLanguage": false }""");
        var stepsHeNoPack = cfgHeNoPack.BuildStartupWarmupSteps(VoiceEngine.BlueTts, "noa");
        Assert.Single(stepsHeNoPack);
        Assert.Equal("en", Assert.IsType<BlueTtsOptions>(stepsHeNoPack[0].Options).Language);

        // 3. With Hebrew pack installed, AutoDetectLanguage=false, Language=en: still EN-only (0 MB RenikudPlus).
        InstallFakeBlueTts("noa", includeHebrewPack: true);
        var cfgEnExplicit = LoadedConfig("""{ "VoiceId": "bluetts:noa", "Language": "en", "AutoDetectLanguage": false }""");
        var stepsEnExplicit = cfgEnExplicit.BuildStartupWarmupSteps(VoiceEngine.BlueTts, "noa");
        Assert.Single(stepsEnExplicit);
        Assert.Equal("en", Assert.IsType<BlueTtsOptions>(stepsEnExplicit[0].Options).Language);

        // 4. Live bilingual config (AutoDetectLanguage=true, LanguageVoices he+en -> bluetts:noa): EN then HE!
        var cfgBilingual = LoadedConfig("""{ "VoiceId": "bluetts:noa", "AutoDetectLanguage": true, "LanguageVoices": { "he": "bluetts:noa", "en": "bluetts:noa" } }""");
        var stepsBilingual = cfgBilingual.BuildStartupWarmupSteps(VoiceEngine.BlueTts, "noa");
        Assert.Equal(2, stepsBilingual.Count);
        var s0 = Assert.IsType<BlueTtsOptions>(stepsBilingual[0].Options);
        var s1 = Assert.IsType<BlueTtsOptions>(stepsBilingual[1].Options);
        Assert.Equal(("Hi.", "en", 1), (stepsBilingual[0].Text, s0.Language, s0.TotalStep));
        Assert.Equal(("שלום", "he", 1), (stepsBilingual[1].Text, s1.Language, s1.TotalStep));

        // 5. AutoDetectLanguage=true but Hebrew routed to installed Piper voice: do NOT warm BlueTTS Hebrew!
        InstallFakePiper("he_IL-shaul-phonikud", phonikud: true);
        var cfgHeOnPiper = LoadedConfig("""{ "VoiceId": "bluetts:noa", "AutoDetectLanguage": true, "LanguageVoices": { "he": "piper:he_IL-shaul-phonikud", "en": "bluetts:noa" } }""");
        var stepsHeOnPiper = cfgHeOnPiper.BuildStartupWarmupSteps(VoiceEngine.BlueTts, "noa");
        Assert.Single(stepsHeOnPiper);
        Assert.Equal("en", Assert.IsType<BlueTtsOptions>(stepsHeOnPiper[0].Options).Language);

        // 6. Pure Hebrew BlueTTS config (Language=he, AutoDetectLanguage=false): single HE warmup.
        var cfgPureHe = LoadedConfig("""{ "VoiceId": "bluetts:noa", "Language": "he", "AutoDetectLanguage": false }""");
        var stepsPureHe = cfgPureHe.BuildStartupWarmupSteps(VoiceEngine.BlueTts, "noa");
        Assert.Single(stepsPureHe);
        Assert.Equal(("שלום", "he"), (stepsPureHe[0].Text, Assert.IsType<BlueTtsOptions>(stepsPureHe[0].Options).Language));
    }

    [Fact]
    public async Task PreloadAsync_warms_bluetts_piper_and_supertonic_without_polluting_usage_stats_or_running_while_busy()
    {
        InstallFakeBlueTts("noa", includeHebrewPack: true);
        InstallFakePiper("he_IL-shaul-phonikud", phonikud: true);
        InstallFakeSupertonic("F2");

        // --- A. BlueTTS bilingual GPU warmup runs both EN and HE steps (and triggers GPU fallback if GPU fails).
        var blueCfg = LoadedConfig("""{ "VoiceId": "bluetts:noa", "AutoDetectLanguage": true, "LanguageVoices": { "he": "bluetts:noa", "en": "bluetts:noa" } }""");
        var blueWarmCalls = new List<(string Provider, string Text, string Lang)>();
        bool blueGpuFailedOnce = false;
        var blueCoord = new EngineExecutionCoordinator(
            blueCfg, ExecutionProviders.Cuda, startupGpuUnavailable: null, log: _ => { },
            processorCount: () => 20, powerState: () => PowerStates.Ac);

        using (var reg = TestRegistryFactory.Create(
            new FakeSynth(44100), blueCfg.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => blueCfg.PrecisionFor(v),
            startIdleTimer: false,
            resolveWarmupSteps: (eng, bare) => blueCfg.BuildStartupWarmupSteps(eng, bare)))
        {
            reg.RegisterProvider(new BlueTtsEngineProvider(
                blueCfg.BlueTtsVoices,
                precision => blueCoord.BuildWithFallback(
                    VoiceEngine.BlueTts,
                    precision,
                    (prov, _, _) => new FakeSynth(44100, onSynthInput: (txt, opts) =>
                    {
                        var bo = Assert.IsType<BlueTtsOptions>(opts);
                        blueWarmCalls.Add((prov, txt, bo.Language));
                        if (prov == ExecutionProviders.Cuda && !blueGpuFailedOnce)
                        {
                            blueGpuFailedOnce = true;
                            throw new InvalidOperationException("CUDA failure 700: illegal memory access");
                        }
                    })),
                resolveExecution: p => blueCoord.Decide(VoiceEngine.BlueTts, p),
                resolveInterOp: () => blueCoord.InterOpThreads));

            Assert.Null(reg.SelectAtStartup("bluetts:noa").Error);
            await reg.PreloadAsync(CancellationToken.None);

            // Step 1 tried CUDA -> failed -> fell back to CPU and retried EN; Step 2 ran HE on CPU!
            Assert.True(blueCoord.IsEngineGpuLatchedOff(VoiceEngine.BlueTts));
            Assert.Equal(3, blueWarmCalls.Count);
            Assert.Equal((ExecutionProviders.Cuda, "Hi.", "en"), blueWarmCalls[0]);
            Assert.Equal((ExecutionProviders.Cpu, "Hi.", "en"), blueWarmCalls[1]);
            Assert.Equal((ExecutionProviders.Cpu, "שלום", "he"), blueWarmCalls[2]);
        }

        // --- B. Piper GPU warmup runs on CUDA, skips on CPU, and skips when session is Busy.
        var piperCfg = LoadedConfig("""{ "VoiceId": "piper:he_IL-shaul-phonikud" }""");
        var piperCalls = new List<(string Text, string Voice)>();
        string piperPower = PowerStates.Ac;
        SpeechStateProbe piperProbe = SpeechStateProbe.Idle;
        var piperCoord = new EngineExecutionCoordinator(
            piperCfg, ExecutionProviders.Cuda, startupGpuUnavailable: null, log: _ => { },
            processorCount: () => 20, powerState: () => piperPower);

        using (var reg = new EngineRegistry(
            () => piperProbe, _ => { },
            startIdleTimer: false,
            resolveWarmupSteps: (eng, bare) => piperCfg.BuildStartupWarmupSteps(eng, bare),
            providers:
            [
                new SupertonicEngineProvider(new FakeSynth(44100)),
                new PiperEngineProvider(
                    piperCfg.PiperVoices,
                    _ => piperCoord.BuildWithFallback(
                        VoiceEngine.Piper,
                        EngineCapabilities.PrecisionFp32,
                        (_, _, _) => new FakeSynth(22050, onSynthInput: (txt, opts) =>
                        {
                            var po = Assert.IsType<PiperOptions>(opts);
                            piperCalls.Add((txt, po.VoiceId));
                        })),
                    resolveExecution: p => piperCoord.Decide(VoiceEngine.Piper, p),
                    resolveInterOp: () => piperCoord.InterOpThreads),
            ]))
        {
            Assert.Null(reg.SelectAtStartup("piper:he_IL-shaul-phonikud").Error);

            // Busy session -> skip warmup!
            piperProbe = SpeechStateProbe.Busy;
            await reg.PreloadAsync(CancellationToken.None);
            Assert.Empty(piperCalls);

            // Idle + CUDA -> runs Phonikud Hebrew warmup!
            piperProbe = SpeechStateProbe.Idle;
            await reg.PreloadAsync(CancellationToken.None);
            Assert.Single(piperCalls);
            Assert.Equal(("שלום", "he_IL-shaul-phonikud"), piperCalls[0]);

            // Battery (CPU) -> rebuilds CPU slot, GpuOnly warmup skips!
            piperPower = PowerStates.Battery;
            Assert.Null(reg.Select("piper:he_IL-shaul-phonikud").Error);
            await reg.PreloadAsync(CancellationToken.None);
            Assert.Single(piperCalls);
        }

        // --- C. Supertonic GPU warmup runs via ResilientSynthesizer.Warmup WITHOUT writing usage-stats.json.
        var stCfg = LoadedConfig("""{ "VoiceId": "supertonic:F2", "DefaultVoice": "F2", "Language": "en" }""");
        var stCalls = new List<(string Text, string Voice, int Steps)>();
        var stInner = new FakeSynth(44100, onSynthInput: (txt, opts) =>
        {
            var so = Assert.IsType<SupertonicOptions>(opts);
            stCalls.Add((txt, so.VoiceId, so.TotalStep));
        });
        var gpuDecision = new ExecutionDecision(2, ExecutionProviders.Cuda, "GPU active", FromProfile: true);
        using var switcher = new ResilientSynthesizer(
            "supertonic",
            gpuDecision,
            interOpThreads: 1,
            (_, _, _) => stInner,
            cpuFallbackDecision: () => gpuDecision,
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: stInner);
        using var stReg = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { },
            startIdleTimer: false,
            resolveWarmupSteps: (eng, bare) => stCfg.BuildStartupWarmupSteps(eng, bare),
            providers:
            [
                new SupertonicEngineProvider(switcher, modelsRoot: ModelsRoot),
                new PiperEngineProvider(stCfg.PiperVoices, _ => new FakeSynth(22050)),
            ]);

        Assert.Null(stReg.SelectAtStartup("supertonic:F2").Error);
        await stReg.PreloadAsync(CancellationToken.None);
        switcher.FlushUsage();

        Assert.Single(stCalls);
        Assert.Equal(("Hi.", "F2", 1), stCalls[0]);
        Assert.True(switcher.IsSessionLoaded);
        Assert.False(File.Exists(LinuxDataPaths.UsageStatsFile(DataDir)),
            "Supertonic GPU warmup must not pollute usage-stats.json with cold-compile timings.");
    }

    // --------------------------------------------------- Off-gate disposal drain on shutdown

    [Fact]
    public async Task EngineRegistry_Dispose_drains_off_gate_eviction_and_external_unload_before_returning()
    {
        InstallFakeKokoro("af_alloy", includeFp32: true);
        InstallFakeBlueTts("noa", includeHebrewPack: true);

        // --- Case 1: LRU-evicted slot running slow native disposal off-gate must complete before Dispose() returns.
        using var evictionDisposeStarted = new ManualResetEventSlim(false);
        using var allowEvictionDisposeFinish = new ManualResetEventSlim(false);
        bool evictionDisposeCompleted = false;

        var slowKokoro = new FakeSynth(24000, onDispose: () =>
        {
            evictionDisposeStarted.Set();
            allowEvictionDisposeFinish.Wait(TimeSpan.FromSeconds(5));
            Volatile.Write(ref evictionDisposeCompleted, true);
        });
        var fastBlue = new FakeSynth(44100);
        var cfg = LoadedConfig();

        // Budget 800 MB fits Kokoro FP32 (710 MB), then adding BlueTTS (475 MB) evicts Kokoro off-gate!
        var reg1 = TestRegistryFactory.Create(
            new FakeSynth(44100), cfg.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            maxResidentModelMb: () => 800,
            precisionForVoice: v => cfg.PrecisionFor(v),
            startIdleTimer: false);
        reg1.RegisterProvider(new KokoroEngineProvider(cfg.KokoroVoices, (_, _) => slowKokoro));
        reg1.RegisterProvider(new BlueTtsEngineProvider(cfg.BlueTtsVoices, _ => fastBlue));

        Assert.Null(reg1.Select("kokoro:af_alloy").Error);
        Assert.Null(reg1.Select("bluetts:noa").Error);

        Assert.True(evictionDisposeStarted.Wait(TimeSpan.FromSeconds(5)), "Eviction off-gate disposal should start.");

        var disposeTask1 = Task.Run(() => reg1.Dispose());
        await Task.Delay(80);
        Assert.False(disposeTask1.IsCompleted, "EngineRegistry.Dispose() must wait for in-flight off-gate slot disposal.");

        allowEvictionDisposeFinish.Set();
        await disposeTask1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref evictionDisposeCompleted),
            "Evicted slot disposal must have finished before EngineRegistry.Dispose() returned.");

        // --- Case 2: Retired external resource unload (e.g. RenikudPlus released on last lease) must also drain.
        using var extUnloadStarted = new ManualResetEventSlim(false);
        using var allowExtUnloadFinish = new ManualResetEventSlim(false);
        bool extUnloadCompleted = false;

        var slowRenikud = new FakeBlueTtsHebrewPhonemizer
        {
            IsLoaded = true,
            OnUnload = () =>
            {
                extUnloadStarted.Set();
                allowExtUnloadFinish.Wait(TimeSpan.FromSeconds(5));
                Volatile.Write(ref extUnloadCompleted, true);
                return true;
            },
        };

        var reg2 = TestRegistryFactory.Create(
            new FakeSynth(44100), cfg.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => cfg.PrecisionFor(v),
            startIdleTimer: false);
        reg2.RegisterProvider(new BlueTtsEngineProvider(cfg.BlueTtsVoices, _ => new FakeSynth(44100), renikud: slowRenikud));

        Assert.Null(reg2.Select("bluetts:noa", out var lease).Error);
        Assert.NotNull(lease);
        // UnloadVoice while pinned retires the external resource until the lease releases.
        Assert.True(reg2.UnloadVoice("bluetts:noa", unloadSharedSlot: true));
        lease!.Dispose();

        Assert.True(extUnloadStarted.Wait(TimeSpan.FromSeconds(5)), "Retired external unload should start on lease release.");

        var disposeTask2 = Task.Run(() => reg2.Dispose());
        await Task.Delay(80);
        Assert.False(disposeTask2.IsCompleted, "EngineRegistry.Dispose() must wait for in-flight off-gate external unload.");

        allowExtUnloadFinish.Set();
        await disposeTask2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref extUnloadCompleted),
            "Off-gate external unload must have finished before EngineRegistry.Dispose() returned.");
    }

    [Fact]
    public async Task Fallback_and_resilient_Dispose_drain_pending_background_gpu_disposals_before_returning()
    {
        // --- A. ResilientSynthesizer drains failed-GPU session disposal on Dispose().
        using var gpuDisposeStarted = new ManualResetEventSlim(false);
        using var allowGpuDisposeFinish = new ManualResetEventSlim(false);
        bool gpuDisposeCompleted = false;

        var badGpu = new FakeSynth(
            24000,
            onSynth: () => throw new InvalidOperationException("CUDA failure 100: device lost"),
            onDispose: () =>
            {
                gpuDisposeStarted.Set();
                allowGpuDisposeFinish.Wait(TimeSpan.FromSeconds(5));
                Volatile.Write(ref gpuDisposeCompleted, true);
            });
        var goodCpu = new FakeSynth(24000);

        var fallback = new ResilientSynthesizer(
            "bluetts",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            1,
            (prov, _, _) => prov == ExecutionProviders.Cuda ? badGpu : goodCpu,
            () => new ExecutionDecision(4, ExecutionProviders.Cpu, "GPU fallback", FromProfile: false),
            _ => { },
            () => { },
            _ => { });

        _ = fallback.Synthesize("hi", new BlueTtsOptions("noa", "en"));
        Assert.True(gpuDisposeStarted.Wait(TimeSpan.FromSeconds(5)));

        var fbDisposeTask = Task.Run(() => fallback.Dispose());
        await Task.Delay(80);
        Assert.False(fbDisposeTask.IsCompleted, "ResilientSynthesizer.Dispose() must wait for background failed-GPU teardown.");

        allowGpuDisposeFinish.Set();
        await fbDisposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref gpuDisposeCompleted));

        // --- B. ResilientSynthesizer drains idle-unloaded session disposal on Dispose().
        using var stDisposeStarted = new ManualResetEventSlim(false);
        using var allowStDisposeFinish = new ManualResetEventSlim(false);
        bool stDisposeCompleted = false;

        var firstSt = new FakeSynth(44100, onDispose: () =>
        {
            stDisposeStarted.Set();
            allowStDisposeFinish.Wait(TimeSpan.FromSeconds(5));
            Volatile.Write(ref stDisposeCompleted, true);
        });
        var secondSt = new FakeSynth(44100);
        var dec = new ExecutionDecision(2, ExecutionProviders.Cuda, "GPU", FromProfile: false);
        var switcher = new ResilientSynthesizer(
            "supertonic",
            dec,
            interOpThreads: 1,
            (_, _, _) => secondSt,
            cpuFallbackDecision: () => dec,
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: firstSt);

        _ = switcher.Synthesize("hello", new SupertonicOptions("M1", "en"));
        Assert.True(switcher.TryUnloadWhenIdle());
        Assert.True(stDisposeStarted.Wait(TimeSpan.FromSeconds(5)));

        var stDisposeTask = Task.Run(() => switcher.Dispose());
        await Task.Delay(80);
        Assert.False(stDisposeTask.IsCompleted, "ResilientSynthesizer.Dispose() must wait for background idle teardown.");

        allowStDisposeFinish.Set();
        await stDisposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref stDisposeCompleted));
    }

    [Fact]
    public async Task EngineRegistry_Dispose_cancels_and_drains_in_flight_PreloadAsync_before_returning()
    {
        // Case A: Supertonic (resident in _slots) warmup in PreloadAsync is cancelled AND drained by Dispose().
        InstallFakeSupertonic("F2");
        var stCfg = LoadedConfig("""{ "VoiceId": "supertonic:F2", "DefaultVoice": "F2", "Language": "en" }""");

        using var warmupEntered = new ManualResetEventSlim(false);
        using var allowWarmupExit = new ManualResetEventSlim(false);
        bool warmupCancelled = false;
        bool warmupExited = false;

        var stInner = new FakeSynth(44100, onSynthInputCt: (_, _, ct) =>
        {
            warmupEntered.Set();
            try
            {
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                Volatile.Write(ref warmupCancelled, ct.IsCancellationRequested);
                allowWarmupExit.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                Volatile.Write(ref warmupExited, true);
            }
            ct.ThrowIfCancellationRequested();
        });

        var decA = new ExecutionDecision(2, ExecutionProviders.Cuda, "GPU", FromProfile: true);
        using var switcher = new ResilientSynthesizer(
            "supertonic",
            decA,
            interOpThreads: 1,
            (_, _, _) => stInner,
            cpuFallbackDecision: () => decA,
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: stInner);
        var stReg = new EngineRegistry(
            () => SpeechStateProbe.Idle, _ => { },
            startIdleTimer: false,
            resolveWarmupSteps: (eng, bare) => stCfg.BuildStartupWarmupSteps(eng, bare),
            providers:
            [
                new SupertonicEngineProvider(switcher, modelsRoot: ModelsRoot),
                new PiperEngineProvider(stCfg.PiperVoices, _ => new FakeSynth(22050)),
            ]);

        Assert.Null(stReg.SelectAtStartup("supertonic:F2").Error);
        var preloadTask = stReg.PreloadAsync(CancellationToken.None);
        Assert.True(warmupEntered.Wait(TimeSpan.FromSeconds(5)), "Supertonic warmup should start.");

        var disposeTask = Task.Run(() => stReg.Dispose());
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref warmupCancelled), TimeSpan.FromSeconds(5)),
            "EngineRegistry.Dispose() must cancel in-flight PreloadAsync via _disposeCts.");
        await Task.Delay(80);
        Assert.False(disposeTask.IsCompleted, "EngineRegistry.Dispose() must wait for PreloadAsync to unwind.");

        allowWarmupExit.Set();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref warmupExited), "PreloadAsync warmup must exit before Dispose() returns.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preloadTask.WaitAsync(TimeSpan.FromSeconds(5)));

        // Case B: BlueTTS bilingual warmup cancelled in step 1 must NOT execute step 2.
        InstallFakeBlueTts("noa", includeHebrewPack: true);
        var blueCfg = LoadedConfig("""{ "VoiceId": "bluetts:noa", "AutoDetectLanguage": true, "LanguageVoices": { "he": "bluetts:noa", "en": "bluetts:noa" } }""");
        var seenLangs = new List<string>();
        using var blueStep1Entered = new ManualResetEventSlim(false);
        using var allowBlueStep1Exit = new ManualResetEventSlim(false);
        bool blueCancelled = false;

        var blueReg = TestRegistryFactory.Create(
            new FakeSynth(44100), blueCfg.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => blueCfg.PrecisionFor(v),
            startIdleTimer: false,
            resolveWarmupSteps: (eng, bare) => blueCfg.BuildStartupWarmupSteps(eng, bare));
        blueReg.RegisterProvider(new BlueTtsEngineProvider(
            blueCfg.BlueTtsVoices,
            _ => new FakeSynth(44100, onSynthInputCt: (_, opts, ct) =>
            {
                var bo = Assert.IsType<BlueTtsOptions>(opts);
                lock (seenLangs) seenLangs.Add(bo.Language);
                blueStep1Entered.Set();
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                Volatile.Write(ref blueCancelled, ct.IsCancellationRequested);
                allowBlueStep1Exit.Wait(TimeSpan.FromSeconds(5));
                ct.ThrowIfCancellationRequested();
            })));

        Assert.Null(blueReg.SelectAtStartup("bluetts:noa").Error);
        var bluePreloadTask = blueReg.PreloadAsync(CancellationToken.None);
        Assert.True(blueStep1Entered.Wait(TimeSpan.FromSeconds(5)));

        var blueDisposeTask = Task.Run(() => blueReg.Dispose());
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref blueCancelled), TimeSpan.FromSeconds(5)));
        await Task.Delay(80);
        Assert.False(blueDisposeTask.IsCompleted);

        allowBlueStep1Exit.Set();
        await blueDisposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bluePreloadTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["en"], seenLangs);
    }

    [Fact]
    public async Task EngineRegistry_Dispose_drains_in_flight_cold_load_and_disposes_built_synth_before_returning()
    {
        InstallFakeKokoro("af_alloy", includeFp32: true);
        InstallFakeBlueTts("noa", includeHebrewPack: false);
        var cfg = LoadedConfig();

        // Case 1: Select() cold load in provider.Create() during Dispose() must finish AND dispose built synth before Dispose() returns.
        using var createEntered = new ManualResetEventSlim(false);
        using var allowCreateFinish = new ManualResetEventSlim(false);
        using var builtDisposeStarted = new ManualResetEventSlim(false);
        using var allowBuiltDisposeFinish = new ManualResetEventSlim(false);
        bool builtDisposed = false;

        var reg1 = TestRegistryFactory.Create(
            new FakeSynth(44100), cfg.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => cfg.PrecisionFor(v),
            startIdleTimer: false);
        reg1.RegisterProvider(new KokoroEngineProvider(cfg.KokoroVoices, (_, _) =>
        {
            createEntered.Set();
            allowCreateFinish.Wait(TimeSpan.FromSeconds(5));
            return new FakeSynth(24000, onDispose: () =>
            {
                builtDisposeStarted.Set();
                allowBuiltDisposeFinish.Wait(TimeSpan.FromSeconds(5));
                Volatile.Write(ref builtDisposed, true);
            });
        }));

        var selectTask = Task.Run(() => reg1.Select("kokoro:af_alloy"));
        Assert.True(createEntered.Wait(TimeSpan.FromSeconds(5)), "provider.Create should start.");

        var disposeTask1 = Task.Run(() => reg1.Dispose());
        await Task.Delay(80);
        Assert.False(disposeTask1.IsCompleted, "Dispose() must wait for in-flight Select() cold load.");

        allowCreateFinish.Set();
        Assert.True(builtDisposeStarted.Wait(TimeSpan.FromSeconds(5)), "Select() must dispose built synth on disposedDuringLoad.");
        await Task.Delay(80);
        Assert.False(disposeTask1.IsCompleted, "Dispose() must wait until built.Dispose() finishes.");

        allowBuiltDisposeFinish.Set();
        await disposeTask1.WaitAsync(TimeSpan.FromSeconds(5));
        var sel = await selectTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(sel.Error);
        Assert.True(Volatile.Read(ref builtDisposed), "Built synth must be fully disposed before EngineRegistry.Dispose() returns.");

        // Case 2: PinVoice() cold load in provider.Create() during Dispose() must also drain.
        using var pinCreateEntered = new ManualResetEventSlim(false);
        using var allowPinCreateFinish = new ManualResetEventSlim(false);
        bool pinBuiltDisposed = false;

        var reg2 = TestRegistryFactory.Create(
            new FakeSynth(44100), cfg.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => cfg.PrecisionFor(v),
            startIdleTimer: false);
        reg2.RegisterProvider(new BlueTtsEngineProvider(cfg.BlueTtsVoices, _ =>
        {
            pinCreateEntered.Set();
            allowPinCreateFinish.Wait(TimeSpan.FromSeconds(5));
            return new FakeSynth(44100, onDispose: () => Volatile.Write(ref pinBuiltDisposed, true));
        }));

        var pinTask = Task.Run(() => reg2.PinVoice("bluetts:noa", out _));
        Assert.True(pinCreateEntered.Wait(TimeSpan.FromSeconds(5)));

        var disposeTask2 = Task.Run(() => reg2.Dispose());
        await Task.Delay(80);
        Assert.False(disposeTask2.IsCompleted, "Dispose() must wait for in-flight PinVoice() cold load.");

        allowPinCreateFinish.Set();
        await disposeTask2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(await pinTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(Volatile.Read(ref pinBuiltDisposed));
    }

    [Fact]
    public async Task EngineRegistry_Dispose_drains_active_StartCalibration_before_returning()
    {
        // Install an UNCALIBRATED Piper voice so StartCalibration actually launches.
        string voice = "he_IL-uncalibrated-test";
        string dir = Path.Combine(ModelsRoot, PiperVoiceStore.FolderName, voice);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, voice + ".onnx"), "fake");
        File.WriteAllText(Path.Combine(dir, voice + ".onnx.json"), """
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "phoneme_type": "phonikud",
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);

        using var calEntered = new ManualResetEventSlim(false);
        using var allowCalExit = new ManualResetEventSlim(false);
        bool calCancelled = false;
        bool calBuiltDisposed = false;

        var cfg = LoadedConfig();
        var (reg, piper) = TestRegistryFactory.CreateWithPiper(
            new FakeSynth(44100),
            cfg.PiperVoices,
            _ => new FakeSynth(
                22050,
                onSynthInputCt: (_, _, ct) =>
                {
                    calEntered.Set();
                    ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                    Volatile.Write(ref calCancelled, ct.IsCancellationRequested);
                    allowCalExit.Wait(TimeSpan.FromSeconds(5));
                    ct.ThrowIfCancellationRequested();
                },
                onDispose: () => Volatile.Write(ref calBuiltDisposed, true)),
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false);

        Assert.True(piper.Calibration.StartCalibration(voice));
        Assert.True(calEntered.Wait(TimeSpan.FromSeconds(5)), "StartCalibration should enter Synthesize.");

        var disposeTask = Task.Run(() => reg.Dispose());
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref calCancelled), TimeSpan.FromSeconds(5)),
            "Dispose() must cancel active StartCalibration.");
        await Task.Delay(80);
        Assert.False(disposeTask.IsCompleted, "Dispose() must wait for active StartCalibration teardown.");

        allowCalExit.Set();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref calBuiltDisposed),
            "Calibration's built synthesizer must be disposed before EngineRegistry.Dispose() returns.");
    }

    [Fact]
    public async Task DaemonServer_RunAsync_drains_active_RenderAsync_before_returning_on_shutdown()
    {
        InstallFakeSupertonic("M1");
        var cfg = LoadedConfig("""{ "DefaultVoice": "M1" }""");

        using var renderEntered = new ManualResetEventSlim(false);
        using var allowRenderExit = new ManualResetEventSlim(false);
        bool renderCancelled = false;
        bool renderFinished = false;

        var stSynth = new FakeSynth(44100, onSynthInputCt: (_, _, ct) =>
        {
            renderEntered.Set();
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            Volatile.Write(ref renderCancelled, ct.IsCancellationRequested);
            allowRenderExit.Wait(TimeSpan.FromSeconds(5));
            Volatile.Write(ref renderFinished, true);
            ct.ThrowIfCancellationRequested();
        });

        using var reg = TestRegistryFactory.Create(
            stSynth, cfg.PiperVoices, _ => new FakeSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        using var session = new SpeechSession(reg, new NullSink());
        using var server = new DaemonServer(new DaemonOptions(), cfg, reg, session, engines: reg);

        string sockDir = Path.Combine(Path.GetTempPath(), $"vst-s-{Guid.NewGuid():N}"[..16]);
        Directory.CreateDirectory(sockDir);
        string? prevXdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", sockDir);
        try
        {
            server.Bind();
            string sockPath = Protocol.SocketPath();
            var runTask = server.RunAsync(CancellationToken.None);

            // Start an active Render request on socket 1.
            using var renderClient = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await renderClient.ConnectAsync(new UnixDomainSocketEndPoint(sockPath));
            await using var renderStream = new NetworkStream(renderClient, ownsSocket: false);
            await using var renderWriter = new StreamWriter(renderStream, new UTF8Encoding(false)) { AutoFlush = true };
            await renderWriter.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Render,
                Text = "Hello world from render drain test.",
                Voice = "supertonic:M1",
            }));

            Assert.True(renderEntered.Wait(TimeSpan.FromSeconds(5)), "RenderAsync should enter Synthesize.");

            // Send Shutdown on socket 2 while RenderAsync is still running.
            using var shutClient = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await shutClient.ConnectAsync(new UnixDomainSocketEndPoint(sockPath));
            await using var shutStream = new NetworkStream(shutClient, ownsSocket: false);
            await using var shutWriter = new StreamWriter(shutStream, new UTF8Encoding(false)) { AutoFlush = true };
            using var shutReader = new StreamReader(shutStream, new UTF8Encoding(false));
            await shutWriter.WriteLineAsync(Protocol.Encode(new Request { Verb = RequestVerb.Shutdown }));
            string? shutLine = await shutReader.ReadLineAsync();
            Assert.NotNull(shutLine);
            Assert.True(Protocol.TryDecode<Response>(shutLine!)?.Ok);

            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref renderCancelled), TimeSpan.FromSeconds(5)),
                "Shutdown must cancel active RenderAsync.");
            await Task.Delay(80);
            Assert.False(runTask.IsCompleted, "DaemonServer.RunAsync() must drain active RenderAsync before returning.");

            allowRenderExit.Set();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Volatile.Read(ref renderFinished),
                "Active RenderAsync must have unwound before RunAsync() returned.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", prevXdg);
            try { Directory.Delete(sockDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BuildStartupWarmupSteps_piper_uses_filename_prefix_and_speaker_id()
    {
        string voice = "ru_RU-irina-medium";
        string dir = Path.Combine(ModelsRoot, PiperVoiceStore.FolderName, voice);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, voice + ".onnx"), "fake");
        // Deliberately omit `language.code` to verify LanguageForVoice fallback (filename prefix + espeak).
        File.WriteAllText(Path.Combine(dir, voice + ".onnx.json"), """
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "phoneme_type": "espeak",
              "espeak": { "voice": "ru" },
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 8
            }
            """);

        var cfg = LoadedConfig($$"""{ "VoiceId": "piper:{{voice}}#3" }""");
        var steps = cfg.BuildStartupWarmupSteps(VoiceEngine.Piper, voice);
        Assert.Single(steps);
        Assert.Equal("Привет", steps[0].Text);
        var po = Assert.IsType<PiperOptions>(steps[0].Options);
        Assert.Equal(3, po.SpeakerId);
        Assert.True(steps[0].GpuOnly);
    }

    [Fact]
    public async Task BackgroundWorkTracker_EnterScope_and_infinite_Drain_behave_cleanly()
    {
        var tracker = new BackgroundWorkTracker();
        var scope = tracker.EnterScope();
        Assert.Equal(1, tracker.PendingCount);
        Assert.False(tracker.Drain(TimeSpan.FromMilliseconds(30)));

        var drainTask = Task.Run(() => tracker.Drain(Timeout.InfiniteTimeSpan));
        await Task.Delay(50);
        Assert.False(drainTask.IsCompleted, "Drain(Timeout.InfiniteTimeSpan) must wait rather than timing out immediately.");

        scope.Dispose();
        scope.Dispose(); // idempotent
        Assert.True(await drainTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, tracker.PendingCount);
    }

    [Fact]
    public async Task ResilientSynthesizer_retires_gpu_synth_while_inflight_call_active_and_disposes_after_exit()
    {
        using var threadAEntered = new ManualResetEventSlim(false);
        using var threadARelease = new ManualResetEventSlim(false);
        int synthCalls = 0;

        FakeSynth? gpu = null;
        gpu = new FakeSynth(24000, onSynth: () =>
        {
            int call = Interlocked.Increment(ref synthCalls);
            if (call == 1)
            {
                threadAEntered.Set();
                threadARelease.Wait(TimeSpan.FromSeconds(5));
                return [1, 2, 3];
            }
            throw new InvalidOperationException("CUDA failure 100: no CUDA-capable device is detected");
        });
        var cpu = new FakeSynth(24000, onSynth: () => [7, 8, 9]);

        using var sut = new ResilientSynthesizer(
            "kokoro",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            interOpThreads: 1,
            build: (prov, _, _) => prov == ExecutionProviders.Cuda ? gpu : cpu,
            cpuFallbackDecision: () => new ExecutionDecision(4, ExecutionProviders.Cpu, "GPU fallback", FromProfile: false),
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { });

        var taskA = Task.Run(() => sut.SynthesizeDetailed("in-flight", new KokoroOptions("af_alloy", "en-us")));
        Assert.True(threadAEntered.Wait(TimeSpan.FromSeconds(5)), "Thread A should enter GPU SynthesizeDetailed.");

        var taskB = Task.Run(() => sut.SynthesizeDetailed("triggers-fallback", new KokoroOptions("af_alloy", "en-us")));
        var resultB = await taskB.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([7, 8, 9], resultB.Pcm);

        await Task.Delay(60);
        Assert.False(gpu.Disposed, "GPU synthesizer must NOT be disposed while Thread A is still inside SynthesizeDetailed.");

        threadARelease.Set();
        var resultA = await taskA.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([1, 2, 3], resultA.Pcm);

        Assert.True(SpinWait.SpinUntil(() => gpu.Disposed, TimeSpan.FromSeconds(5)),
            "Retired GPU synthesizer must be disposed once the last in-flight caller exits.");
    }

    [Fact]
    public async Task ResilientSynthesizer_rebuilds_cpu_outside_gate_so_queries_do_not_block()
    {
        using var buildEntered = new ManualResetEventSlim(false);
        using var buildRelease = new ManualResetEventSlim(false);

        var gpu = new FakeSynth(24000, streaming: true, onSynth: () =>
            throw new InvalidOperationException("CUDA out of memory"));
        var cpu = new FakeSynth(24000, streaming: true, onSynth: () => [4, 5, 6]);

        using var sut = new ResilientSynthesizer(
            "kokoro",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            interOpThreads: 1,
            build: (prov, _, _) =>
            {
                if (prov == ExecutionProviders.Cuda) return gpu;
                buildEntered.Set();
                buildRelease.Wait(TimeSpan.FromSeconds(5));
                return cpu;
            },
            cpuFallbackDecision: () => new ExecutionDecision(4, ExecutionProviders.Cpu, "GPU fallback", FromProfile: false),
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { });

        var fallbackTask = Task.Run(() => sut.SynthesizeDetailed("hello", new KokoroOptions("af_alloy", "en-us")));
        Assert.True(buildEntered.Wait(TimeSpan.FromSeconds(5)), "CPU fallback build never started.");

        try
        {
            // While _build for CPU fallback is blocked, CurrentDecision and CanStream must return immediately.
            var decisionTask = Task.Run(() => sut.CurrentDecision);
            var canStreamTask = Task.Run(() => sut.CanStream(new KokoroOptions("af_alloy", "en-us")));

            var decision = await decisionTask.WaitAsync(TimeSpan.FromMilliseconds(400));
            bool canStream = await canStreamTask.WaitAsync(TimeSpan.FromMilliseconds(400));
            Assert.NotNull(decision);
            Assert.True(canStream);
        }
        finally
        {
            buildRelease.Set();
        }

        var res = await fallbackTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([4, 5, 6], res.Pcm);
    }

    [Fact]
    public void ResilientSynthesizer_UsageRecorder_shares_stats_across_slots_and_skips_fallback_renders()
    {
        // (a) Two slots sharing one UsageRecorder accumulate into usage-stats.json without clobbering,
        //     and FlushUsage() / Dispose() flushes pending samples.
        string statsPath = Path.Combine(DataDir, "usage-stats.json");
        var sharedUsage = new UsageRecorder(statsPath, _ => { });

        // Return >= 2400 samples so audioSec > 0 and elapsed ticks > 0.
        var synth1 = new FakeSynth(24000, onSynth: () => { Thread.Sleep(2); return new short[2400]; });
        var synth2 = new FakeSynth(24000, onSynth: () => { Thread.Sleep(2); return new short[2400]; });

        using (var slot1 = new ResilientSynthesizer(
            "kokoro",
            new ExecutionDecision(4, ExecutionProviders.Cpu, "CPU", FromProfile: false),
            1, (_, _, _) => synth1,
            () => new ExecutionDecision(4, ExecutionProviders.Cpu, "CPU", FromProfile: false),
            _ => { }, () => { }, _ => { }, usage: sharedUsage))
        using (var slot2 = new ResilientSynthesizer(
            "piper",
            new ExecutionDecision(4, ExecutionProviders.Cpu, "CPU", FromProfile: false),
            1, (_, _, _) => synth2,
            () => new ExecutionDecision(4, ExecutionProviders.Cpu, "CPU", FromProfile: false),
            _ => { }, () => { }, _ => { }, usage: sharedUsage))
        {
            slot1.SynthesizeDetailed("hello", new KokoroOptions("af_alloy", "en-us"));
            slot2.SynthesizeDetailed("world", new PiperOptions("en_US-lessac-medium"));
        }

        Assert.True(File.Exists(statsPath), "Dispose() -> FlushUsage() should persist shared usage-stats.json.");
        string json = File.ReadAllText(statsPath);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        int cpuCount = doc.RootElement.GetProperty("Providers")
            .EnumerateArray()
            .First(p => p.GetProperty("Provider").GetString() == "cpu")
            .GetProperty("Count")
            .GetInt32();
        Assert.Equal(2, cpuCount);

        // (b) A render that triggers GPU -> CPU fallback (fellBack == true) must NOT record a sample!
        string fallbackStatsPath = Path.Combine(DataDir, "usage-fallback-skip.json");
        var fbUsage = new UsageRecorder(fallbackStatsPath, _ => { });
        var badGpu = new FakeSynth(24000, onSynth: () => throw new InvalidOperationException("CUDA failure 100"));
        var goodCpu = new FakeSynth(24000, onSynth: () => { Thread.Sleep(2); return new short[2400]; });

        using (var fbSlot = new ResilientSynthesizer(
            "kokoro",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            1, (prov, _, _) => prov == ExecutionProviders.Cuda ? badGpu : goodCpu,
            () => new ExecutionDecision(4, ExecutionProviders.Cpu, "fallback", FromProfile: false),
            _ => { }, () => { }, _ => { }, usage: fbUsage))
        {
            fbSlot.SynthesizeDetailed("fallback-render", new KokoroOptions("af_alloy", "en-us"));
        }

        Assert.False(File.Exists(fallbackStatsPath),
            "Fallback render (fellBack == true) must not record session build time into UsageRecorder.");
    }

    [Fact]
    public void PulseAudioSink_BuildBufferAttr_sets_30ms_PreBuf_and_clamps_to_TLength()
    {
        var attr = PulseAudioSink.InspectBufferAttr(24000, 150);
        Assert.Equal(24000u * 30u / 1000u * 2u, attr.PreBuf); // 1440 bytes (~30 ms)
        Assert.NotEqual(attr.DefaultSentinel, attr.PreBuf);
        Assert.True(attr.PreBuf <= attr.TLength);

        var clamped = PulseAudioSink.InspectBufferAttr(24000, 10);
        Assert.True(clamped.PreBuf <= clamped.TLength);
        Assert.Equal(24000u * 10u / 1000u * 2u, clamped.PreBuf);
    }

    private sealed class MidStreamOrderingSynth(ConcurrentQueue<string> events) : IStreamingSynthesizer
    {
        public int SampleRate => 24000;
        private int _disposed;

        public bool CanStream(SynthesisOptions options) => true;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;

        public IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text, SynthesisOptions options, CancellationToken ct = default) =>
            new FailingEnumerable(events, () => Volatile.Read(ref _disposed) != 0);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                events.Enqueue("synth-disposed");
        }

        private sealed class FailingEnumerable(ConcurrentQueue<string> events, Func<bool> isSynthDisposed)
            : IAsyncEnumerable<StreamingAudioBlock>
        {
            public IAsyncEnumerator<StreamingAudioBlock> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
                new FailingEnumerator(events, isSynthDisposed);
        }

        private sealed class FailingEnumerator(ConcurrentQueue<string> events, Func<bool> isSynthDisposed)
            : IAsyncEnumerator<StreamingAudioBlock>
        {
            private int _step;
            public StreamingAudioBlock Current { get; private set; } = default!;

            public ValueTask<bool> MoveNextAsync()
            {
                if (_step++ == 0)
                {
                    Current = new StreamingAudioBlock([10, 20], 24000, IsFinal: false);
                    return ValueTask.FromResult(true);
                }
                throw new InvalidOperationException("CUDA mid-stream fault");
            }

            public async ValueTask DisposeAsync()
            {
                await Task.Delay(80);
                Assert.False(isSynthDisposed(), "GPU synthesizer must not be disposed before enumerator.DisposeAsync() completes.");
                events.Enqueue("enum-disposed");
            }
        }
    }

    [Fact]
    public async Task ResilientSynthesizer_mid_stream_fault_disposes_old_gpu_synth_after_enumerator_DisposeAsync()
    {
        var events = new ConcurrentQueue<string>();
        var gpu = new MidStreamOrderingSynth(events);
        var cpu = new FakeSynth(24000, streaming: true);

        using var sut = new ResilientSynthesizer(
            "stream-dispose-order",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            1,
            (prov, _, _) => prov == ExecutionProviders.Cuda ? gpu : cpu,
            () => new ExecutionDecision(4, ExecutionProviders.Cpu, "GPU fallback", FromProfile: false),
            _ => { },
            () => { },
            _ => { });

        var blocks = new List<StreamingAudioBlock>();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var block in sut.SynthesizeStreamAsync("hello", new PhononOptions("default")))
                blocks.Add(block);
        });

        Assert.Single(blocks);
        Assert.True(SpinWait.SpinUntil(() => events.Count >= 2, TimeSpan.FromSeconds(5)));
        Assert.Equal(["enum-disposed", "synth-disposed"], events.ToArray());
    }
}
