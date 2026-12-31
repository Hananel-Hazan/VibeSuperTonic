using System.Text.Json.Nodes;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DaemonEngineCapabilitiesCollection
{
    public const string Name = "daemon-engine-capabilities";
}

/// <summary>
/// Phase 1 Exit-Gate verification (`SPEC.md` §4 Milestone 1E):
/// Adding a 6th engine requires ONLY 1 <see cref="EngineDescriptor"/> +
/// 1 <see cref="IEngineProvider"/>, with ZERO edits to <see cref="EngineRegistry"/>,
/// <see cref="EngineExecutionPolicy"/>, <see cref="ModelSet"/>, <see cref="SettingsScope"/>,
/// <see cref="VoiceId"/>, or <see cref="EngineInstallState"/>.
/// </summary>
[Collection(DaemonEngineCapabilitiesCollection.Name)]
public sealed class DummySixthEngineExitGateTests : IDisposable
{
    private const VoiceEngine Mock6Engine = (VoiceEngine)99;
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-mock6-gate-{Guid.NewGuid():N}");

    public DummySixthEngineExitGateTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class Mock6Synth(int rate, Action? onDispose = null, Func<string, int, int>? buildTag = null) : ISynthesizer
    {
        public bool Disposed { get; private set; }
        public int SynthCount { get; private set; }
        public int PreloadCalls { get; private set; }
        public int SampleRate => rate;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            SynthCount++;
            _ = options;
            _ = buildTag?.Invoke(text, rate);
            return [101, 202, 303, 404];
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            PreloadCalls++;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            if (Disposed) return;
            Disposed = true;
            onDispose?.Invoke();
        }
    }

    private sealed class MockSixthEngineProvider : IEngineProvider
    {
        private readonly StampCachedVoiceStore _store;
        private readonly Func<string, int, int, ISynthesizer> _buildInner;
        private readonly Func<string?, ExecutionDecision> _resolveDecision;
        private readonly Func<int> _resolveInterOp;

        public List<(string Provider, int Threads, int InterOp)> Builds { get; } = [];
        public List<Mock6Synth> BuiltSynths { get; } = [];
        public int PreloadCount { get; private set; }

        public MockSixthEngineProvider(
            string modelsRoot,
            Func<string?, ExecutionDecision> resolveDecision,
            Func<int>? resolveInterOp = null,
            Func<string, int, int, ISynthesizer>? buildInner = null)
        {
            _store = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.For(Mock6Engine));
            _resolveDecision = resolveDecision;
            _resolveInterOp = resolveInterOp ?? (() => 1);
            _buildInner = buildInner ?? ((prov, intra, interOp) =>
            {
                Builds.Add((prov, intra, interOp));
                var synth = new Mock6Synth(Descriptor.DefaultSampleRate);
                BuiltSynths.Add(synth);
                return synth;
            });
        }

        public VoiceEngine Engine => Mock6Engine;
        public EngineDescriptor Descriptor => EngineCapabilities.For(Mock6Engine);
        public bool IsInstalled => _store.Snapshot().InstalledVoices.Count > 0;

        public bool OwnsVoice(VoiceId voice) =>
            (voice.Engine == Mock6Engine || voice.Engine == VoiceEngine.Unspecified)
            && _store.HasVoice(voice.Bare);

        public string SlotKey(VoiceId voice, string? precision) =>
            $"mock6:{Descriptor.ResolvePrecision(precision)}";

        public void InvalidateStore() => _store.Invalidate();

        public ExecutionDecision? ResolveExecution(string? precision) => _resolveDecision(precision);
        public int ResolveInterOpThreads() => _resolveInterOp();

        public ISynthesizer Create(VoiceId voice, string? precision)
        {
            var initial = _resolveDecision(precision);
            return new ResilientSynthesizer(
                engineLabel: Descriptor.Key,
                initialDecision: initial,
                interOpThreads: _resolveInterOp(),
                build: _buildInner,
                cpuFallbackDecision: () => new ExecutionDecision(
                    initial.Threads, ExecutionProviders.Cpu, "mock6 fallback", FromProfile: false),
                onGpuLatchedOff: _ => { },
                onGpuUnlatched: () => { },
                log: _ => { });
        }

        public void WarmSlotAfterPreload(string? bareVoice, ISynthesizer innerSynth, CancellationToken token) =>
            PreloadCount++;

        public SynthesisOptions? BuildSynthesisOptions(
            string bareVoice, string? language, float speedOrRate, int totalStep,
            float cfgScale, float silenceSeconds, string? precision) =>
            new PhononOptions(VoiceId.For(Mock6Engine, bareVoice).ToString(), SilenceSeconds: silenceSeconds);
    }

    private static EngineDescriptor CreateMock6Descriptor() => new()
    {
        Engine = Mock6Engine,
        Key = "mock6",
        DisplayName = "Mock 6th Engine",
        DefaultSampleRate = 24000,
        StoreLayout = VoiceStoreLayout.VoicesSubdir,
        StoreFolderName = "mock6",
        OnnxFolderName = "mock6",
        OptCacheOwnerPrefix = "mock6",
        VoiceFilePatterns = ["*.bin"],
        RequiredOnnxAssets = ["mock6.onnx"],
        EstimatedRamMbFp32 = 180,
        EstimatedRamMbInt8 = 90,
        SupportsPrecisionOverride = true,
        SupportsGpuFp32 = true,
        SupportsGpuInt8 = false,
        SupportedSettingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "EngineSpeed",
            "VolumeTrimDb",
            "Precision",
        },
        SupportedLanguages = ["en"],
        NativeLicenceName = "MIT",
        NativeLicenceClass = "mit",
    };

    private static void InstallFakeMock6(string modelsRoot, params string[] voices)
    {
        string engineDir = Path.Combine(modelsRoot, "mock6");
        string voicesDir = Path.Combine(engineDir, "voices");
        Directory.CreateDirectory(voicesDir);
        File.WriteAllBytes(Path.Combine(engineDir, "mock6.onnx"), [1, 2, 3, 4, 5, 6]);
        foreach (string v in voices)
            File.WriteAllBytes(Path.Combine(voicesDir, v + ".bin"), [9, 8, 7]);
    }

    [Fact]
    public async Task Sixth_engine_registers_via_one_descriptor_and_one_provider_end_to_end()
    {
        var mock6Desc = CreateMock6Descriptor();
        using var reg = EngineCapabilities.RegisterForTest(mock6Desc);

        string modelsRoot = Path.Combine(_root, "models");
        InstallFakeMock6(modelsRoot, "alice", "bob");

        // 1. VoiceId & EngineCapabilities & EngineInstallState
        var parsed = VoiceId.Parse("mock6:alice");
        Assert.True(parsed.IsQualified);
        Assert.Equal(Mock6Engine, parsed.Engine);
        Assert.Equal("alice", parsed.Bare);
        Assert.Equal("mock6:alice", parsed.ToString());

        Assert.Same(mock6Desc, EngineCapabilities.For("mock6"));
        Assert.True(EngineCapabilities.TryGet("mock6", out var gotDesc));
        Assert.Same(mock6Desc, gotDesc);

        Assert.True(EngineInstallState.HasAnyInstalledEngine(modelsRoot));
        var discovered = EngineInstallState.DiscoverInstalled(modelsRoot);
        var foundMock6 = Assert.Single(discovered);
        Assert.Equal("mock6", foundMock6.Descriptor.Key);
        Assert.Equal(["alice", "bob"], foundMock6.Snapshot.InstalledVoices);

        // 2. ModelSet.FingerprintFor & Supertonic Fingerprint isolation
        string mock6Fp = ModelSet.FingerprintFor(modelsRoot, mock6Desc);
        Assert.NotEqual("none", mock6Fp);
        Assert.Equal("none", ModelSet.Fingerprint(modelsRoot)); // No Supertonic onnx/ yet!

        Directory.CreateDirectory(Path.Combine(modelsRoot, "onnx"));
        File.WriteAllBytes(Path.Combine(modelsRoot, "onnx", "vocoder.onnx"), [1, 2, 3]);
        string stFp = ModelSet.Fingerprint(modelsRoot);
        Assert.NotEqual("none", stFp);
        Assert.NotEqual(stFp, mock6Fp);

        // 3. SettingsScope.Merge filters unsupported keys via mockDescriptor.SupportsSettingKey
        var settings = SettingsDocument.Parse("""
            {
              "EngineSpeed": 1.0,
              "TotalStep": 8,
              "CfgScale": 1.5,
              "PerEngine": {
                "mock6": { "EngineSpeed": 1.2, "TotalStep": 99, "CfgScale": 9.9, "Precision": "fp32" }
              },
              "PerVoice": {
                "mock6:alice": { "VolumeTrimDb": -2.5, "TotalStep": 44 }
              }
            }
            """);
        var merged = SettingsScope.Merge(settings, "mock6", "mock6:alice");
        Assert.Equal(1.2, (double)merged["EngineSpeed"]!);
        Assert.Equal(-2.5, (double)merged["VolumeTrimDb"]!);
        Assert.Equal("fp32", (string)merged["Precision"]!);
        Assert.Equal(8, (int)merged["TotalStep"]!);    // Filtered out
        Assert.Equal(1.5, (double)merged["CfgScale"]!); // Filtered out

        // 4. EngineExecutionPolicy.DecideForEngine honors mock6's own BenchmarkProfile
        var mock6Machine = new BenchmarkMachine(
            MachineId: "m1",
            Cpu: "TestCPU",
            LogicalProcessors: 20,
            ModelSet: mock6Fp,
            TotalStep: 8,
            Voice: "alice",
            Language: "en",
            PowerState: PowerStates.Ac,
            IdleCpuPercent: 1.0,
            Engine: "mock6",
            Precision: EngineCapabilities.PrecisionFp32);
        var mock6Profile = new BenchmarkProfile(
            Threads: 3,
            Provider: ExecutionProviders.Cuda,
            MeasuredUtc: "2026-09-05T00:00:00Z",
            Machine: mock6Machine,
            Table:
            [
                new BenchmarkRow("4", 4, ExecutionProviders.Cpu, 500, 0.2, 4.0, 1.5),
                new BenchmarkRow("cuda (3)", 3, ExecutionProviders.Cuda, 100, 0.04, 1.0, 0.1),
            ],
            NotVaried: ["inter-op=1"],
            SampleSeconds: 4.0);

        ExecutionDecision ResolveMock6Decision(string? prec) =>
            EngineExecutionPolicy.DecideForEngine(
                mock6Desc,
                prec,
                mock6Profile,
                mock6Machine,
                maxCpuPercent: 20,
                processorCount: 20,
                preference: ProviderPreference.Auto,
                gpuUnavailable: null,
                powerState: PowerStates.Ac,
                gpuOnBattery: false,
                gpuProvider: ExecutionProviders.Cuda);

        var decision = ResolveMock6Decision(EngineCapabilities.PrecisionFp32);
        Assert.Equal(ExecutionProviders.Cuda, decision.Provider);
        Assert.Equal(3, decision.Threads);
        Assert.True(decision.FromProfile);

        // 5. EngineRegistry lifecycle: Select -> PinVoice -> Synthesize -> PreloadAsync -> UnloadVoice -> LRU -> SweepIdleNow
        long nowMs = 1_000;
        int residentCapMb = 300;
        var stSynth = new Mock6Synth(44100);
        var mock6Provider = new MockSixthEngineProvider(modelsRoot, ResolveMock6Decision);
        var stProvider = new SupertonicEngineProvider(stSynth, modelsRoot: modelsRoot);

        using var registry = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => residentCapMb,
            idleUnloadSeconds: () => 60,
            nowMs: () => nowMs,
            startIdleTimer: false,
            providers: [stProvider, mock6Provider]);

        // Select & synthesize through mock6 via ResilientSynthesizer
        var sel = registry.Select("mock6:alice");
        Assert.Null(sel.Error);
        Assert.Equal(24000, sel.SampleRate);
        Assert.Equal("mock6", registry.Engine);
        Assert.Equal(Mock6Engine, registry.ActiveEngine);

        // Public registry.Synthesize AND lease.SynthesizeDetailed both route via mock6: prefix
        // without needing any SynthesizePinnedDetailed bypass.
        short[] directPcm = registry.Synthesize("Hello from mock6", new PhononOptions("mock6:alice"));
        Assert.Equal([101, 202, 303, 404], directPcm);

        using (var lease = registry.PinVoice("mock6:alice", out string? pinErr))
        {
            Assert.Null(pinErr);
            Assert.NotNull(lease);
            var detailed = lease!.SynthesizeDetailed("Hello from mock6 again", new PhononOptions("mock6:alice"));
            Assert.Equal([101, 202, 303, 404], detailed.Pcm);
            Assert.Equal(24000, detailed.SampleRate);
        }

        Assert.Single(mock6Provider.Builds);
        Assert.Equal((ExecutionProviders.Cuda, 3, 1), mock6Provider.Builds[0]);
        Assert.Equal(2, mock6Provider.BuiltSynths[0].SynthCount);

        // PreloadAsync warms the slot
        await registry.PreloadAsync();
        Assert.True(mock6Provider.PreloadCount >= 1);

        // UnloadVoice evicts and disposes mock6 slot cleanly
        Assert.True(registry.UnloadVoice("mock6:alice"));
        Assert.DoesNotContain("mock6:fp32", registry.LoadedEnginesSnapshot);
        Assert.True(SpinWait.SpinUntil(() => mock6Provider.BuiltSynths[0].Disposed, TimeSpan.FromSeconds(5)));

        // Re-select mock6:bob, then load Supertonic (> cap 300 MB: 180 + 650 > 300) -> LRU evicts mock6!
        Assert.Null(registry.Select("mock6:bob").Error);
        Assert.Contains("mock6:fp32", registry.LoadedEnginesSnapshot);

        Directory.CreateDirectory(Path.Combine(modelsRoot, "voice_styles"));
        File.WriteAllText(Path.Combine(modelsRoot, "voice_styles", "M1.json"), "{}");
        nowMs += 5_000;
        var stSel = registry.Select("supertonic:M1");
        Assert.Null(stSel.Error);
        Assert.DoesNotContain("mock6:fp32", registry.LoadedEnginesSnapshot);
        Assert.True(SpinWait.SpinUntil(() => mock6Provider.BuiltSynths[1].Disposed, TimeSpan.FromSeconds(5)));

        // Reload mock6:alice and verify SweepIdleNow unloads it after idle threshold
        Assert.Null(registry.Select("mock6:alice").Error);
        Assert.Contains("mock6:fp32", registry.LoadedEnginesSnapshot);
        nowMs += 120_000;
        int swept = registry.SweepIdleNow();
        Assert.True(swept >= 1);
        Assert.DoesNotContain("mock6:fp32", registry.LoadedEnginesSnapshot);
        Assert.True(SpinWait.SpinUntil(() => mock6Provider.BuiltSynths[2].Disposed, TimeSpan.FromSeconds(5)));
    }

    private sealed class DummySink : IAudioSink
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

    [Fact]
    public async Task Sixth_engine_works_end_to_end_with_HostConfig_and_DaemonServer_without_Supertonic()
    {
        var mock6Desc = CreateMock6Descriptor();
        using var reg = EngineCapabilities.RegisterForTest(mock6Desc);

        string dataDir = Path.Combine(_root, "e2e-data");
        string modelsRoot = Path.Combine(_root, "e2e-models");
        Directory.CreateDirectory(dataDir);
        // Install ONLY mock6 (models/onnx/ deliberately absent!).
        InstallFakeMock6(modelsRoot, "alice");
        File.WriteAllText(Path.Combine(dataDir, "settings.json"), """{ "VoiceId": "mock6:alice" }""");

        var config = new HostConfig(dataDir, modelsRoot);
        config.Reload(force: true);

        Assert.True(config.HasAnyInstalledEngine());
        Assert.True(config.IsVoiceInstalled("mock6:alice"));

        var utterancePlan = config.Utterance("mock6:alice", language: null);
        Assert.Equal("mock6", utterancePlan.Engine);
        Assert.Equal("mock6:alice", utterancePlan.Synthesis.VoiceId);

        var benchTarget = config.ResolveBenchmarkTarget("mock6:alice");
        Assert.NotNull(benchTarget);
        Assert.Equal(Mock6Engine, benchTarget!.Engine);
        Assert.Equal("mock6:alice", benchTarget.VoiceId);

        var mock6Provider = new MockSixthEngineProvider(
            modelsRoot,
            prec => new ExecutionDecision(4, ExecutionProviders.Cpu, "CPU", FromProfile: false));
        using var registry = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            providers: [mock6Provider]);
        using var session = new SpeechSession(registry, new DummySink(), new SpeechSessionOptions(PrimeMs: 10));
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, registry, session, engines: registry);

        server.RunStartupSelection();
        Assert.Equal(Mock6Engine, registry.ActiveEngine);
        Assert.Equal("mock6", registry.Engine);

        // Voices() lists mock6:alice as default with no uninstalled-default warning.
        var voicesResp = server.Invoke(new Request { Verb = RequestVerb.Voices });
        Assert.True(voicesResp.Ok, voicesResp.Error);
        Assert.NotNull(voicesResp.Voices);
        Assert.Contains(voicesResp.Voices!.Installed, v => v.Id == "mock6:alice" && v.IsDefault);
        if (voicesResp.Voices.Notes is { } notes)
            Assert.DoesNotContain(notes, n => n.Contains("not installed", StringComparison.OrdinalIgnoreCase));

        // Status / Snapshot reports mock6 without KeyNotFoundException or Supertonic fallback.
        var statusResp = server.Invoke(new Request { Verb = RequestVerb.Status });
        Assert.True(statusResp.Ok, statusResp.Error);
        Assert.NotNull(statusResp.Status);
        Assert.Equal("mock6", statusResp.Status!.Engine);
        Assert.Equal("mock6:alice", statusResp.Status.Voice);

        // PlanUtterance via Speak verb succeeds without models/onnx/.
        var speakResp = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "Hello mock6.", Voice = "mock6:alice" });
        Assert.True(speakResp.Ok, speakResp.Error);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.State != SpeechState.Idle && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Equal(SpeechState.Idle, session.State);
        Assert.True(mock6Provider.BuiltSynths.Count >= 1 && mock6Provider.BuiltSynths[0].SynthCount >= 1);

        // PlanRender succeeds cleanly for mock6:alice.
        var steps = DaemonServer.PlanRender(
            config,
            [SsmlFragment.Speak("Hello mock6 render.", null, 0)],
            config.SessionOptionsFor("mock6:alice"),
            new Request { Verb = RequestVerb.Render, Text = "Hello mock6 render.", Voice = "mock6:alice" },
            out string? renderNotice);
        Assert.NotEmpty(steps);
        Assert.Null(renderNotice);
        Assert.All(steps.Where(s => s.Text is not null), s =>
        {
            Assert.Equal("mock6", s.Plan.Engine);
            Assert.Equal("mock6:alice", s.Plan.Synthesis.VoiceId);
        });
    }
}
