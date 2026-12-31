using System.Text.Json;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class Phase4RegistryAndConfigTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-phase4-m1-{Guid.NewGuid():N}");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public Phase4RegistryAndConfigTests()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
        Directory.CreateDirectory(Path.Combine(Models, "voice_styles"));
        File.WriteAllText(Path.Combine(Models, "voice_styles", "M1.json"), "{}");
    }

    public void Dispose()
    {
        LinuxDataPaths.InvalidateWritableCacheForTest();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class TrackedSynth(
        int sampleRate,
        Action? onDispose = null,
        Func<int>? rateReader = null) : ISynthesizer
    {
        private int _disposed;
        public bool Disposed => Volatile.Read(ref _disposed) != 0;
        public int SampleRate => rateReader is not null ? rateReader() : sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => new short[sampleRate / 20];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                onDispose?.Invoke();
        }
    }

    private sealed class TestProvider(
        VoiceEngine engine,
        int ramMb,
        Func<VoiceId, string?, ISynthesizer> create,
        bool deferStartup = false,
        bool ownsInstances = true,
        Func<VoiceId, bool>? ownsVoice = null,
        Func<bool>? isExternalResident = null,
        Func<Func<bool>?, bool>? tryUnloadExternal = null,
        Func<VoiceId, bool>? usesExternal = null,
        int externalRamMb = 200) : IEngineProvider
    {
        public VoiceEngine Engine => engine;
        public bool DeferSampleRateOnStartup => deferStartup;
        public bool OwnsInstances => ownsInstances;
        public bool OwnsVoice(VoiceId voice) => voice.Engine == engine && (ownsVoice?.Invoke(voice) ?? true);
        public string SlotKey(VoiceId voice, string? precision) => $"{EngineCapabilities.KeyFor(engine)}:{voice.Bare.ToLowerInvariant()}";
        public int EstimatedRamMb(VoiceId voice, string? precision) => ramMb;
        public ISynthesizer Create(VoiceId voice, string? precision) => create(voice, precision);
        public bool IsExternalResident() => isExternalResident?.Invoke() ?? false;
        public int ExternalEstimatedRamMb => externalRamMb;
        public bool UsesExternalResource(VoiceId voice) => usesExternal?.Invoke(voice) ?? !ownsInstances;
        public bool TryUnloadExternal(Func<bool>? canUnload) => tryUnloadExternal?.Invoke(canUnload) ?? false;
    }

    private void InstallPiperVoice(string id, int rate = 22050, bool phonikud = false)
    {
        string dir = Path.Combine(Models, PiperVoiceStore.FolderName, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, id + ".onnx"), "fake");
        string extra = phonikud ? "\"phoneme_type\": \"phonikud\", \"lang_code\": \"he-IL\"," : "\"espeak\": { \"voice\": \"en-us\" },";
        File.WriteAllText(Path.Combine(dir, id + ".onnx.json"), $$"""
            {
              "audio": { "sample_rate": {{rate}}, "quality": "medium" },
              {{extra}}
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VibeSuperTonic.linux.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public void Phase4_M1_source_guardrails_LOC_and_EngineRegistry_purity()
    {
        string root = FindRepoRoot();
        string daemonDir = Path.Combine(root, "src", "VibeSuperTonic.Daemon");

        var limits = new (string File, int MaxLoc)[]
        {
            ("EngineProviderContracts.cs", 600),
            ("SupertonicEngineProvider.cs", 600),
            ("PiperEngineProvider.cs", 600),
            ("EngineSlotManager.cs", 600),
            ("MemoryBudgetManager.cs", 600),
            ("EngineRegistry.cs", 550),
            ("LinuxSettings.cs", 600),
            ("SettingsStore.cs", 600),
            ("LanguageRouter.cs", 600),
            ("HostConfig.cs", 400),
        };

        foreach (var (file, maxLoc) in limits)
        {
            string full = Path.Combine(daemonDir, file);
            Assert.True(File.Exists(full), $"Expected M1 file '{file}' to exist.");
            int loc = File.ReadAllLines(full).Length;
            Assert.True(loc <= maxLoc, $"M1 file '{file}' has {loc} LOC, exceeding budget {maxLoc}.");
        }

        string registrySource = File.ReadAllText(Path.Combine(daemonDir, "EngineRegistry.cs"));
        Assert.Contains("public class EngineRegistry : IStreamingSynthesizer", registrySource, StringComparison.Ordinal);
        Assert.DoesNotContain("partial class EngineRegistry", registrySource, StringComparison.Ordinal);
        string stripped = Regex.Replace(registrySource, @"//.*$", "", RegexOptions.Multiline);
        Assert.DoesNotContain("PiperCalibrationManager", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("_calibration", stripped, StringComparison.OrdinalIgnoreCase);

        string slotManagerSource = File.ReadAllText(Path.Combine(daemonDir, "EngineSlotManager.cs"));
        Assert.Contains("AcquireOrLoadSlot(", slotManagerSource, StringComparison.Ordinal);
    }

    [Fact]
    public void EngineSlotManager_runs_cold_Create_and_DisposeOutsideGate_off_gate_and_aborts_cleanly()
    {
        bool abort = false;
        EngineRegistry? regRef = null;
        var built = new List<TrackedSynth>();
        bool inspectedRegistryInsideCreate = false;
        bool inspectedRegistryInsideDispose = false;

        var kokoro = new TestProvider(
            VoiceEngine.Kokoro,
            220,
            (vid, precision) =>
            {
                // Must not deadlock calling into EngineRegistry._state.Gate during cold Create!
                _ = regRef!.ActiveEngine;
                _ = regRef.ResidentModelMb;
                inspectedRegistryInsideCreate = true;
                abort = true;
                var s = new TrackedSynth(24000, onDispose: () =>
                {
                    _ = regRef.ResidentModelMb;
                    inspectedRegistryInsideDispose = true;
                });
                built.Add(s);
                return s;
            });

        using var reg = regRef = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            providers: [kokoro]);

        var sel = reg.Select("kokoro:af_heart", shouldAbort: () => abort);
        Assert.True(sel.NeedsIdle);
        Assert.Null(sel.Error);
        Assert.True(inspectedRegistryInsideCreate);
        Assert.Single(built);
        Assert.True(SpinWait.SpinUntil(() => built[0].Disposed && inspectedRegistryInsideDispose, TimeSpan.FromSeconds(3)));
        Assert.Empty(reg.LoadedEnginesSnapshot);
    }

    [Fact]
    public void EngineSlotManager_SelectAtStartup_abort_preemption_disposes_off_gate_without_reading_SampleRate()
    {
        bool abort = false;
        int rateReads = 0;
        var built = new List<TrackedSynth>();

        var st = new TestProvider(
            VoiceEngine.Supertonic,
            650,
            (_, _) =>
            {
                abort = true;
                var s = new TrackedSynth(44100, rateReader: () => { Interlocked.Increment(ref rateReads); return 44100; });
                built.Add(s);
                return s;
            },
            deferStartup: true);

        using var reg = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            providers: [st]);

        var sel = reg.SelectAtStartup("supertonic:M1", shouldAbort: () => abort);
        Assert.True(sel.NeedsIdle);
        Assert.Equal(0, rateReads);
        Assert.Single(built);
        Assert.True(SpinWait.SpinUntil(() => built[0].Disposed, TimeSpan.FromSeconds(3)));
        Assert.Null(reg.ActiveEngine);
        Assert.Empty(reg.LoadedEnginesSnapshot);
    }

    [Fact]
    public void EngineSlotManager_store_mutation_during_commit_retries_and_disposes_when_voice_removed()
    {
        bool stillOwned = true;
        EngineRegistry? regRef = null;
        var built = new List<TrackedSynth>();

        var kokoro = new TestProvider(
            VoiceEngine.Kokoro,
            220,
            (_, _) =>
            {
                var s = new TrackedSynth(24000, rateReader: () =>
                {
                    stillOwned = false;
                    regRef!.InvalidateStores();
                    return 24000;
                });
                built.Add(s);
                return s;
            },
            ownsVoice: _ => stillOwned);

        using var reg = regRef = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            providers: [kokoro]);

        var sel = reg.Select("kokoro:af_heart");
        Assert.NotNull(sel.Error);
        Assert.Contains("not installed", sel.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(SpinWait.SpinUntil(() => built.Count == 1 && built[0].Disposed, TimeSpan.FromSeconds(3)));
        Assert.Empty(reg.LoadedEnginesSnapshot);
    }

    [Fact]
    public void MemoryBudgetManager_evicts_unpinned_LRU_respects_external_pins_and_sweeps_idle()
    {
        long now = 1_000;
        bool externalResident = true;
        int externalUnloads = 0;
        var piperBuilt = new List<TrackedSynth>();
        var kokoroBuilt = new List<TrackedSynth>();

        var piper = new TestProvider(
            VoiceEngine.Piper,
            180,
            (_, _) => { var s = new TrackedSynth(22050); piperBuilt.Add(s); return s; },
            isExternalResident: () => externalResident,
            usesExternal: _ => true,
            externalRamMb: 250,
            tryUnloadExternal: canUnload =>
            {
                if (canUnload is not null && !canUnload()) return false;
                Interlocked.Increment(ref externalUnloads);
                externalResident = false;
                return true;
            });

        var kokoro = new TestProvider(
            VoiceEngine.Kokoro,
            220,
            (_, _) => { var s = new TrackedSynth(24000); kokoroBuilt.Add(s); return s; });

        using var reg = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 450,
            idleUnloadSeconds: () => 60,
            nowMs: () => now,
            startIdleTimer: false,
            providers: [piper, kokoro]);

        // Load piper (180 + 250 external = 430 <= 450), then take a pin lease on piper.
        Assert.Null(reg.Select("piper:he_IL-shaul-phonikud", out var piperLease).Error);
        Assert.NotNull(piperLease);
        Assert.Equal(430, reg.ResidentModelMb);

        // Selecting kokoro (+220 = 650 > 450) cannot evict pinned piper or pinned external.
        now = 2_000;
        Assert.Null(reg.Select("kokoro:af_alloy").Error);
        Assert.False(piperBuilt[0].Disposed);
        Assert.True(externalResident);
        Assert.Equal(0, externalUnloads);

        // Release piper lease, then UnloadVoice: external unloads once unpinned.
        piperLease!.Dispose();
        Assert.True(reg.UnloadVoice("piper:he_IL-shaul-phonikud"));
        Assert.True(SpinWait.SpinUntil(() => piperBuilt[0].Disposed && !externalResident, TimeSpan.FromSeconds(3)));
        Assert.Equal(1, externalUnloads);

        // Speechd suppression blocks SweepIdleNow inside 10 min window, then unloads once past window.
        now = 3_000;
        reg.NotifySpeechdActivity();
        now = 90_000;
        Assert.Equal(0, reg.SweepIdleNow());
        Assert.False(kokoroBuilt[0].Disposed);

        now = 700_000;
        Assert.Equal(1, reg.SweepIdleNow());
        Assert.True(SpinWait.SpinUntil(() => kokoroBuilt[0].Disposed, TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void SettingsStore_and_LanguageRouter_preserve_reload_scoping_and_multilingual_routing_parity()
    {
        InstallPiperVoice("he_IL-shaul-phonikud", rate: 22050, phonikud: true);
        InstallPiperVoice("en_US-lessac-medium", rate: 22050, phonikud: false);

        string settingsPath = Path.Combine(Data, "settings.json");
        File.WriteAllText(settingsPath, """
            {
              // Comments & trailing commas supported by HostConfigJsonContext
              "DefaultVoice": "M1",
              "AutoDetectLanguage": true,
              "LanguageVoices": {
                "he": "piper:he_IL-shaul-phonikud",
                "en": "piper:xx_XX-missing-voice"
              },
              "PerVoice": {
                "piper:he_IL-shaul-phonikud": { "VolumeTrimDb": -3.0 }
              },
              "UseDirectML": true,
            }
            """);

        LinuxDataPaths.InvalidateWritableCacheForTest();
        var config = new HostConfig(Data, Models);
        Assert.True(config.Reload(force: true));
        Assert.False(config.Reload(force: false)); // mtime unchanged -> no-op
        Assert.Empty(Directory.GetFiles(Data, ".write-probe-*"));

        // Preserves LinuxSettings.Extra via HostConfigJsonContext / SettingsJsonOptions
        Assert.NotNull(config.Settings.Extra);
        Assert.True(config.Settings.Extra!.ContainsKey("UseDirectML"));
        string serialized = JsonSerializer.Serialize(config.Settings, SettingsJsonOptions.Default);
        Assert.Contains("UseDirectML", serialized);

        // Scoped settings resolution works for both qualified and unqualified voices
        Assert.Equal(-3.0f, config.SettingsFor("piper:he_IL-shaul-phonikud").VolumeTrimDb, 3);
        Assert.Equal(-3.0f, config.SettingsFor("he_IL-shaul-phonikud").VolumeTrimDb, 3);
        Assert.Equal(-3.0f, config.SessionOptionsFor("he_IL-shaul-phonikud").VolumeScale > 0 ? config.SettingsFor("he_IL-shaul-phonikud").VolumeTrimDb : 0f, 3);

        // LanguageRouter helpers
        Assert.Equal("en-US", HostConfig.KokoroLanguageForVoice("af_alloy"));
        Assert.Equal("en-GB", HostConfig.KokoroLanguageForVoice("bf_emma"));
        Assert.True(HostConfig.IsLocalePrefix("en_US"));
        Assert.False(HostConfig.IsLocalePrefix("not_a_valid_locale_prefix"));

        // Mixed Hebrew + English with missing mapped English voice emits fallback notice & resolves cleanly
        var runs = config.ResolveScriptRuns("שלום Hello", explicitVoice: null, explicitLanguage: null, rateScale: 1.0, out string? notice);
        Assert.NotNull(notice);
        Assert.Contains("xx_XX-missing-voice", notice);
        Assert.Equal(2, runs.Count);
        Assert.Equal("piper:he_IL-shaul-phonikud", runs[0].Voice);
        Assert.Equal("piper:en_US-lessac-medium", runs[1].Voice);

        var target = config.ResolveBenchmarkTarget();
        Assert.NotNull(target);
        Assert.NotEmpty(config.BuildStartupWarmupSteps(VoiceEngine.Supertonic, "M1"));
    }
}
