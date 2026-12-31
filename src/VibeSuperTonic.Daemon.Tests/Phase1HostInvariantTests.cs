using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Structural and behavioral invariants introduced in Milestone 1C (Linux Host Unification).
/// </summary>
public sealed class Phase1HostInvariantTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-phase1c-{Guid.NewGuid():N}");

    private string DataDir => Path.Combine(_root, "data");
    private string ModelsRoot => Path.Combine(_root, "models");

    public Phase1HostInvariantTests()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ModelsRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class StubSynth(
        int rate,
        Func<short[]>? onSynth = null,
        Action? onDispose = null,
        bool streaming = false,
        Func<IAsyncEnumerable<StreamingAudioBlock>>? onStream = null,
        Func<SynthesisOptions, short[]>? onSynthOpts = null) : IStreamingSynthesizer
    {
        public bool Disposed { get; private set; }
        public int RateReads { get; private set; }
        public int SynthCalls { get; private set; }

        public int SampleRate
        {
            get { RateReads++; return rate; }
        }

        public bool CanStream(SynthesisOptions options) => streaming;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            SynthCalls++;
            if (onSynthOpts is not null) return onSynthOpts(options);
            return onSynth is not null ? onSynth() : [1, 2, 3, 4];
        }

        public IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text, SynthesisOptions options, CancellationToken ct = default) =>
            onStream is not null
                ? onStream()
                : EmptyStream();

        private async IAsyncEnumerable<StreamingAudioBlock> EmptyStream(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new StreamingAudioBlock([1, 2], rate, IsFinal: true);
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;

        public void Dispose()
        {
            Disposed = true;
            onDispose?.Invoke();
        }
    }

    private void InstallPiperVoice(string id, int rate = 22050, bool calibrated = true)
    {
        string dir = Path.Combine(ModelsRoot, PiperVoiceStore.FolderName, id);
        Directory.CreateDirectory(dir);
        string onnx = Path.Combine(dir, id + ".onnx");
        File.WriteAllText(onnx, "fake-onnx");
        File.WriteAllText(onnx + ".json", $$"""
            {
              "audio": { "sample_rate": {{rate}}, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        if (calibrated)
        {
            File.WriteAllText(Path.Combine(dir, PiperVoiceStore.CalibrationFileName), $$"""
                {
                  "EngineSpeedPoints": [
                    { "EngineSpeed": 1.0, "EffectiveSpeed": 1.0 },
                    { "EngineSpeed": 1.5, "EffectiveSpeed": 1.45 }
                  ]
                }
                """);
        }
    }

    // --------------------------------------------------- 1. ResilientSynthesizer

    [Fact]
    public async Task ResilientSynthesizer_mid_stream_yieldedAny_guard_never_replays_first_block_or_calls_cpu_mid_stream()
    {
        static async IAsyncEnumerable<StreamingAudioBlock> YieldThenFail()
        {
            await Task.Yield();
            yield return new StreamingAudioBlock([11, 22], 24000, IsFinal: false);
            throw new InvalidOperationException("CUDA error mid-stream");
        }

        int cpuBuilds = 0;
        var gpu = new StubSynth(24000, streaming: true, onStream: YieldThenFail);
        var cpu = new StubSynth(24000, streaming: true);

        using var sut = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false),
            interOpThreads: 1,
            build: (prov, _, _) =>
            {
                if (prov == ExecutionProviders.Cpu) cpuBuilds++;
                return prov == ExecutionProviders.Cuda ? gpu : cpu;
            },
            cpuFallbackDecision: () => new ExecutionDecision(4, ExecutionProviders.Cpu, "fallback", FromProfile: false),
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { });

        var received = new List<StreamingAudioBlock>();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var block in sut.SynthesizeStreamAsync("hello", new SupertonicOptions("M1", "en")))
                received.Add(block);
        });

        Assert.Single(received);
        Assert.Equal([11, 22], received[0].Pcm);
        Assert.Equal(1, cpuBuilds);
        Assert.Equal(ExecutionProviders.Cpu, sut.CurrentDecision.Provider);
        Assert.True(SpinWait.SpinUntil(() => gpu.Disposed, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ResilientSynthesizer_Warmup_skips_UsageRecorder_while_SynthesizeDetailed_records_it()
    {
        string statsPath = Path.Combine(DataDir, "usage-stats.json");
        var usage = new UsageRecorder(statsPath, _ => { });
        var synth = new StubSynth(44100, onSynth: () => { Thread.Sleep(2); return new short[4410]; });

        using (var sut = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(2, ExecutionProviders.Cpu, "CPU", FromProfile: false),
            interOpThreads: 1,
            (_, _, _) => synth,
            () => new ExecutionDecision(2, ExecutionProviders.Cpu, "CPU", FromProfile: false),
            _ => { }, () => { }, _ => { },
            usage: usage))
        {
            sut.Warmup("Hi.", new SupertonicOptions("M1", "en", TotalStep: 1));
            sut.FlushUsage();
            Assert.False(File.Exists(statsPath), "Warmup must never write usage-stats.json.");

            _ = sut.SynthesizeDetailed("Real utterance.", new SupertonicOptions("M1", "en"));
        }

        Assert.True(File.Exists(statsPath), "Real SynthesizeDetailed must persist usage stats on FlushUsage/Dispose.");
    }

    // --------------------------------------------------- 2. Supertonic in EngineRegistry._slots

    [Fact]
    public void Supertonic_lives_in_EngineRegistry_slots_defers_rate_at_startup_and_evicts_cleanly()
    {
        long nowMs = 1_000;
        var stSynth = new StubSynth(44100);
        var provider = new SupertonicEngineProvider(stSynth, modelsRoot: ModelsRoot);

        Assert.True(provider.OwnsInstances);
        Assert.True(provider.DeferSampleRateOnStartup);

        using var registry = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 500,
            idleUnloadSeconds: () => 60,
            nowMs: () => nowMs,
            startIdleTimer: false,
            providers:
            [
                provider,
                new PiperEngineProvider(new PiperVoiceStore(ModelsRoot), _ => new StubSynth(22050)),
            ]);

        // Initial registry has nullable ActiveEngine.
        Assert.Null(registry.ActiveEngine);
        Assert.Equal("", registry.Engine);

        // SelectAtStartup binds Supertonic slot without reading SampleRate!
        var startupSel = registry.SelectAtStartup("supertonic:M1");
        Assert.Null(startupSel.Error);
        Assert.Equal(VoiceEngine.Supertonic, registry.ActiveEngine);
        Assert.Equal(0, stSynth.RateReads);

        // Synthesis resolves SampleRate lazily and marks slot loaded.
        _ = registry.Synthesize("hello", new SupertonicOptions("M1", "en"));
        Assert.True(stSynth.RateReads >= 1);
        Assert.Contains("supertonic", registry.LoadedEnginesSnapshot);

        // Idle sweep evicts AND disposes Supertonic slot (since OwnsInstances == true).
        nowMs += 120_000;
        int swept = registry.SweepIdleNow();
        Assert.Equal(1, swept);
        Assert.Null(registry.ActiveEngine);
        Assert.DoesNotContain("supertonic", registry.LoadedEnginesSnapshot);
        Assert.True(SpinWait.SpinUntil(() => stSynth.Disposed, TimeSpan.FromSeconds(5)));
    }

    // --------------------------------------------------- 3. PiperCalibrationManager ownership & reflection audit

    [Fact]
    public void EngineRegistry_has_zero_PiperCalibration_or_Supertonic_field_leaks()
    {
        const BindingFlags AnyMember = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var fields = typeof(EngineRegistry).GetFields(AnyMember);
        var methods = typeof(EngineRegistry).GetMethods(AnyMember);

        Assert.DoesNotContain(fields, f => f.Name.Contains("calibration", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(fields, f => f.Name.Contains("supertonic", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(fields, f => f.Name.Contains("switcher", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(methods, m => m.Name.Contains("calibration", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PiperEngineProvider_owns_PiperCalibrationManager_through_NotifyVoiceInstalled_and_NotifyBeforeVoiceRemove()
    {
        const string voiceId = "en_US-cal-medium";
        InstallPiperVoice(voiceId, calibrated: false);
        var store = new PiperVoiceStore(ModelsRoot);
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var piper = new PiperEngineProvider(
            store,
            _ => new StubSynth(22050, onSynthOpts: opts =>
            {
                float ls = ((PiperOptions)opts).LengthScale;
                return new short[(int)(22050 * Math.Max(0.1, ls))];
            }));
        using var registry = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(new StubSynth(44100), modelsRoot: ModelsRoot),
                piper,
            ]);

        Assert.True(registry.NotifyVoiceInstalled(VoiceEngine.Piper, voiceId, msg =>
        {
            if (msg.StartsWith("calibrated ", StringComparison.Ordinal))
                done.TrySetResult(msg);
        }));

        string result = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(voiceId, result);
        Assert.NotNull(store.Calibration(voiceId));

        // NotifyBeforeVoiceRemove delegates to PiperEngineProvider.OnBeforeRemove cleanly without throwing.
        registry.NotifyBeforeVoiceRemove(VoiceEngine.Piper, voiceId);
    }

    // --------------------------------------------------- 4. HostConfig canonical SettingsSchema + StampCachedVoiceStore

    [Fact]
    public void HostConfig_aligns_with_SettingsSchema_defaults_and_uses_ScopedSettingsResolver()
    {
        File.WriteAllText(Path.Combine(DataDir, "settings.json"), """
            {
              "TotalStep": 6,
              "PerEngine": {
                "kokoro": { "EngineSpeed": 1.25 }
              }
            }
            """);

        var cfg = new HostConfig(DataDir, ModelsRoot);
        Assert.Equal(SettingsSchema.DefaultMaxCpuPercent, cfg.Settings.MaxCpuPercent);
        Assert.Equal(SettingsSchema.DefaultTotalStep, cfg.Settings.TotalStep);
        Assert.Equal(SettingsSchema.DefaultIdleUnloadSeconds, cfg.Settings.IdleUnloadSeconds);
        Assert.Equal(SettingsSchema.DefaultOnnxInterOpThreads, cfg.Settings.OnnxInterOpThreads);

        cfg.Reload(force: true);
        var kokoroScoped = cfg.SettingsFor("kokoro:af_heart");
        Assert.Equal(1.25f, kokoroScoped.EngineSpeed, 3);
    }

    [Fact]
    public void StampCachedVoiceStore_facades_cache_scans_and_invalidate_on_request()
    {
        InstallPiperVoice("en_US-store-medium");
        var coreStore = new StampCachedVoiceStore(ModelsRoot, EngineCapabilities.Piper);
        var store = new PiperVoiceStore(ModelsRoot);

        Assert.Single(coreStore.Snapshot().InstalledVoices);
        Assert.Equal(coreStore.Snapshot().InstalledVoices, store.Voices);
        int firstScans = coreStore.ScanCount;
        Assert.Equal(1, firstScans);

        // Second lookup with unchanged directory stamp must NOT rescan disk!
        _ = coreStore.Snapshot();
        Assert.Equal(firstScans, coreStore.ScanCount);

        coreStore.Invalidate();
        _ = coreStore.Snapshot();
        Assert.Equal(firstScans + 1, coreStore.ScanCount);
    }

    // --------------------------------------------------- 5. Legacy types deleted

    [Fact]
    public void Deleted_legacy_linux_types_are_absent_from_Daemon_and_OnnxOrt_assemblies()
    {
        var daemonAsm = typeof(EngineRegistry).Assembly;
        var ortAsm = typeof(VibeSuperTonic.Onnx.Ort.KokoroEspeakPhonemizer).Assembly;

        Assert.Null(daemonAsm.GetType("VibeSuperTonic.Daemon.ProviderSwitchingSynthesizer"));
        Assert.Null(daemonAsm.GetType("VibeSuperTonic.Daemon.EngineGpuFallbackSynthesizer"));
        Assert.Null(daemonAsm.GetType("VibeSuperTonic.Daemon.EngineRoutingSynthesizer"));
        Assert.Null(ortAsm.GetType("VibeSuperTonic.Onnx.Ort.OrtSynthesizer"));
        Assert.Null(ortAsm.GetType("VibeSuperTonic.Onnx.Ort.PiperSynthesizerShim"));
        Assert.Null(ortAsm.GetType("VibeSuperTonic.Onnx.Ort.PiperSynthesizer"));
    }

    // --------------------------------------------------- 6. IVoiceCatalogProvider dispatch & cleanup

    [Fact]
    public async Task IVoiceCatalogProvider_enforces_licence_gate_and_cleans_partial_install_failures()
    {
        var piperCatalog = PiperCatalog.TryParse("""
            {
              "version": "1",
              "voices": [
                {
                  "id": "en_US-gate-low",
                  "name": "gate",
                  "language": { "code": "en_US", "english": "English", "native": "English", "country": "United States" },
                  "quality": "low",
                  "sampleRate": 16000,
                  "espeakVoice": "en-us",
                  "licence": { "name": "CC BY-NC", "class": "nc", "url": "https://example.org/nc" },
                  "files": [
                    { "name": "en_US-gate-low.onnx", "url": "http://127.0.0.1:1/bad.onnx", "sha256": "00", "bytes": 10 },
                    { "name": "en_US-gate-low.onnx.json", "url": "http://127.0.0.1:1/bad.onnx.json", "sha256": "11", "bytes": 10 }
                  ]
                }
              ]
            }
            """)!;
        var kokoroCatalog = KokoroCatalog.TryParse("""
            {
              "version": "1",
              "models": {
                "fp32": { "id": "fp32", "fileName": "model.onnx", "url": "http://127.0.0.1:1/m.onnx", "sha256": "00", "bytes": 10 }
              },
              "voices": [
                {
                  "id": "af_gate",
                  "name": "Gate",
                  "language": { "code": "en-us", "kokoro": "a", "english": "English", "native": "English", "country": "US" },
                  "licence": { "name": "Apache-2.0", "class": "apache", "url": "https://example.org/apache" },
                  "file": { "name": "af_gate.bin", "url": "http://127.0.0.1:1/af_gate.bin", "sha256": "22", "bytes": 10 }
                }
              ]
            }
            """)!;

        var cfg = new HostConfig(DataDir, ModelsRoot);
        IVoiceCatalogProvider[] providers =
        [
            new PiperCatalogProvider(() => piperCatalog),
            new KokoroCatalogProvider(() => kokoroCatalog),
        ];

        // 1. Licence gate refuses when AcceptLicence != true across providers.
        Assert.False(providers[0].TryPrepareInstall(cfg, new Request { Verb = RequestVerb.VoiceInstall, AcceptLicence = false }, "en_US-gate-low", _root, out _, out string? piperErr));
        Assert.Contains("acceptLicence", piperErr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NON-COMMERCIAL", piperErr);

        Assert.False(providers[1].TryPrepareInstall(cfg, new Request { Verb = RequestVerb.VoiceInstall, AcceptLicence = null }, "af_gate", _root, out _, out string? kokoroErr));
        Assert.Contains("acceptLicence", kokoroErr, StringComparison.OrdinalIgnoreCase);

        // 2. Failed download cleans partial/corrupt non-.part files and leaves voice uninstalled.
        Assert.True(providers[0].TryPrepareInstall(cfg, new Request { Verb = RequestVerb.VoiceInstall, AcceptLicence = true }, "en_US-gate-low", _root, out var prepared, out string? okErr));
        Assert.Null(okErr);
        Assert.NotNull(prepared);

        // Pre-seed a corrupt .onnx to confirm prune cleans unverified files on failed install.
        string voiceDir = Path.Combine(ModelsRoot, "piper", "en_US-gate-low");
        Directory.CreateDirectory(voiceDir);
        File.WriteAllText(Path.Combine(voiceDir, "en_US-gate-low.onnx"), "corrupt");

        var outcome = await prepared!.ExecuteAsync(new Progress<string>(_ => { }), new Progress<DownloadProgress>(_ => { }), CancellationToken.None);
        Assert.False(outcome.Ok);
        Assert.False(providers[0].IsInstalledForRemove(cfg, "en_US-gate-low"));
        Assert.False(File.Exists(Path.Combine(voiceDir, "en_US-gate-low.onnx")));
    }

    // --------------------------------------------------- 7. Milestone 1E static source guardrails

    [Fact]
    public void Milestone_1E_host_and_engine_source_guardrails_pass()
    {
        string repoRoot = FindRepoRoot();

        string[] linuxForbidden =
        [
            "ProviderSwitchingSynthesizer",
            "EngineGpuFallbackSynthesizer",
            "EngineRoutingSynthesizer",
            "OrtSynthesizer",
            "PiperSynthesizerShim",
            "Onnx.Ort.PiperSynthesizer",
        ];

        foreach (string relDir in new[] { "src/VibeSuperTonic.Daemon", "src/VibeSuperTonic.Onnx.Ort" })
        {
            string dir = Path.Combine(repoRoot, relDir);
            foreach (string file in EnumerateSourceFiles(dir))
            {
                string code = StripLineComments(File.ReadAllText(file));
                foreach (string token in linuxForbidden)
                    Assert.DoesNotContain(token, code, StringComparison.Ordinal);
            }
        }

        // EngineRegistry class itself must contain zero PiperCalibrationManager / calibration fields.
        string registrySource = File.ReadAllText(Path.Combine(repoRoot, "src", "VibeSuperTonic.Daemon", "EngineRegistry.cs"));
        int classIdx = registrySource.IndexOf("public class EngineRegistry", StringComparison.Ordinal);
        Assert.True(classIdx >= 0);
        string registryClassCode = StripLineComments(registrySource[classIdx..]);
        Assert.DoesNotContain("PiperCalibrationManager", registryClassCode, StringComparison.Ordinal);
        Assert.DoesNotContain("_calibration", registryClassCode, StringComparison.OrdinalIgnoreCase);

        // Windows Engine must contain zero SupertonicSdk or removed Supertonic-special-case fields.
        string[] engineForbidden =
        [
            "SupertonicSdk",
            "_supertonicAdapters",
            "_supertonicInFlight",
            "PrepareSupertonicLoad",
        ];
        string engineDir = Path.Combine(repoRoot, "src", "VibeSuperTonic.Engine");
        foreach (string file in EnumerateSourceFiles(engineDir))
        {
            string code = StripLineComments(File.ReadAllText(file));
            foreach (string token in engineForbidden)
                Assert.DoesNotContain(token, code, StringComparison.Ordinal);
        }
    }

    // --------------------------------------------------- 8. Gate 2 Regression Tests

    [Fact]
    public void ResilientSynthesizer_unlatchReevaluateDecision_recovers_back_to_gpu_when_reevaluateDecision_is_null()
    {
        var gpuDecision = new ExecutionDecision(4, ExecutionProviders.Cuda, "GPU", FromProfile: false);
        var cpuDecision = new ExecutionDecision(4, ExecutionProviders.Cpu, "CPU fallback", FromProfile: false);
        bool gpuShouldFail = true;
        bool cpuShouldFail = true;
        int unlatchedCount = 0;
        var sessionState = SpeechStateProbe.Busy;
        var builds = new List<string>();

        var gpuSynth = new StubSynth(24000, onSynth: () =>
        {
            if (gpuShouldFail) throw new InvalidOperationException("identical fault");
            return [7, 8, 9];
        });
        var cpuSynth = new StubSynth(24000, onSynth: () =>
        {
            if (cpuShouldFail) throw new InvalidOperationException("identical fault");
            return [1, 2, 3];
        });

        using var sut = new ResilientSynthesizer(
            "kokoro",
            gpuDecision,
            interOpThreads: 1,
            build: (prov, _, _) =>
            {
                builds.Add(prov);
                return prov == ExecutionProviders.Cuda ? gpuSynth : cpuSynth;
            },
            cpuFallbackDecision: () => cpuDecision,
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => unlatchedCount++,
            log: _ => { },
            reevaluateDecision: null, // mirrors enableIdleReevaluate: false for Kokoro/Piper/Phonon/BlueTTS
            sessionIdle: () => sessionState,
            unlatchReevaluateDecision: () => gpuDecision);

        // GPU fails and CPU fails with identical exception while session is Busy ->
        // unlatches GPU false positive and defers GPU rebuild until idle.
        Assert.Throws<InvalidOperationException>(() => sut.Synthesize("hi", new KokoroOptions("af_alloy", "en-us")));
        Assert.Equal(1, unlatchedCount);
        Assert.Equal(ExecutionProviders.Cpu, sut.CurrentDecision.Provider);
        Assert.Contains("GPU unlatched", sut.CurrentDecision.Reason);

        // Once Idle, the next call triggers _unlatchReevaluateDecision and recovers back onto CUDA!
        sessionState = SpeechStateProbe.Idle;
        gpuShouldFail = false;
        cpuShouldFail = false;
        short[] pcm = sut.Synthesize("hi again", new KokoroOptions("af_alloy", "en-us"));
        Assert.Equal([7, 8, 9], pcm);
        Assert.Equal(ExecutionProviders.Cuda, sut.CurrentDecision.Provider);
        Assert.Equal([ExecutionProviders.Cuda, ExecutionProviders.Cpu, ExecutionProviders.Cuda], builds);
    }

    private sealed class CancellingWarmProvider(
        ManualResetEventSlim warmEntered,
        Action<CancellationToken> onWarm) : IEngineProvider
    {
        public VoiceEngine Engine => VoiceEngine.Kokoro;
        public bool OwnsVoice(VoiceId voice) => voice.Engine == VoiceEngine.Kokoro;
        public string SlotKey(VoiceId voice, string? precision) => "kokoro:fp32";
        public ISynthesizer Create(VoiceId voice, string? precision) => new StubSynth(24000);
        public void WarmSlotAfterPreload(string? bareVoice, ISynthesizer innerSynth, CancellationToken token)
        {
            warmEntered.Set();
            onWarm(token);
        }
    }

    [Fact]
    public async Task EngineRegistry_PreloadAsync_forwards_linked_cancellation_token_to_WarmSlotAfterPreload()
    {
        using var warmEntered = new ManualResetEventSlim(false);
        var provider = new CancellingWarmProvider(
            warmEntered,
            token =>
            {
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                token.ThrowIfCancellationRequested();
            });

        using var registry = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            providers: [provider]);

        Assert.Null(registry.Select("kokoro:af_alloy").Error);

        using var cts = new CancellationTokenSource();
        var preloadTask = registry.PreloadAsync(cts.Token);
        Assert.True(warmEntered.Wait(TimeSpan.FromSeconds(5)));

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preloadTask.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void EngineRegistry_SelectAtStartup_falls_back_to_installed_Piper_when_Supertonic_models_missing()
    {
        const string piperVoiceId = "en_US-startup-low";
        InstallPiperVoice(piperVoiceId, rate: 22050, calibrated: true);
        // models/onnx/ deliberately absent -> SupertonicEngineProvider.IsInstalled == false.

        var stSynth = new StubSynth(44100);
        var piperSynth = new StubSynth(22050);
        var stProvider = new SupertonicEngineProvider(stSynth, modelsRoot: ModelsRoot);
        var piperProvider = new PiperEngineProvider(new PiperVoiceStore(ModelsRoot), _ => piperSynth);

        Assert.False(stProvider.IsInstalled);
        Assert.True(piperProvider.IsInstalled);

        using var registry = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            providers: [stProvider, piperProvider]);

        var sel = registry.SelectAtStartup("M1");
        Assert.Null(sel.Error);
        Assert.Equal(VoiceEngine.Piper, registry.ActiveEngine);
        Assert.Equal("piper", registry.Engine);
        Assert.Equal(22050, sel.SampleRate);
        Assert.Equal(0, stSynth.RateReads);
    }

    private static IEnumerable<string> EnumerateSourceFiles(string root) =>
        Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(p =>
            {
                string norm = p.Replace('\\', '/');
                return !norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                       && !norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
            });

    private static string StripLineComments(string source) =>
        Regex.Replace(source, @"//.*$", "", RegexOptions.Multiline);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VibeSuperTonic.linux.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing VibeSuperTonic.linux.slnx.");
    }
}
