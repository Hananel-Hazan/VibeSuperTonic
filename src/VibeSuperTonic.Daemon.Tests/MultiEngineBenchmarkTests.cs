using System.Net.Sockets;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Regression tests proving the Linux benchmark sweeps any installed engine
/// (BlueTTS, Kokoro, Phonon, Piper, Supertonic) even when Supertonic is removed,
/// respects GPU eligibility per engine, updates per-engine <c>benchmark.json</c>
/// entries without clobbering other engines, retires stale slots, and clears the
/// install banner's <c>BenchmarkStale</c> immediately.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class MultiEngineBenchmarkTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-meb-{Guid.NewGuid():N}"[..24]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-meb-data-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string DataDir => Path.Combine(_root, "data");
    private string ModelsRoot => Path.Combine(_root, "models");

    public MultiEngineBenchmarkTests()
    {
        Directory.CreateDirectory(_socketDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ModelsRoot);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _runtimeWas);
        try { Directory.Delete(_socketDir, recursive: true); } catch { }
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

    private void InstallBlueTts(string voice = "adam")
    {
        string dir = BlueTtsAssets.DirectoryFor(ModelsRoot);
        string voicesDir = BlueTtsAssets.VoicesDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(voicesDir);
        foreach (string f in BlueTtsAssets.SharedCoreFiles)
            File.WriteAllText(Path.Combine(dir, f), "{}");
        File.WriteAllBytes(Path.Combine(dir, BlueTtsAssets.VectorEstimatorInt8FileName), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(voicesDir, voice + ".json"), "{}");
    }

    private void InstallKokoro(string voice = "af_alloy", bool includeFp32 = false, bool includeInt8 = true)
    {
        string dir = KokoroAssets.DirectoryFor(ModelsRoot);
        string voicesDir = KokoroAssets.VoicesDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(voicesDir);
        if (includeFp32) File.WriteAllBytes(Path.Combine(dir, KokoroAssets.Fp32ModelFileName), [1, 2, 3]);
        if (includeInt8) File.WriteAllBytes(Path.Combine(dir, KokoroAssets.Int8ModelFileName), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(voicesDir, voice + ".bin"), new byte[64]);
    }

    private void InstallPhonon(string voice = "default")
    {
        string dir = PhononAssets.DirectoryFor(ModelsRoot);
        string voicesDir = PhononAssets.VoicesDirectoryFor(ModelsRoot);
        Directory.CreateDirectory(voicesDir);
        File.WriteAllBytes(PhononAssets.Int8ModelPathFor(ModelsRoot), [1, 2, 3]);
        File.WriteAllBytes(PhononAssets.Int8ModelDataPathFor(ModelsRoot), [1, 2, 3]);
        File.WriteAllBytes(PhononAssets.MimiDecoderPathFor(ModelsRoot), [1, 2, 3]);
        File.WriteAllBytes(PhononAssets.MimiDecoderDataPathFor(ModelsRoot), [1, 2, 3]);
        File.WriteAllText(PhononAssets.TokenizerPathFor(ModelsRoot), "{}");
        File.WriteAllBytes(Path.Combine(voicesDir, voice + ".bin"), new byte[64]);
    }

    private void InstallPiper(string voice = "he_IL-shaul-phonikud", string espeakLang = "he")
    {
        string dir = Path.Combine(ModelsRoot, PiperVoiceStore.FolderName, voice);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, voice + ".onnx"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(dir, voice + ".onnx.json"), $$"""
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "espeak": { "voice": "{{espeakLang}}" },
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
    }

    private sealed class FastBenchSynth(int sampleRate, Action<string, SynthesisOptions>? onSynth = null) : ISynthesizer
    {
        public int SampleRate => sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            onSynth?.Invoke(text, options);
            return new short[sampleRate / 4];
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class NullAudioSink : IAudioSink
    {
        public int SampleRate => 24000;
        public long WrittenFrames { get; private set; }
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) => WrittenFrames += pcm.Length;
        public void Drain() { }
        public void Flush() => WrittenFrames = 0;
        public void RequestFlush() { }
        public void Dispose() { }
    }

    private static async Task<Response?> SendBenchmarkOverSocketAsync(
        DaemonServer server, Request request, List<BenchmarkProgress>? progress = null)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serveTask = server.RunAsync(cts.Token);
        string socketPath = Protocol.SocketPath();
        for (int i = 0; i < 100 && !File.Exists(socketPath); i++)
            await Task.Delay(20, cts.Token);

        Response? finalReply = null;
        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

            await writer.WriteLineAsync(Protocol.Encode(request));
            while (await reader.ReadLineAsync(cts.Token) is { } line)
            {
                var r = Protocol.TryDecode<Response>(line);
                Assert.NotNull(r);
                if (r!.Progress is { } p)
                {
                    progress?.Add(p);
                    continue;
                }
                finalReply = r;
                break;
            }
        }

        cts.Cancel();
        try { await serveTask; } catch (OperationCanceledException) { }
        return finalReply;
    }

    [Fact]
    public void ResolveBenchmarkTarget_resolves_all_non_supertonic_engines_without_onnx_folder()
    {
        // Empty models root: nothing installed -> null.
        var emptyConfig = LoadedConfig("""{ "VoiceId": "bluetts:adam" }""");
        Assert.Null(emptyConfig.ResolveBenchmarkTarget());

        // Install BlueTTS, Kokoro, Phonon, and Hebrew Piper — NO models/onnx at all.
        InstallBlueTts("adam");
        InstallKokoro("af_alloy", includeFp32: false, includeInt8: true);
        InstallPhonon("default");
        InstallPiper("he_IL-shaul-phonikud", "he");

        var config = LoadedConfig("""
            {
              "VoiceId": "bluetts:adam",
              "PerEngine": { "bluetts": { "TotalStep": 10 } }
            }
            """);

        // Active BlueTTS voice resolves with its scoped TotalStep and precision.
        var blue = config.ResolveBenchmarkTarget();
        Assert.NotNull(blue);
        Assert.Equal(VoiceEngine.BlueTts, blue!.Engine);
        Assert.Equal("bluetts:adam", blue.VoiceId);
        Assert.Equal("int8", blue.Precision);
        Assert.Equal(10, blue.TotalStep);
        Assert.IsType<BlueTtsOptions>(blue.Options);

        // Explicit --voice targets Kokoro, Phonon, and Hebrew Piper (with Hebrew sample text).
        var kokoro = config.ResolveBenchmarkTarget(voiceOverride: "kokoro:af_alloy");
        Assert.NotNull(kokoro);
        Assert.Equal(VoiceEngine.Kokoro, kokoro!.Engine);
        Assert.Equal("int8", kokoro.Precision);
        Assert.IsType<KokoroOptions>(kokoro.Options);

        var phonon = config.ResolveBenchmarkTarget(voiceOverride: "phonon:default");
        Assert.NotNull(phonon);
        Assert.Equal(VoiceEngine.Phonon, phonon!.Engine);
        Assert.IsType<PhononOptions>(phonon.Options);

        var piper = config.ResolveBenchmarkTarget(voiceOverride: "piper:he_IL-shaul-phonikud");
        Assert.NotNull(piper);
        Assert.Equal(VoiceEngine.Piper, piper!.Engine);
        Assert.IsType<PiperOptions>(piper.Options);
        Assert.Contains("שלום", piper.SampleText);

        // Explicit uninstalled voice returns null instead of silently switching engines.
        Assert.Null(config.ResolveBenchmarkTarget(voiceOverride: "supertonic:M1"));

        // Configured default uninstalled (e.g. Supertonic removed) falls back to first installed engine.
        var fallbackConfig = LoadedConfig("""{ "DefaultVoice": "M1" }""");
        var fb = fallbackConfig.ResolveBenchmarkTarget();
        Assert.NotNull(fb);
        Assert.Equal(VoiceEngine.BlueTts, fb!.Engine);
        Assert.Equal("bluetts:adam", fb.VoiceId);
    }

    [Fact]
    public async Task DaemonServer_Benchmark_sweeps_bluetts_without_supertonic_preserves_other_profiles_and_clears_banner()
    {
        InstallBlueTts("adam");
        var config = LoadedConfig("""{ "VoiceId": "bluetts:adam" }""");

        // Pre-populate benchmark.json with BOTH an old Supertonic profile AND a stale BlueTTS profile.
        var supertonicOld = new BenchmarkProfile(
            Threads: 2, Provider: ExecutionProviders.Cuda, MeasuredUtc: "2026-09-01T00:00:00Z",
            Machine: new BenchmarkMachine("m-legacy", "Old CPU", 20, "st-fp", 8, "supertonic:F5", "en", PowerStates.Ac, 1.0, "supertonic", "fp32"),
            Table: [new BenchmarkRow("cuda (2)", 2, ExecutionProviders.Cuda, 120, 0.04, 1.0, 0.1)],
            NotVaried: [], SampleSeconds: 4.0);
        string benchPath = LinuxDataPaths.BenchmarkFile(DataDir);
        Assert.True(BenchmarkStore.TrySaveFor(benchPath, supertonicOld, out var err1), err1);

        var staleBlueMachine = MachineFacts.Current(
            ModelsRoot, config.TotalStepFor("bluetts:adam"), "bluetts:adam", "en",
            engine: EngineCapabilities.BlueTts.Key, precision: "int8") with { ModelSet = "stale-fp" };
        var staleBlue = new BenchmarkProfile(
            Threads: 4, Provider: ExecutionProviders.Cpu, MeasuredUtc: "2026-09-01T00:00:00Z",
            Machine: staleBlueMachine,
            Table: [new BenchmarkRow("4", 4, ExecutionProviders.Cpu, 500, 0.20, 4.0, 2.0)],
            NotVaried: [], SampleSeconds: 3.0);
        Assert.True(BenchmarkStore.TrySaveFor(benchPath, staleBlue, out var err2), err2);

        var swept = new List<(string Precision, string Provider, int Threads)>();
        var synth = new FastBenchSynth(44100);
        var startupExec = ExecutionDecision.Decide(null, staleBlueMachine, 20, Environment.ProcessorCount, ProviderPreference.Auto, null, PowerStates.Ac, false);
        using var switcher = new ProviderSwitchingSynthesizer(
            config, startupExec, synth, (_, _) => new FastBenchSynth(44100),
            gpuUnavailable: null, sessionIdle: () => SpeechStateProbe.Idle, log: _ => { },
            gpuProvider: ExecutionProviders.Cuda);
        var coordinator = new EngineExecutionCoordinator(
            config, switcher, gpuProvider: ExecutionProviders.Cuda, startupGpuUnavailable: null, log: _ => { });

        using var engines = new EngineRegistry(
            switcher, config.PiperVoices, _ => new FastBenchSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            supertonicSwitcher: switcher);
        engines.RegisterProvider(new BlueTtsEngineProvider(
            config.BlueTtsVoices,
            buildBlueTts: _ => new FastBenchSynth(24000),
            resolveExecution: p => coordinator.Decide(VoiceEngine.BlueTts, p),
            resolveInterOp: () => coordinator.InterOpThreads,
            buildBlueTtsForBenchmark: (prec, prov, intra, _) =>
            {
                swept.Add((prec, prov, intra));
                return new FastBenchSynth(24000);
            }));

        // Startup installCheck carried the stale BlueTTS benchmark reason.
        var startupInstallCheck = new InstallCheck(
            Changes: [],
            BenchmarkStale: ["the model set has changed since it was measured"],
            BrokenLaunchers: []);

        using var session = new SpeechSession(engines, new NullAudioSink());
        using var server = new DaemonServer(
            new DaemonOptions(Version: "0.4.0"), config, engines, session,
            providerSwitch: switcher, engines: engines, installCheck: startupInstallCheck);

        // Before sweeping: Config reports stale banner + unapplied benchmark.
        var beforeCfg = server.Invoke(new Request { Verb = RequestVerb.Config }).Config!;
        Assert.NotNull(beforeCfg.Install);
        Assert.NotEmpty(beforeCfg.Install!.BenchmarkStale);
        Assert.True(beforeCfg.Install.NeedsAttention);
        Assert.NotNull(beforeCfg.Benchmark);
        Assert.False(beforeCfg.Benchmark!.Applied);

        // Run the benchmark with --force (so test is independent of host CPU load).
        var progress = new List<BenchmarkProgress>();
        var reply = await SendBenchmarkOverSocketAsync(
            server,
            new Request { Verb = RequestVerb.Benchmark, Force = true },
            progress);

        Assert.NotNull(reply);
        Assert.True(reply!.Ok, reply.Error);
        Assert.NotNull(reply.Benchmark);
        Assert.True(reply.Benchmark!.Saved);
        Assert.NotEmpty(progress);
        Assert.Equal("bluetts", reply.Benchmark.Profile.Machine.Engine);
        Assert.Equal("int8", reply.Benchmark.Profile.Machine.Precision);
        Assert.Contains(reply.Benchmark.Notes, n => n.Contains("BlueTTS", StringComparison.Ordinal));
        // BlueTTS int8 is GPU-eligible, so CUDA MUST have been swept alongside CPU rows.
        Assert.Contains(swept, s => s.Provider == ExecutionProviders.Cpu);
        Assert.Contains(swept, s => s.Provider == ExecutionProviders.Cuda);

        // Stored benchmark.json kept the old Supertonic profile AND added the new BlueTTS profile.
        var savedRoot = BenchmarkStore.Load(benchPath);
        Assert.NotNull(savedRoot?.Profiles);
        Assert.Contains(savedRoot!.Profiles!.Keys, k => k.Contains("|supertonic|"));
        Assert.Contains(savedRoot.Profiles.Keys, k => k.Contains("|bluetts|int8|"));

        // EngineExecutionCoordinator now applies the saved BlueTTS profile!
        var blueDecision = coordinator.Decide(VoiceEngine.BlueTts, "int8");
        Assert.True(blueDecision.FromProfile);

        // Immediately after sweeping: Config clears Install.BenchmarkStale (banner hides) and Benchmark.Applied is true!
        var afterCfg = server.Invoke(new Request { Verb = RequestVerb.Config }).Config!;
        Assert.Empty(afterCfg.Install!.BenchmarkStale);
        Assert.False(afterCfg.Install.NeedsAttention);
        Assert.NotNull(afterCfg.Benchmark);
        Assert.True(afterCfg.Benchmark!.Applied);
    }

    [Fact]
    public async Task DaemonServer_Benchmark_skips_gpu_providers_for_cpu_only_engines_like_phonon_and_kokoro_int8()
    {
        InstallPhonon("default");
        InstallKokoro("af_alloy", includeFp32: false, includeInt8: true);
        var config = LoadedConfig("""{ "VoiceId": "phonon:default" }""");

        var phononSwept = new List<string>();
        var kokoroSwept = new List<string>();
        var synth = new FastBenchSynth(44100);
        var dummyMachine = MachineFacts.Current(ModelsRoot, 8, "phonon:default", "en", engine: "phonon", precision: "int8");
        var startupExec = ExecutionDecision.Decide(null, dummyMachine, 20, Environment.ProcessorCount, ProviderPreference.Auto, null, PowerStates.Ac, false);
        using var switcher = new ProviderSwitchingSynthesizer(
            config, startupExec, synth, (_, _) => new FastBenchSynth(44100),
            gpuUnavailable: null, sessionIdle: () => SpeechStateProbe.Idle, log: _ => { },
            gpuProvider: ExecutionProviders.Cuda);
        var coordinator = new EngineExecutionCoordinator(
            config, switcher, gpuProvider: ExecutionProviders.Cuda, startupGpuUnavailable: null, log: _ => { });

        using var engines = new EngineRegistry(
            switcher, config.PiperVoices, _ => new FastBenchSynth(22050),
            () => SpeechStateProbe.Idle, _ => { },
            precisionForVoice: v => config.PrecisionFor(v),
            supertonicSwitcher: switcher);
        engines.RegisterProvider(new PhononEngineProvider(
            config.PhononVoices,
            buildPhonon: _ => new FastBenchSynth(24000),
            resolveExecution: p => coordinator.Decide(VoiceEngine.Phonon, p),
            resolveInterOp: () => coordinator.InterOpThreads,
            buildPhononForBenchmark: (_, prov, _, _) =>
            {
                phononSwept.Add(prov);
                return new FastBenchSynth(24000);
            }));
        engines.RegisterProvider(new KokoroEngineProvider(
            config.KokoroVoices,
            buildKokoro: (_, _) => new FastBenchSynth(24000),
            resolveExecution: p => coordinator.Decide(VoiceEngine.Kokoro, p),
            resolveInterOp: () => coordinator.InterOpThreads,
            buildKokoroForBenchmark: (_, _, prov, _, _) =>
            {
                kokoroSwept.Add(prov);
                return new FastBenchSynth(24000);
            }));

        using var session = new SpeechSession(engines, new NullAudioSink());
        using var server = new DaemonServer(
            new DaemonOptions(Version: "0.4.0"), config, engines, session,
            providerSwitch: switcher, engines: engines);

        // Sweep active Phonon: must ONLY sweep CPU (never CUDA).
        var phononReply = await SendBenchmarkOverSocketAsync(
            server, new Request { Verb = RequestVerb.Benchmark, Force = true });
        Assert.True(phononReply?.Ok, phononReply?.Error);
        Assert.NotEmpty(phononSwept);
        Assert.All(phononSwept, p => Assert.Equal(ExecutionProviders.Cpu, p));

        // Sweep explicit Kokoro INT8: must ONLY sweep CPU (never CUDA).
        var kokoroReply = await SendBenchmarkOverSocketAsync(
            server, new Request { Verb = RequestVerb.Benchmark, Voice = "kokoro:af_alloy", Force = true });
        Assert.True(kokoroReply?.Ok, kokoroReply?.Error);
        Assert.NotEmpty(kokoroSwept);
        Assert.All(kokoroSwept, p => Assert.Equal(ExecutionProviders.Cpu, p));
    }
}
