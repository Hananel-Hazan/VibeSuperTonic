using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Supertonic;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Deterministic fail-before / pass-after regression tests for the Pre-Swarm
/// Audit findings in Daemon and Onnx.Ort (HIGH-1, HIGH-2, MEDIUM-2, MEDIUM-3,
/// MEDIUM-4, MEDIUM-6, MEDIUM-8, LOW-2, LOW-4, LOW-5, LOW-11, LOW-13).
/// </summary>
public sealed class PreSwarmAuditRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-audit-daemon-{Guid.NewGuid():N}");

    public PreSwarmAuditRegressionTests()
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

    private void InstallPiperVoice(string id, int sampleRate = 22050, bool calibrated = true, bool phonikud = false)
    {
        string dir = Path.Combine(Models, PiperVoiceStore.FolderName, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, id + ".onnx"), "fake-onnx");
        string json = phonikud
            ? $$"""
            {
              "audio": { "sample_rate": {{sampleRate}}, "quality": "medium" },
              "phoneme_type": "phonikud",
              "lang_code": "he-IL",
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """
            : $$"""
            {
              "audio": { "sample_rate": {{sampleRate}}, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """;
        File.WriteAllText(Path.Combine(dir, id + ".onnx.json"), json);

        if (calibrated)
        {
            var curve = new PiperRateCalibration(
                [new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 1.8)],
                "probe",
                DateTimeOffset.UtcNow);
            curve.TrySave(Path.Combine(dir, PiperVoiceStore.CalibrationFileName), out _);
        }
    }

    private sealed class TrackedSynth(int sampleRate, Func<int>? rateGetter = null, Func<SynthesisOptions, short[]>? onSynth = null) : ISynthesizer
    {
        public int SampleRate => rateGetter is not null ? rateGetter() : sampleRate;
        public bool Disposed { get; private set; }
        public int SynthesizeCalls { get; private set; }

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            SynthesizeCalls++;
            return onSynth is not null ? onSynth(options) : new short[sampleRate / 10];
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() => Disposed = true;
    }

    private sealed class DynamicProvider(
        VoiceEngine engine,
        int ramMb,
        int sampleRate,
        Func<VoiceId, string?, ISynthesizer> factory,
        Func<VoiceId, bool>? owns = null) : IEngineProvider
    {
        public int CreateCount;
        public VoiceEngine Engine { get; } = engine;
        public string Key => EngineCapabilities.KeyFor(Engine);
        public bool OwnsVoice(VoiceId voice) => voice.Engine == Engine && (owns?.Invoke(voice) ?? true);
        public string SlotKey(VoiceId voice, string? precision) => $"{Key}:{voice.Bare.ToLowerInvariant()}";
        public int EstimatedRamMb(VoiceId voice, string? precision) => ramMb;
        public int KnownSampleRate(VoiceId voice) => sampleRate;

        public ISynthesizer Create(VoiceId voice, string? precision)
        {
            Interlocked.Increment(ref CreateCount);
            return factory(voice, precision);
        }
    }

    private sealed class NullSink(int rate) : IAudioSink
    {
        private long _written;
        public int SampleRate { get; } = rate;
        public long WrittenFrames => Volatile.Read(ref _written);
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) => Interlocked.Add(ref _written, pcm.Length);
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    // ----------------------------------------- HIGH-1: Poisoned disposed LoadedSlot

    [Fact]
    public void EngineRegistry_Select_does_not_cache_disposed_slot_when_session_flips_busy_during_commit()
    {
        int probeCalls = 0;
        bool busyOn4thProbe = true;
        var built = new List<TrackedSynth>();

        var kokoro = new DynamicProvider(VoiceEngine.Kokoro, 220, 24000, (_, _) =>
        {
            var s = new TrackedSynth(24000);
            built.Add(s);
            return s;
        });

        using var registry = TestRegistryFactory.Create(
            new TrackedSynth(44100),
            new PiperVoiceStore(Models),
            _ => new TrackedSynth(22050),
            sessionIdle: () =>
            {
                int n = Interlocked.Increment(ref probeCalls);
                // Before the fix: SelectCore probes Idle on call 1 (fast path), call 2 (pre-Create),
                // call 3 (commit lock), and call 4 (inside ActivateSlotLocked) — call 4 flipping to Busy
                // left the newly disposed slot permanently cached in _slots!
                if (busyOn4thProbe && n == 4) return SpeechStateProbe.Busy;
                return SpeechStateProbe.Idle;
            },
            _ => { },
            startIdleTimer: false);
        registry.RegisterProvider(kokoro);

        var first = registry.Select("kokoro:af_heart");
        busyOn4thProbe = false;

        // Wait briefly for any off-gate disposal triggered by NeedsIdle to finish.
        if (first.NeedsIdle)
            SpinWait.SpinUntil(() => built.Count > 0 && built[0].Disposed, TimeSpan.FromSeconds(2));

        // Now session is Idle: selecting and synthesizing MUST succeed with a live (non-disposed) synth!
        var second = registry.Select("kokoro:af_heart");
        Assert.Null(second.Error);
        Assert.False(second.NeedsIdle);
        short[] pcm = registry.Synthesize("hello", new KokoroOptions("af_heart"));
        Assert.NotEmpty(pcm);

        // Also test flipping to Busy on the 3rd probe (the single commit idle check after the fix).
        int probeCalls2 = 0;
        bool busyOn3rdProbe = true;
        var built2 = new List<TrackedSynth>();
        using var registry2 = TestRegistryFactory.Create(
            new TrackedSynth(44100),
            new PiperVoiceStore(Models),
            _ => new TrackedSynth(22050),
            sessionIdle: () =>
            {
                int n = Interlocked.Increment(ref probeCalls2);
                if (busyOn3rdProbe && n == 3) return SpeechStateProbe.Busy;
                return SpeechStateProbe.Idle;
            },
            _ => { },
            startIdleTimer: false);
        registry2.RegisterProvider(new DynamicProvider(VoiceEngine.Kokoro, 220, 24000, (_, _) =>
        {
            var s = new TrackedSynth(24000);
            built2.Add(s);
            return s;
        }));

        var busySel = registry2.Select("kokoro:af_heart");
        Assert.True(busySel.NeedsIdle);
        Assert.True(SpinWait.SpinUntil(() => built2.Count == 1 && built2[0].Disposed, TimeSpan.FromSeconds(2)));
        Assert.DoesNotContain("kokoro:af_heart", registry2.LoadedEnginesSnapshot);

        busyOn3rdProbe = false;
        var okSel = registry2.Select("kokoro:af_heart");
        Assert.Null(okSel.Error);
        Assert.NotEmpty(registry2.Synthesize("hello", new KokoroOptions("af_heart")));
    }

    // ----------------------------------------- HIGH-2: OrtSynthesizer drain gate leak

    [Fact]
    public void SupertonicSynthesizer_Synthesize_releases_drain_gate_when_CreateRunOptions_throws()
    {
        WriteTinySupertonicModels(Models);
        var synth = new SupertonicSynthesizer(Models, ExecutionProviders.Cpu, 1, 1)
        {
            DrainTimeout = TimeSpan.FromMilliseconds(250),
        };

        OrtDrainGate.CreateRunOptionsHookForTest = () => throw new ObjectDisposedException("CancellationTokenSource");
        try
        {
            Assert.Throws<ObjectDisposedException>(() =>
                synth.Synthesize("hello", new SupertonicOptions("M1", "en")));
        }
        finally
        {
            OrtDrainGate.CreateRunOptionsHookForTest = null;
        }

        var sw = Stopwatch.StartNew();
        synth.Dispose();
        sw.Stop();

        // Before the fix: _lifecycle.ReleaseAfterCall() was skipped when CreateRunOptions threw,
        // so Dispose() blocked for the full 250 ms DrainTimeout and left NativeDisposals == 0.
        Assert.Equal(1, synth.NativeDisposals);
        Assert.True(sw.ElapsedMilliseconds < 200,
            $"SupertonicSynthesizer.Dispose blocked for {sw.ElapsedMilliseconds} ms — drain gate leaked!");
    }

    // ----------------------- MEDIUM-2: Calibration save TOCTOU resurrects deleted dir

    [Fact]
    public async Task EngineRegistry_calibration_save_race_does_not_resurrect_deleted_voice_directory()
    {
        const string voiceId = "en_US-race-medium";
        InstallPiperVoice(voiceId, calibrated: false);
        string voiceDir = Path.Combine(Models, PiperVoiceStore.FolderName, voiceId);
        using var hookHit = new ManualResetEventSlim(false);
        using var finished = new ManualResetEventSlim(false);

        var (registry, piper) = TestRegistryFactory.CreateWithPiper(
            new TrackedSynth(44100),
            new PiperVoiceStore(Models),
            _ => new TrackedSynth(22050, onSynth: opts =>
            {
                float ls = ((PiperOptions)opts).LengthScale;
                return new short[(int)(22050 * Math.Max(0.1, ls))];
            }),
            () => SpeechStateProbe.Idle,
            msg =>
            {
                if (msg.Contains("calibrate:", StringComparison.Ordinal)
                    && (msg.Contains("saved to", StringComparison.Ordinal)
                        || msg.Contains("could not save", StringComparison.Ordinal)
                        || msg.Contains("cancelled", StringComparison.Ordinal)))
                {
                    finished.Set();
                }
            },
            startIdleTimer: false);
        using var _reg = registry;

        // Simulate VoiceRemove deleting models/piper/<id>/ in the exact TOCTOU window
        // AFTER MaySaveCalibration returns true and BEFORE curve.TrySave executes!
        piper.Calibration.BeforeSaveForTest = _ =>
        {
            if (Directory.Exists(voiceDir))
                Directory.Delete(voiceDir, recursive: true);
            hookHit.Set();
        };

        Assert.True(piper.Calibration.StartCalibration(voiceId));
        Assert.True(hookHit.Wait(TimeSpan.FromSeconds(5)), "Calibration never reached save hook.");
        Assert.True(finished.Wait(TimeSpan.FromSeconds(5)), "Calibration worker did not complete.");

        // Wait a beat to ensure no delayed write lands.
        await Task.Delay(50);

        Assert.False(Directory.Exists(voiceDir),
            "Calibration save TOCTOU resurrected the deleted voice directory!");
    }

    // --------------------- MEDIUM-3: SweepIdleNow & off-gate external unload races

    [Fact]
    public void EngineRegistry_SweepIdleNow_rechecks_Speechd_activity_inside_gate()
    {
        long nowMs = 0;
        InstallPiperVoice("en_US-lessac-medium");

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        var decision = new ExecutionDecision(2, "cpu", "test", FromProfile: false);
        var stFirst = new TrackedSynth(44100);
        var builtPiper = new List<TrackedSynth>();
        EngineRegistry? regRef = null;
        bool fireSpeechdOnProbe = false;

        using var switcher = new ResilientSynthesizer(
            "supertonic",
            decision,
            interOpThreads: 1,
            (_, _, _) => new TrackedSynth(44100),
            cpuFallbackDecision: () => decision,
            onGpuLatchedOff: _ => { },
            onGpuUnlatched: () => { },
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: stFirst);

        using var registry = regRef = new EngineRegistry(
            sessionIdle: () =>
            {
                // Fires right after SweepIdleNow's unlocked pre-check and BEFORE it enters lock (_gate).
                if (fireSpeechdOnProbe)
                {
                    fireSpeechdOnProbe = false;
                    regRef!.NotifySpeechdActivity();
                }
                return SpeechStateProbe.Idle;
            },
            _ => { },
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(switcher, modelsRoot: Models),
                new PiperEngineProvider(config.PiperVoices, _ => { var s = new TrackedSynth(22050); builtPiper.Add(s); return s; }),
            ]);

        registry.Synthesize("hi", new SupertonicOptions("M1", "en"));
        Assert.Null(registry.Select("piper:en_US-lessac-medium").Error);
        Assert.True(switcher.IsSessionLoaded);

        nowMs = 400_000;
        fireSpeechdOnProbe = true;
        int unloaded = registry.SweepIdleNow();

        // Because NotifySpeechdActivity arrived before SweepIdleNow took _gate,
        // SweepIdleNow MUST re-check inside _gate and unload 0 engines!
        Assert.Equal(0, unloaded);
        Assert.False(builtPiper[0].Disposed);
        Assert.True(switcher.IsSessionLoaded);
    }

    [Fact]
    public void EngineRegistry_off_gate_external_unload_aborts_when_Phonikud_is_pinned_concurrently()
    {
        long nowMs = 0;
        InstallPiperVoice("he_IL-shaul-phonikud", phonikud: true);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        EngineRegistry? regRef = null;
        EngineRegistry.EngineLease? pinnedDuringUnload = null;
        bool phonikudLoaded = true;
        int phonikudUnloads = 0;

        using var registry = regRef = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(new TrackedSynth(44100), modelsRoot: Models),
                new PiperEngineProvider(
                    config.PiperVoices,
                    _ => new TrackedSynth(22050),
                    isPhonikudResident: () => phonikudLoaded,
                    tryUnloadPhonikudGuarded: canUnload =>
                    {
                        // Concurrent caller pins Phonikud while off-gate external unload runs!
                        pinnedDuringUnload ??= regRef!.PinVoice("piper:he_IL-shaul-phonikud");
                        if (canUnload is not null && !canUnload()) return false;
                        phonikudUnloads++;
                        phonikudLoaded = false;
                        return true;
                    }),
            ]);

        registry.Synthesize("hi", new SupertonicOptions("M1", "en"));

        // Advance past idle timeout; during off-gate Phonikud unload, a caller pins Phonikud.
        nowMs = 400_000;
        _ = registry.SweepIdleNow();

        try
        {
            Assert.NotNull(pinnedDuringUnload);
            Assert.True(phonikudLoaded, "Off-gate TryUnloadExternal unloaded Phonikud even though it was concurrently pinned!");
            Assert.Equal(0, phonikudUnloads);
        }
        finally
        {
            pinnedDuringUnload?.Dispose();
        }
    }

    // --------------------- MEDIUM-4: Cold-Supertonic RAM reservation & enforcement

    [Fact]
    public void EngineRegistry_enforces_ram_budget_for_cold_Supertonic_across_all_four_acquisition_paths()
    {
        InstallPiperVoice("en_US-lessac-medium");

        // Helper verifying an idle 180 MB Piper slot is evicted under a 750 MB budget
        // whenever cold Supertonic (~650 MB; 180 + 650 = 830 > 750) is acquired.
        void AssertEvictsPiper(string pathName, Action<EngineRegistry> acquireSupertonic)
        {
            var builtPiper = new List<TrackedSynth>();
            using var reg = TestRegistryFactory.Create(
                new TrackedSynth(44100),
                new PiperVoiceStore(Models),
                _ => { var s = new TrackedSynth(22050); builtPiper.Add(s); return s; },
                () => SpeechStateProbe.Idle,
                _ => { },
                maxResidentModelMb: () => 750,
                idleUnloadSeconds: () => 0,
                startIdleTimer: false);

            if (pathName == "same-engine-SelectSupertonic")
            {
                // Leave _currentEngine null while Piper slot is resident via PinVoice.
                using (var pLease = reg.PinVoice("piper:en_US-lessac-medium"))
                {
                    Assert.NotNull(pLease);
                }
                Assert.Null(reg.ActiveEngine);
                Assert.Single(builtPiper);
            }
            else
            {
                Assert.Null(reg.Select("piper:en_US-lessac-medium").Error);
                Assert.Single(builtPiper);
            }

            acquireSupertonic(reg);

            Assert.True(SpinWait.SpinUntil(() => builtPiper[0].Disposed, TimeSpan.FromSeconds(3)),
                $"Cold Supertonic ({pathName}) did not evict idle 180 MB Piper slot under 750 MB budget.");
            Assert.DoesNotContain("piper:en_us-lessac-medium", reg.LoadedEnginesSnapshot);
        }

        AssertEvictsPiper("switch-to-Supertonic", reg => Assert.Null(reg.Select("supertonic:M1").Error));
        AssertEvictsPiper("same-engine-SelectSupertonic", reg => Assert.Null(reg.Select("supertonic:M1").Error));
        AssertEvictsPiper("PinVoice-Supertonic", reg => { using var l = reg.PinVoice("supertonic:M1"); Assert.NotNull(l); });
        AssertEvictsPiper("AcquireLeaseForOptions-Supertonic", reg => reg.Synthesize("hi", new SupertonicOptions("M1", "en")));
    }

    // --------------------- MEDIUM-6: Supertonic-free AutoDetectLanguage routing

    [Fact]
    public async Task DaemonServer_allows_AutoDetectLanguage_on_Supertonic_free_install_and_refuses_unmapped_Supertonic_fallback()
    {
        // Supertonic-free install: NO models/onnx/, default voice left at default "M1",
        // AutoDetectLanguage enabled with Hebrew + English Piper voices installed!
        InstallPiperVoice("he_IL-shaul-phonikud", sampleRate: 22050, phonikud: true);
        InstallPiperVoice("en_US-lessac-medium", sampleRate: 22050);

        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "DefaultVoice": "M1",
              "AutoDetectLanguage": true,
              "LanguageVoices": {
                "he": "piper:he_IL-shaul-phonikud",
                "en": "piper:en_US-lessac-medium"
              }
            }
            """);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        int piperCalls = 0;
        using var registry = TestRegistryFactory.Create(
            new TrackedSynth(44100),
            config.PiperVoices,
            _ => new TrackedSynth(22050, onSynth: _ => { Interlocked.Increment(ref piperCalls); return new short[2205]; }),
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false);

        using var session = new SpeechSession(registry, new NullSink(22050), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, registry, session, engines: registry);

        // 1. Hebrew text routes to piper:he_IL-shaul-phonikud even though models/onnx is absent!
        var hebReply = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "שלום עולם" });
        Assert.True(hebReply.Ok, $"Expected Hebrew AutoDetectLanguage to succeed without models/onnx, got: {hebReply.Error}");
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref piperCalls) >= 1);

        // 2. Mixed Hebrew + English routes both runs to installed Piper voices!
        var mixedReply = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "שלום Hello" });
        Assert.True(mixedReply.Ok, $"Expected mixed HE+EN AutoDetectLanguage to succeed without models/onnx, got: {mixedReply.Error}");
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        // 3. Unmapped script/language whose fallback resolves to missing Supertonic cleanly refuses!
        var unmappedReply = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "Привет мир" });
        Assert.False(unmappedReply.Ok);
        Assert.Contains("no models", unmappedReply.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    // --------------------- MEDIUM-8: Cold-load vs VoiceRemove SampleRate TOCTOU

    [Fact]
    public void EngineRegistry_cold_load_does_not_resurrect_voice_removed_during_SampleRate_read()
    {
        // Case 1: SelectCore
        bool owned1 = true;
        EngineRegistry? reg1 = null;
        TrackedSynth? created1 = null;

        var prov1 = new DynamicProvider(
            VoiceEngine.Kokoro, 220, 24000,
            factory: (_, _) =>
            {
                created1 = new TrackedSynth(24000, rateGetter: () =>
                {
                    // VoiceRemove happens AFTER provider.Create & pre-SampleRate check, BEFORE commit lock!
                    if (owned1)
                    {
                        owned1 = false;
                        reg1!.InvalidateStores();
                        reg1.UnloadVoice("kokoro:victim");
                    }
                    return 24000;
                });
                return created1;
            },
            owns: _ => owned1);

        using (reg1 = TestRegistryFactory.Create(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false))
        {
            reg1.RegisterProvider(prov1);
            var sel = reg1.Select("kokoro:victim");
            Assert.NotNull(sel.Error);
            Assert.DoesNotContain("kokoro:victim", reg1.LoadedEnginesSnapshot);
            Assert.True(SpinWait.SpinUntil(() => created1 is { Disposed: true }, TimeSpan.FromSeconds(3)),
                "Built synth from removed voice was not disposed!");
        }

        // Case 2: GetOrLoadSlotAndPin (PinVoice)
        bool owned2 = true;
        EngineRegistry? reg2 = null;
        TrackedSynth? created2 = null;

        var prov2 = new DynamicProvider(
            VoiceEngine.Kokoro, 220, 24000,
            factory: (_, _) =>
            {
                created2 = new TrackedSynth(24000, rateGetter: () =>
                {
                    if (owned2)
                    {
                        owned2 = false;
                        reg2!.InvalidateStores();
                        reg2.UnloadVoice("kokoro:victim");
                    }
                    return 24000;
                });
                return created2;
            },
            owns: _ => owned2);

        using (reg2 = TestRegistryFactory.Create(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false))
        {
            reg2.RegisterProvider(prov2);
            var lease = reg2.PinVoice("kokoro:victim");
            Assert.Null(lease);
            Assert.DoesNotContain("kokoro:victim", reg2.LoadedEnginesSnapshot);
            Assert.True(SpinWait.SpinUntil(() => created2 is { Disposed: true }, TimeSpan.FromSeconds(3)),
                "Built synth from removed voice in PinVoice was not disposed!");
        }
    }

    // --------------------- LOW-2, LOW-4, LOW-5, LOW-11, LOW-13

    [Fact]
    public void HostConfig_SettingsFor_resolves_PerVoice_override_for_unqualified_bare_Piper_voice()
    {
        InstallPiperVoice("en_US-lessac-medium");
        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "EngineSpeed": 1.0,
              "PerVoice": {
                "piper:en_US-lessac-medium": {
                  "EngineSpeed": 1.45
                }
              }
            }
            """);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        // Passing unqualified bare Piper voice ID must still find PerVoice["piper:en_US-lessac-medium"]!
        var scoped = config.SettingsFor("en_US-lessac-medium");
        Assert.Equal(1.45f, scoped.EngineSpeed, 3);
    }

    [Fact]
    public void PiperVoiceStore_CalibrationPath_and_Calibration_reject_unsafe_voice_ids()
    {
        var store = new PiperVoiceStore(Models);
        Assert.Throws<ArgumentException>(() => store.CalibrationPath("../escape"));
        Assert.Throws<ArgumentException>(() => store.CalibrationPath("/etc/passwd"));
        Assert.Null(store.Calibration("../escape"));
        Assert.Null(store.Calibration("/etc/passwd"));
    }

    [Fact]
    public void DaemonServer_VoiceInstall_and_VoiceRemove_reject_non_Piper_explicit_prefixes()
    {
        InstallPiperVoice("en_US-lessac-medium");
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        using var registry = TestRegistryFactory.Create(
            new TrackedSynth(44100), config.PiperVoices, _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        using var session = new SpeechSession(registry, new NullSink(22050), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, registry, session, engines: registry);

        var rmSupertonic = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "supertonic:en_US-lessac-medium", Force = true });
        Assert.False(rmSupertonic.Ok);
        // Must NOT have deleted the Piper voice even though Bare matched!
        Assert.True(Directory.Exists(Path.Combine(Models, "piper", "en_US-lessac-medium")));

        var rmKokoro = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "kokoro:en_US-lessac-medium", Force = true });
        Assert.False(rmKokoro.Ok);
        Assert.True(Directory.Exists(Path.Combine(Models, "piper", "en_US-lessac-medium")));
    }

    [Fact]
    public void EngineRegistry_EngineLease_refreshes_last_activity_and_slot_LastUsedMs_on_synthesis_and_release()
    {
        long nowMs = 0;
        InstallPiperVoice("en_US-lessac-medium");
        var built = new List<TrackedSynth>();

        using var registry = TestRegistryFactory.Create(
            new TrackedSynth(44100),
            new PiperVoiceStore(Models),
            _ => { var s = new TrackedSynth(22050); built.Add(s); return s; },
            () => SpeechStateProbe.Idle,
            _ => { },
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false);

        Assert.Null(registry.Select("piper:en_US-lessac-medium", out var lease).Error);
        using (lease!)
        {
            // Simulate a long render advancing clock to t=280s during synthesis and t=290s at release.
            nowMs = 280_000;
            _ = lease!.Synthesize("hello", new PiperOptions("en_US-lessac-medium"));
            nowMs = 290_000;
        }

        // At t=350s: 350s since Select, but only 60s since lease release (< 300s) -> must NOT unload!
        nowMs = 350_000;
        Assert.Equal(0, registry.SweepIdleNow());
        Assert.False(built[0].Disposed);
    }

    private sealed class FailingGpuStreamSynth(bool failFirstBlock) : IStreamingSynthesizer
    {
        public int SampleRate => 24000;
        public bool CanStream(SynthesisOptions options) => true;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => [1, 2, 3, 4];

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            if (failFirstBlock)
                throw new InvalidOperationException("CUDA failure 100: no CUDA-capable device is detected");
            yield return new StreamingAudioBlock([10, 20, 30, 40], 24000, IsFinal: true);
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task ResilientSynthesizer_SynthesizeStreamAsync_falls_back_to_CPU_on_GPU_failure()
    {
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        var coord = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });
        var gpuDecision = new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false);
        var builtProviders = new List<string>();

        using var switcher = new ResilientSynthesizer(
            "phonon",
            gpuDecision,
            interOpThreads: 1,
            (prov, _, _) =>
            {
                builtProviders.Add(prov);
                return new FailingGpuStreamSynth(failFirstBlock: false);
            },
            cpuFallbackDecision: () => coord.Decide(VoiceEngine.Phonon),
            onGpuLatchedOff: r => coord.LatchEngineGpuOff(VoiceEngine.Phonon, r),
            onGpuUnlatched: () => coord.UnlatchEngineGpu(VoiceEngine.Phonon),
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: new FailingGpuStreamSynth(failFirstBlock: true));

        var blocks = new List<StreamingAudioBlock>();
        await foreach (var b in switcher.SynthesizeStreamAsync("hello", new PhononOptions("en_default")))
            blocks.Add(b);

        Assert.Single(blocks);
        Assert.Equal([10, 20, 30, 40], blocks[0].Pcm);
        Assert.Contains(ExecutionProviders.Cpu, builtProviders);
        Assert.Equal(ExecutionProviders.Cpu, switcher.CurrentDecision.Provider);
    }

    [Fact]
    public void EngineRegistry_off_gate_Phonikud_unload_aborts_if_Phonikud_voice_is_pinned_concurrently()
    {
        long nowMs = 0;
        InstallPiperVoice("he_IL-shaul-phonikud", phonikud: true);
        bool phonikudLoaded = true;
        int phonikudUnloads = 0;
        EngineRegistry? regRef = null;
        EngineRegistry.EngineLease? pinnedPhonikud = null;

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        using var registry = regRef = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(new TrackedSynth(44100), modelsRoot: Models),
                new PiperEngineProvider(
                    config.PiperVoices,
                    _ => new TrackedSynth(22050),
                    isPhonikudResident: () => phonikudLoaded,
                    tryUnloadPhonikudGuarded: canUnload =>
                    {
                        pinnedPhonikud ??= regRef!.PinVoice("piper:he_IL-shaul-phonikud");
                        if (canUnload is not null && !canUnload()) return false;
                        phonikudUnloads++;
                        phonikudLoaded = false;
                        return true;
                    }),
            ]);

        // Warm Supertonic; Phonikud is already marked resident with no Piper slot yet.
        registry.Synthesize("hi", new SupertonicOptions("M1", "en"));

        nowMs = 400_000;
        _ = registry.SweepIdleNow();

        try
        {
            Assert.NotNull(pinnedPhonikud);
            Assert.True(phonikudLoaded, "Phonikud was unloaded despite a concurrent PinVoice!");
            Assert.Equal(0, phonikudUnloads);
        }
        finally
        {
            pinnedPhonikud?.Dispose();
        }
    }

    [Fact]
    public void DaemonServer_selection_error_resets_ToggleGate_via_Refuse()
    {
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        using var registry = TestRegistryFactory.Create(
            new TrackedSynth(44100), config.PiperVoices, _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        using var session = new SpeechSession(registry, new NullSink(44100), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, registry, session, engines: registry);

        // Request an explicit uninstalled Piper voice so PlanUtterance hits selection.Error!
        var failReply = server.Invoke(new Request
        {
            Verb = RequestVerb.Toggle,
            Text = "hello",
            Voice = "piper:xx_XX-nonexistent-medium",
        });
        Assert.False(failReply.Ok);

        // Refuse() records the refusal in diagnostics (raw Response.Fail bypassed Refuse!).
        var diag = server.Invoke(new Request { Verb = RequestVerb.Diagnostics });
        Assert.True(diag.Ok);
        Assert.Contains("refused:", diag.Diagnostics!.LastError, StringComparison.OrdinalIgnoreCase);

        // Wait past ToggleGate's debounce window so the next Toggle is evaluated against gate state.
        Thread.Sleep(ToggleGate.DefaultDebounceMs + 40);

        // Next hotkey press (Toggle) MUST NOT see ToggleGate stuck in Preparing (-> Stop);
        // it must attempt Speak cleanly!
        var nextReply = server.Invoke(new Request { Verb = RequestVerb.Toggle, Text = "hello" });
        Assert.True(nextReply.Ok, nextReply.Error);
        Assert.Equal(ToggleAction.Speak, nextReply.Action);
    }

    // --------------------- Follow-up Audit Regression Tests (Bugs 2, 3, 4, 5, LOW-10)

    [Fact]
    public void EngineRegistry_warm_hit_on_Phonikud_slot_enforces_ram_budget_for_cold_external_resource()
    {
        InstallPiperVoice("he_IL-shaul-phonikud", phonikud: true);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        var decision = new ExecutionDecision(2, "cpu", "test", FromProfile: false);

        void AssertWarmHitEvictsSupertonic(string mode)
        {
            using var switcher = new ResilientSynthesizer(
                "supertonic",
                decision,
                interOpThreads: 1,
                (_, _, _) => new TrackedSynth(44100),
                cpuFallbackDecision: () => decision,
                onGpuLatchedOff: _ => { },
                onGpuUnlatched: () => { },
                log: _ => { },
                sessionIdle: () => SpeechStateProbe.Idle,
                initialSynth: new TrackedSynth(44100));

            using var registry = new EngineRegistry(
                () => SpeechStateProbe.Idle,
                _ => { },
                maxResidentModelMb: () => 900,
                idleUnloadSeconds: () => 0,
                startIdleTimer: false,
                providers:
                [
                    new SupertonicEngineProvider(switcher, modelsRoot: Models),
                    new PiperEngineProvider(
                        config.PiperVoices,
                        _ => new TrackedSynth(22050),
                        isPhonikudResident: () => false, // Phonikud is still cold (640 MB prospective)!
                        phonikudRamMb: () => 640),
                ]);

            // Step 1: Select Phonikud Piper slot (180 MB slot + 640 MB prospective = 820 <= 900 MB).
            Assert.Null(registry.Select("piper:he_IL-shaul-phonikud").Error);

            // Step 2: Load Supertonic via PinVoice (180 MB Piper + 650 MB Supertonic = 830 <= 900 MB -> both survive!).
            using (var stLease = registry.PinVoice("supertonic:M1"))
            {
                Assert.NotNull(stLease);
                stLease!.Synthesize("hi", new SupertonicOptions("M1", "en"));
            }
            Assert.True(switcher.IsSessionLoaded, $"[{mode}] Supertonic should stay loaded while Phonikud is cold (180+650=830<=900).");

            // Step 3: Warm hit on the already-resident Phonikud slot!
            // 180 MB Piper + 650 MB Supertonic + 640 MB cold Phonikud = 1470 > 900 MB -> MUST unload idle Supertonic!
            if (mode == "alreadyCurrent-Select")
            {
                Assert.Null(registry.Select("piper:he_IL-shaul-phonikud").Error);
            }
            else
            {
                using var pLease = registry.PinVoice("piper:he_IL-shaul-phonikud");
                Assert.NotNull(pLease);
            }

            Assert.True(SpinWait.SpinUntil(() => !switcher.IsSessionLoaded, TimeSpan.FromSeconds(3)),
                $"[{mode}] Warm hit on Phonikud slot bypassed EnforceRamBudgetLocked and left 650 MB Supertonic resident!");
        }

        AssertWarmHitEvictsSupertonic("alreadyCurrent-Select");
        AssertWarmHitEvictsSupertonic("warm-PinVoice");
    }

    [Fact]
    public void EngineRegistry_evictPreviousPiperOnSelect_still_enforces_ram_budget_for_auxiliary_slots()
    {
        InstallPiperVoice("en_US-first-medium");
        InstallPiperVoice("en_US-second-medium");
        var built = new Dictionary<string, TrackedSynth>(StringComparer.OrdinalIgnoreCase);

        using var registry = TestRegistryFactory.Create(
            new TrackedSynth(44100),
            new PiperVoiceStore(Models),
            modelPath =>
            {
                string id = Path.GetFileNameWithoutExtension(modelPath);
                var s = new TrackedSynth(22050);
                built[id] = s;
                return s;
            },
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 750,
            idleUnloadSeconds: () => 0,
            evictPreviousSlotOnSelect: true,
            startIdleTimer: false);

        // Current slot = first (180 MB); auxiliary slot = second (180 MB, pinned then released).
        Assert.Null(registry.Select("piper:en_US-first-medium").Error);
        using (var aux = registry.PinVoice("piper:en_US-second-medium"))
            Assert.NotNull(aux);

        // Switching to cold Supertonic (~650 MB) with evictPreviousPiperOnSelect=true removes 'first',
        // AND must STILL run EnforceRamBudgetLocked to evict 'second' (650 + 180 = 830 > 750 MB)!
        Assert.Null(registry.Select("supertonic:M1").Error);

        Assert.True(SpinWait.SpinUntil(() => built["en_US-first-medium"].Disposed, TimeSpan.FromSeconds(2)));
        Assert.True(SpinWait.SpinUntil(() => built["en_US-second-medium"].Disposed, TimeSpan.FromSeconds(2)),
            "evictPreviousPiperOnSelect skipped EnforceRamBudgetLocked and left auxiliary Piper slot over budget!");
    }

    private sealed class ThrowingMetadataProvider(
        VoiceEngine engine,
        Func<TrackedSynth> create,
        bool throwInUsesExternal = false,
        Action? onOwnsVoice = null) : IEngineProvider
    {
        public VoiceEngine Engine { get; } = engine;
        public string Key => EngineCapabilities.KeyFor(Engine);
        public bool OwnsVoice(VoiceId voice)
        {
            onOwnsVoice?.Invoke();
            return voice.Engine == Engine;
        }
        public string SlotKey(VoiceId voice, string? precision) => $"{Key}:{voice.Bare.ToLowerInvariant()}";
        public int EstimatedRamMb(VoiceId voice, string? precision) => 200;
        public int KnownSampleRate(VoiceId voice) => 24000;
        public bool UsesExternalResource(VoiceId voice) =>
            throwInUsesExternal ? throw new InvalidDataException("corrupt config") : false;
        public ISynthesizer Create(VoiceId voice, string? precision) => create();
    }

    [Fact]
    public void EngineRegistry_cold_load_disposes_built_synth_when_post_Create_metadata_throws()
    {
        TrackedSynth? created1 = null;
        using (var reg = TestRegistryFactory.Create(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false))
        {
            reg.RegisterProvider(new ThrowingMetadataProvider(
                VoiceEngine.Kokoro,
                () => created1 = new TrackedSynth(24000),
                throwInUsesExternal: true));

            var sel = reg.Select("kokoro:af_heart");
            Assert.NotNull(sel.Error);
            Assert.NotNull(created1);
            Assert.True(created1!.Disposed, "SelectCore leaked newly built synthesizer when UsesExternalResource threw!");
        }

        TrackedSynth? created2 = null;
        using (var reg2 = TestRegistryFactory.Create(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false))
        {
            reg2.RegisterProvider(new ThrowingMetadataProvider(
                VoiceEngine.Kokoro,
                () => created2 = new TrackedSynth(24000),
                throwInUsesExternal: true));

            Assert.Null(reg2.PinVoice("kokoro:af_heart"));
            Assert.NotNull(created2);
            Assert.True(created2!.Disposed, "GetOrLoadSlotAndPin leaked newly built synthesizer when UsesExternalResource threw!");
        }
    }

    [Fact]
    public async Task EngineRegistry_cold_load_bounds_store_mutation_commit_retries_and_disposes_built_synth()
    {
        EngineRegistry? regRef = null;
        TrackedSynth? created = null;
        int ownsCalls = 0;
        bool stormActive = false;

        var provider = new ThrowingMetadataProvider(
            VoiceEngine.Kokoro,
            create: () =>
            {
                created = new TrackedSynth(24000, rateGetter: () =>
                {
                    // Trigger first mutation during SampleRate so the commit loop enters re-verification.
                    stormActive = true;
                    regRef!.InvalidateStores();
                    return 24000;
                });
                return created;
            },
            onOwnsVoice: () =>
            {
                // Keep mutating the store on every OwnsVoice check while commit loop retries!
                if (stormActive && Interlocked.Increment(ref ownsCalls) <= 50)
                    regRef!.InvalidateStores();
            });

        using var reg = regRef = TestRegistryFactory.Create(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        reg.RegisterProvider(provider);

        var selTask = Task.Run(() => reg.Select("kokoro:storm"));
        var finished = await Task.WhenAny(selTask, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(selTask, finished);

        var sel = await selTask;
        Assert.NotNull(sel.Error);
        Assert.True(ownsCalls < 20, $"Commit retry loop spun {ownsCalls} times without a retry cap!");
        Assert.True(SpinWait.SpinUntil(() => created is { Disposed: true }, TimeSpan.FromSeconds(2)),
            "Built synthesizer was not disposed when commit retry budget exhausted!");
    }

    private sealed class BlockingCanStreamAndPreloadSynth(
        ManualResetEventSlim entered,
        ManualResetEventSlim allowExit) : IStreamingSynthesizer
    {
        public int SampleRate => 24000;
        public bool Disposed { get; private set; }
        public bool DisposedWhileInside { get; private set; }
        private volatile bool _inside;

        public bool CanStream(SynthesisOptions options)
        {
            _inside = true;
            try
            {
                entered.Set();
                allowExit.Wait(TimeSpan.FromSeconds(5));
                return true;
            }
            finally
            {
                _inside = false;
            }
        }

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => [1];

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new StreamingAudioBlock([1], 24000, IsFinal: true);
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.Run(() =>
        {
            _inside = true;
            try
            {
                entered.Set();
                allowExit.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                _inside = false;
            }
        }, ct);

        public void Dispose()
        {
            if (_inside) DisposedWhileInside = true;
            Disposed = true;
        }
    }

    [Fact]
    public async Task EngineRegistry_CanStream_and_PreloadAsync_pin_slot_against_concurrent_eviction()
    {
        using var csEntered = new ManualResetEventSlim(false);
        using var csExit = new ManualResetEventSlim(false);
        var csSynth = new BlockingCanStreamAndPreloadSynth(csEntered, csExit);

        using var reg1 = TestRegistryFactory.Create(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        reg1.RegisterProvider(new DynamicProvider(VoiceEngine.Phonon, 140, 24000, (_, _) => csSynth));
        Assert.Null(reg1.Select("phonon:en_default").Error);

        var csTask = Task.Run(() => reg1.CanStream(new PhononOptions("en_default")));
        Assert.True(csEntered.Wait(TimeSpan.FromSeconds(3)));

        // Evict while CanStream is executing inside the slot!
        Assert.True(reg1.UnloadVoice("phonon:en_default"));
        await Task.Delay(60);
        Assert.False(csSynth.Disposed, "CanStream did not pin slot — concurrent UnloadVoice disposed it mid-call!");

        csExit.Set();
        Assert.True(await csTask);
        Assert.True(SpinWait.SpinUntil(() => csSynth.Disposed, TimeSpan.FromSeconds(2)));
        Assert.False(csSynth.DisposedWhileInside);

        // Now verify PreloadAsync pins the active slot against concurrent UnloadVoice!
        using var plEntered = new ManualResetEventSlim(false);
        using var plExit = new ManualResetEventSlim(false);
        var plSynth = new BlockingCanStreamAndPreloadSynth(plEntered, plExit);

        using var reg2 = TestRegistryFactory.Create(
            new TrackedSynth(44100), new PiperVoiceStore(Models), _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle, _ => { }, startIdleTimer: false);
        reg2.RegisterProvider(new DynamicProvider(VoiceEngine.Phonon, 140, 24000, (_, _) => plSynth));
        Assert.Null(reg2.Select("phonon:en_default").Error);

        var plTask = reg2.PreloadAsync();
        Assert.True(plEntered.Wait(TimeSpan.FromSeconds(3)));

        Assert.True(reg2.UnloadVoice("phonon:en_default"));
        await Task.Delay(60);
        Assert.False(plSynth.Disposed, "PreloadAsync did not pin active slot — concurrent UnloadVoice disposed it mid-preload!");

        plExit.Set();
        await plTask;
        Assert.True(SpinWait.SpinUntil(() => plSynth.Disposed, TimeSpan.FromSeconds(2)));
        Assert.False(plSynth.DisposedWhileInside);
    }

    private sealed class FailingBatchCpuSynth : ISynthesizer
    {
        public int SampleRate => 24000;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            throw new InvalidOperationException("bad input on CPU too");
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task ResilientSynthesizer_SynthesizeStreamAsync_unlatches_GPU_when_non_streaming_CPU_fallback_fails_identically()
    {
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        var coord = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });
        var gpuDecision = new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false);

        using var switcher = new ResilientSynthesizer(
            "phonon",
            gpuDecision,
            interOpThreads: 1,
            (_, _, _) => new FailingBatchCpuSynth(),
            cpuFallbackDecision: () => coord.Decide(VoiceEngine.Phonon),
            onGpuLatchedOff: r => coord.LatchEngineGpuOff(VoiceEngine.Phonon, r),
            onGpuUnlatched: () => coord.UnlatchEngineGpu(VoiceEngine.Phonon),
            log: _ => { },
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: new FailingGpuStreamSynth(failFirstBlock: true));

        // Both GPU (streaming) and CPU (non-streaming batch fallback) throw InvalidOperationException:
        // that proves the GPU was NOT the problem, so Unlatch MUST restore SweepableGpuProviders!
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in switcher.SynthesizeStreamAsync("hello", new PhononOptions("en_default")))
            {
            }
        });

        Assert.Contains(ExecutionProviders.Cuda, coord.SweepableGpuProviders(VoiceEngine.Phonon));
    }

    private sealed class ReplacedMidStreamCpuSynth(Action triggerReplace) : IStreamingSynthesizer
    {
        public int SampleRate => 24000;
        public bool CanStream(SynthesisOptions options) => true;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => [1];

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            triggerReplace();
            throw new ObjectDisposedException("old CPU session swapped out");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task ResilientSynthesizer_SynthesizeStreamAsync_updates_provider_on_idle_replacement_for_GPU_fallback()
    {
        File.WriteAllText(Path.Combine(Data, "settings.json"), """{"Provider": "gpu"}""");
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        var coord = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });
        var initialCpu = new ExecutionDecision(2, ExecutionProviders.Cpu, "cpu", FromProfile: false);
        ResilientSynthesizer? switcherRef = null;
        var builtProviders = new List<string>();

        using var switcher = switcherRef = new ResilientSynthesizer(
            "kokoro",
            initialCpu,
            interOpThreads: 1,
            (prov, _, _) =>
            {
                builtProviders.Add(prov);
                // First replacement is CUDA (fails on first block); fallback CPU succeeds!
                return new FailingGpuStreamSynth(failFirstBlock: prov == ExecutionProviders.Cuda);
            },
            cpuFallbackDecision: () => coord.Decide(VoiceEngine.Kokoro, EngineCapabilities.PrecisionFp32),
            onGpuLatchedOff: r => coord.LatchEngineGpuOff(VoiceEngine.Kokoro, r),
            onGpuUnlatched: () => coord.UnlatchEngineGpu(VoiceEngine.Kokoro),
            log: _ => { },
            reevaluateDecision: () => coord.Decide(VoiceEngine.Kokoro, EngineCapabilities.PrecisionFp32),
            wantedInterOp: () => 1,
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: new ReplacedMidStreamCpuSynth(() => switcherRef!.ReevaluateForReplacementTest()));

        var blocks = new List<StreamingAudioBlock>();
        await foreach (var b in switcher.SynthesizeStreamAsync("hello", new KokoroOptions("af_heart")))
            blocks.Add(b);

        Assert.Single(blocks);
        Assert.Equal([10, 20, 30, 40], blocks[0].Pcm);
        Assert.Equal([ExecutionProviders.Cuda, ExecutionProviders.Cpu], builtProviders);
    }

    // --------------------- Round 2 Audit Regression Tests (NEW-1, NEW-2, NEW-3)

    [Fact]
    public async Task NEW1_EngineRegistry_unregistered_engine_options_throw_immediately_without_recursion()
    {
        using var registry = TestRegistryFactory.Create(
            new TrackedSynth(44100),
            new PiperVoiceStore(Models),
            _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false);

        // No Kokoro, Phonon, or BlueTTS provider is registered.
        // Before the fix: AcquireLeaseForOptions fell back to pinning _current (Supertonic),
        // causing EngineLease.MatchesPinned() == false -> infinite mutual recursion -> StackOverflowException!
        var kokoroEx = Assert.Throws<InvalidOperationException>(() =>
            registry.SynthesizeDetailed("hello", new KokoroOptions("af_heart")));
        Assert.Contains("Kokoro", kokoroEx.Message, StringComparison.OrdinalIgnoreCase);

        var phononEx = Assert.Throws<InvalidOperationException>(() =>
            registry.SynthesizeDetailed("hello", new PhononOptions("en_default")));
        Assert.Contains("Phonon", phononEx.Message, StringComparison.OrdinalIgnoreCase);

        var blueEx = Assert.Throws<InvalidOperationException>(() =>
            registry.SynthesizeDetailed("שלום", new BlueTtsOptions("shaul", "he")));
        Assert.Contains("BlueTTS", blueEx.Message, StringComparison.OrdinalIgnoreCase);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in registry.SynthesizeStreamAsync("hello", new KokoroOptions("af_heart")))
            {
            }
        });
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in registry.SynthesizeStreamAsync("hello", new PhononOptions("en_default")))
            {
            }
        });
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in registry.SynthesizeStreamAsync("שלום", new BlueTtsOptions("shaul", "he")))
            {
            }
        });

        // Also via an active EngineLease pinned to Supertonic.
        Assert.Null(registry.Select("supertonic:M1", out var stLease).Error);
        using (stLease!)
        {
            Assert.Throws<InvalidOperationException>(() =>
                stLease!.SynthesizeDetailed("hello", new KokoroOptions("af_heart")));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in stLease!.SynthesizeStreamAsync("hello", new PhononOptions("en_default")))
                {
                }
            });
        }
    }

    [Fact]
    public async Task NEW1_DaemonServer_mixed_run_Speak_and_Render_refuse_when_secondary_run_provider_is_unregistered()
    {
        InstallPiperVoice("he_IL-shaul-phonikud", sampleRate: 22050, phonikud: true);

        // Place Kokoro files on disk so HostConfig.IsVoiceInstalled("kokoro:af_heart") is true,
        // while EngineRegistry has NO Kokoro provider registered.
        string kokoroDir = Path.Combine(Models, "kokoro");
        string kokoroVoicesDir = Path.Combine(kokoroDir, "voices");
        Directory.CreateDirectory(kokoroVoicesDir);
        File.WriteAllText(Path.Combine(kokoroDir, "model.onnx"), "fake-kokoro");
        File.WriteAllText(Path.Combine(kokoroVoicesDir, "af_heart.bin"), "fake-voice");

        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "DefaultVoice": "piper:he_IL-shaul-phonikud",
              "AutoDetectLanguage": true,
              "LanguageVoices": {
                "he": "piper:he_IL-shaul-phonikud",
                "en": "kokoro:af_heart"
              }
            }
            """);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        using var registry = TestRegistryFactory.Create(
            new TrackedSynth(44100),
            config.PiperVoices,
            _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false);

        using var session = new SpeechSession(registry, new NullSink(22050), new SpeechSessionOptions(PrimeMs: 0));
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, registry, session, engines: registry);

        // 1. Mixed-run Speak: secondary run resolves to kokoro:af_heart (no registered provider) -> MUST refuse cleanly!
        var speakReply = server.Invoke(new Request { Verb = RequestVerb.Speak, Text = "שלום Hello" });
        Assert.False(speakReply.Ok, "Mixed-run Speak should refuse when secondary run's engine provider is not registered!");
        Assert.Contains("Kokoro", speakReply.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // 2. Mixed-run Render over socket: MUST fail cleanly before emitting audio header instead of ignoring PinVoice==null!
        string sockSubDir = Path.Combine(_root, "sock");
        Directory.CreateDirectory(sockSubDir);
        string? prevXdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", sockSubDir);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var serveTask = server.RunAsync(cts.Token);
            string socketPath = Protocol.SocketPath();
            for (int i = 0; i < 100 && !File.Exists(socketPath); i++)
                await Task.Delay(20, cts.Token);

            using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
                await using var ns = new NetworkStream(client, ownsSocket: false);
                using var reader = new StreamReader(ns, Encoding.UTF8);
                await using var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };

                await writer.WriteLineAsync(Protocol.Encode(new Request
                {
                    Verb = RequestVerb.Render,
                    Text = "שלום Hello",
                }));

                string? firstLine = await reader.ReadLineAsync(cts.Token);
                Assert.NotNull(firstLine);
                var firstReply = Protocol.TryDecode<Response>(firstLine!);
                Assert.NotNull(firstReply);
                Assert.False(firstReply!.Ok, "Mixed-run Render must refuse cleanly when auxiliary voice provider is unavailable!");
                Assert.Contains("Kokoro", firstReply.Error ?? "", StringComparison.OrdinalIgnoreCase);
            }

            cts.Cancel();
            try { await serveTask; } catch (OperationCanceledException) { }
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", prevXdg);
        }
    }

    [Fact]
    public void NEW2_PiperVoiceStore_Rescan_ignores_unsafe_directory_names()
    {
        InstallPiperVoice("en_US-lessac-medium");

        // Unsafe directory names (space and leading dot) with valid-looking files inside.
        foreach (string unsafeId in new[] { "my voice", ".hidden" })
        {
            string dir = Path.Combine(Models, PiperVoiceStore.FolderName, unsafeId);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, unsafeId + ".onnx"), "fake-onnx");
            File.WriteAllText(Path.Combine(dir, unsafeId + ".onnx.json"), """
                {
                  "audio": { "sample_rate": 22050, "quality": "medium" },
                  "espeak": { "voice": "en-us" },
                  "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
                  "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
                  "num_speakers": 1
                }
                """);
        }

        var store = new PiperVoiceStore(Models);
        Assert.Equal(["en_US-lessac-medium"], store.Voices);
        Assert.Null(store.ModelPath("my voice"));
        Assert.Null(store.ModelPath(".hidden"));
        Assert.NotNull(store.ModelPath("en_US-lessac-medium"));
    }

    [Fact]
    public void NEW2_EngineRegistry_unsafe_voice_and_post_commit_failure_never_poison_slot_or_leak_lease()
    {
        // Case A: Unsafe directory under models/piper/ (e.g. space in name) must never poison _slots/_current or leak lease.
        string unsafeId = "my voice";
        string unsafeDir = Path.Combine(Models, PiperVoiceStore.FolderName, unsafeId);
        Directory.CreateDirectory(unsafeDir);
        File.WriteAllText(Path.Combine(unsafeDir, unsafeId + ".onnx"), "fake-onnx");
        File.WriteAllText(Path.Combine(unsafeDir, unsafeId + ".onnx.json"), """
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);

        var builtUnsafe = new List<TrackedSynth>();
        var (unsafeReg, unsafePiper) = TestRegistryFactory.CreateWithPiper(
            new TrackedSynth(44100),
            new PiperVoiceStore(Models),
            _ => { var s = new TrackedSynth(22050); builtUnsafe.Add(s); return s; },
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false);
        using (unsafeReg)
        {
            var sel = unsafeReg.Select($"piper:{unsafeId}", out var badLease);
            Assert.NotNull(sel.Error);
            Assert.Null(badLease);
            Assert.Empty(builtUnsafe);
            Assert.False(unsafePiper.Calibration.StartCalibration(unsafeId));
        }

        // Case B: Post-commit exception in ActivateSlotLocked (simulated via throwing _log after _slots/_current/lease commit)
        // must NOT dispose the committed slot while it remains cached AND must dispose & null out lease!
        InstallPiperVoice("en_US-postcommit-medium", calibrated: true);
        var builtSafe = new List<TrackedSynth>();
        bool throwOnEngineSwitchLog = true;
        using (var reg = TestRegistryFactory.Create(
            new TrackedSynth(44100),
            new PiperVoiceStore(Models),
            _ => { var s = new TrackedSynth(22050); builtSafe.Add(s); return s; },
            () => SpeechStateProbe.Idle,
            msg =>
            {
                if (throwOnEngineSwitchLog && msg.StartsWith("engine: supertonic -> piper", StringComparison.Ordinal))
                    throw new InvalidOperationException("simulated post-commit log failure");
            },
            startIdleTimer: false))
        {
            Assert.Null(reg.Select("supertonic:M1").Error);
            var sel = reg.Select("piper:en_US-postcommit-medium", out var lease);
            Assert.NotNull(sel.Error);
            Assert.Null(lease);
            Assert.Single(builtSafe);
            Assert.False(builtSafe[0].Disposed,
                "SelectCore disposed built synth even though ActivateSlotLocked already committed it to _slots/_current!");

            // The cached slot must remain usable and unpinned (UnloadVoice must immediately dispose it).
            throwOnEngineSwitchLog = false;
            Assert.NotEmpty(reg.Synthesize("still alive", new PiperOptions("en_US-postcommit-medium")));
            Assert.True(reg.UnloadVoice("piper:en_US-postcommit-medium"));
            Assert.True(SpinWait.SpinUntil(() => builtSafe[0].Disposed, TimeSpan.FromSeconds(2)),
                "Leaked lease/pin prevented UnloadVoice from disposing the slot!");
        }

        // Case C: Non-fatal calibration kickoff failure on cold Select, warm-hit Select, PinVoice, and NotifyVoiceInstalled
        // must never abort the committed slot or leak leases, _pins, _pinnedExternals, or _calibrationTokens.
        InstallPiperVoice("he_IL-calfail-phonikud", calibrated: false, phonikud: true);
        var builtCalFail = new List<TrackedSynth>();
        bool phonikudLoaded = true;
        int phonikudUnloads = 0;
        var calPiper = new PiperEngineProvider(
            new PiperVoiceStore(Models),
            _ => { var s = new TrackedSynth(22050); builtCalFail.Add(s); return s; },
            isPhonikudResident: () => phonikudLoaded,
            tryUnloadPhonikudGuarded: canUnload =>
            {
                if (canUnload is not null && !canUnload()) return false;
                phonikudUnloads++;
                phonikudLoaded = false;
                return true;
            });
        using (var reg = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(new TrackedSynth(44100)),
                calPiper,
            ]))
        {
            calPiper.Calibration.BeforeKickoffForTest = _ => throw new IOException("simulated calibration kickoff failure");

            // 1. Cold Select with pin: succeeds cleanly, live slot & lease, calibration failure swallowed & logged.
            var coldSel = reg.Select("piper:he_IL-calfail-phonikud", out var coldLease);
            Assert.Null(coldSel.Error);
            Assert.NotNull(coldLease);
            Assert.Single(builtCalFail);
            Assert.False(builtCalFail[0].Disposed);
            Assert.NotEmpty(coldLease!.Synthesize("שלום", new PiperOptions("he_IL-calfail-phonikud")));
            coldLease.Dispose();

            // 2. Switch to Supertonic, then warm-hit Select back to Piper: calibration kickoff throws again -> still safe!
            Assert.Null(reg.Select("supertonic:M1").Error);
            var warmSel = reg.Select("piper:he_IL-calfail-phonikud", out var warmLease);
            Assert.Null(warmSel.Error);
            Assert.NotNull(warmLease);
            Assert.Single(builtCalFail); // reused warm slot, not re-created
            Assert.False(builtCalFail[0].Disposed);
            warmLease!.Dispose();

            // 3. Explicit NotifyVoiceInstalled / StartCalibration when kickoff throws -> returns false without leaking _pinnedExternals.
            Assert.False(reg.NotifyVoiceInstalled(VoiceEngine.Piper, "he_IL-calfail-phonikud"));

            // 4. UnloadVoice must dispose the slot AND allow guarded Phonikud unload (proves zero leaked _pins / _pinnedExternals)!
            Assert.True(reg.UnloadVoice("piper:he_IL-calfail-phonikud"));
            Assert.True(SpinWait.SpinUntil(() => builtCalFail[0].Disposed, TimeSpan.FromSeconds(2)),
                "Calibration kickoff failure leaked a pin on the Piper slot!");
            Assert.Equal(1, phonikudUnloads);
            Assert.False(phonikudLoaded, "Calibration kickoff failure leaked a _pinnedExternals count on Phonikud!");

            // 5. Cold PinVoice (GetOrLoadSlotAndPin) with throwing calibration kickoff also succeeds cleanly with zero leaked pins.
            using (var pinLease = reg.PinVoice("piper:he_IL-calfail-phonikud", out var pinErr))
            {
                Assert.Null(pinErr);
                Assert.NotNull(pinLease);
                Assert.Equal(2, builtCalFail.Count);
                Assert.False(builtCalFail[1].Disposed);
            }
            Assert.True(reg.UnloadVoice("piper:he_IL-calfail-phonikud"));
            Assert.True(SpinWait.SpinUntil(() => builtCalFail[1].Disposed, TimeSpan.FromSeconds(2)),
                "Cold PinVoice with calibration kickoff failure leaked a pin!");
        }
    }

    private sealed class BlockingPreloadAndSynth(
        ManualResetEventSlim entered,
        ManualResetEventSlim allowExit,
        Func<Exception?>? throwAfterExit = null) : ISynthesizer
    {
        public int SampleRate => 44100;
        public bool Disposed { get; private set; }
        public int PreloadCalls { get; private set; }
        public int SynthCalls { get; private set; }

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            SynthCalls++;
            entered.Set();
            allowExit.Wait(TimeSpan.FromSeconds(5));
            if (throwAfterExit?.Invoke() is { } ex) throw ex;
            ObjectDisposedException.ThrowIf(Disposed, this);
            return [1, 2, 3, 4];
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.Run(() =>
        {
            PreloadCalls++;
            entered.Set();
            allowExit.Wait(TimeSpan.FromSeconds(5));
            if (throwAfterExit?.Invoke() is { } ex) throw ex;
            ObjectDisposedException.ThrowIf(Disposed, this);
        }, ct);

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task NEW3_ReevaluateWhenIdle_does_not_swap_or_dispose_during_PreloadAsync_or_SynthesizeDetailed()
    {
        File.WriteAllText(Path.Combine(Data, "settings.json"), """{"Provider":"gpu","OnnxInterOpThreads":1}""");
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        // Part A: PreloadAsync in flight while _sessionIdle() == Idle
        using var plEntered = new ManualResetEventSlim(false);
        using var plExit = new ManualResetEventSlim(false);
        var gpuPl = new BlockingPreloadAndSynth(plEntered, plExit);
        int plBuilds = 0;
        var coordPl = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });

        using (var switcher = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false),
            interOpThreads: 1,
            (prov, _, _) => { plBuilds++; return new TrackedSynth(44100); },
            cpuFallbackDecision: () => coordPl.Decide(VoiceEngine.Supertonic),
            onGpuLatchedOff: r => coordPl.LatchEngineGpuOff(VoiceEngine.Supertonic, r),
            onGpuUnlatched: () => coordPl.UnlatchEngineGpu(VoiceEngine.Supertonic),
            log: _ => { },
            reevaluateDecision: () => coordPl.Decide(VoiceEngine.Supertonic),
            wantedInterOp: () => Math.Min(Math.Max(1, config.Settings.OnnxInterOpThreads), CpuBudget.MaxInterOp),
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: gpuPl))
        {
            var plTask = switcher.PreloadAsync();
            Assert.True(plEntered.Wait(TimeSpan.FromSeconds(3)));

            File.WriteAllText(Path.Combine(Data, "settings.json"), """{"Provider":"gpu","OnnxInterOpThreads":3}""");
            config.Reload(force: true);

            Assert.False(switcher.ReevaluateWhenIdle(),
                "ReevaluateWhenIdle must NOT swap while PreloadAsync (_activeCalls > 0) is in flight!");
            Assert.Equal(0, plBuilds);
            await Task.Delay(50);
            Assert.False(gpuPl.Disposed, "ReevaluateWhenIdle disposed _current while PreloadAsync was in flight!");

            plExit.Set();
            await plTask;
            Assert.Equal(ExecutionProviders.Cuda, switcher.CurrentDecision.Provider);
            Assert.Contains(ExecutionProviders.Cuda, coordPl.SweepableGpuProviders(VoiceEngine.Supertonic));

            // Once PreloadAsync completes (_activeCalls == 0), ReevaluateWhenIdle succeeds cleanly.
            Assert.True(switcher.ReevaluateWhenIdle());
            Assert.Equal(1, plBuilds);
        }

        // Part B: SynthesizeDetailed (e.g. IPC render) in flight while _sessionIdle() == Idle
        File.WriteAllText(Path.Combine(Data, "settings.json"), """{"Provider":"gpu","OnnxInterOpThreads":1}""");
        config.Reload(force: true);
        using var synEntered = new ManualResetEventSlim(false);
        using var synExit = new ManualResetEventSlim(false);
        var gpuSyn = new BlockingPreloadAndSynth(synEntered, synExit);
        int synBuilds = 0;
        var coordSyn = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });

        using (var switcher = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false),
            interOpThreads: 1,
            (_, _, _) => { synBuilds++; return new TrackedSynth(44100); },
            cpuFallbackDecision: () => coordSyn.Decide(VoiceEngine.Supertonic),
            onGpuLatchedOff: r => coordSyn.LatchEngineGpuOff(VoiceEngine.Supertonic, r),
            onGpuUnlatched: () => coordSyn.UnlatchEngineGpu(VoiceEngine.Supertonic),
            log: _ => { },
            reevaluateDecision: () => coordSyn.Decide(VoiceEngine.Supertonic),
            wantedInterOp: () => Math.Min(Math.Max(1, config.Settings.OnnxInterOpThreads), CpuBudget.MaxInterOp),
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: gpuSyn))
        {
            var synTask = Task.Run(() => switcher.SynthesizeDetailed("hello", new SupertonicOptions("M1", "en")));
            Assert.True(synEntered.Wait(TimeSpan.FromSeconds(3)));

            File.WriteAllText(Path.Combine(Data, "settings.json"), """{"Provider":"gpu","OnnxInterOpThreads":3}""");
            config.Reload(force: true);

            Assert.False(switcher.ReevaluateWhenIdle(),
                "ReevaluateWhenIdle must NOT swap while SynthesizeDetailed (_activeCalls > 0) is in flight!");
            Assert.Equal(0, synBuilds);
            await Task.Delay(50);
            Assert.False(gpuSyn.Disposed, "ReevaluateWhenIdle disposed _current while SynthesizeDetailed was in flight!");

            synExit.Set();
            var res = await synTask;
            Assert.NotEmpty(res.Pcm);

            // Once SynthesizeDetailed finishes, ReevaluateWhenIdle swaps cleanly.
            Assert.True(switcher.ReevaluateWhenIdle());
            Assert.Equal(1, synBuilds);
        }
    }

    [Fact]
    public async Task NEW3_PreloadAsync_retries_on_replacement_after_ObjectDisposedException_without_latching_GPU()
    {
        File.WriteAllText(Path.Combine(Data, "settings.json"), """{"Provider":"gpu","OnnxInterOpThreads":1}""");
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        using var entered = new ManualResetEventSlim(false);
        using var exit = new ManualResetEventSlim(false);
        var gpuFirst = new BlockingPreloadAndSynth(
            entered, exit,
            throwAfterExit: () => new ObjectDisposedException("SupertonicSynthesizer"));
        var gpuReplacement = new BlockingPreloadAndSynth(
            new ManualResetEventSlim(true), new ManualResetEventSlim(true));

        int builds = 0;
        var builtProviders = new List<string>();
        var coord = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });
        using var switcher = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false),
            interOpThreads: 1,
            (prov, _, _) =>
            {
                builds++;
                builtProviders.Add(prov);
                return gpuReplacement;
            },
            cpuFallbackDecision: () => coord.Decide(VoiceEngine.Supertonic),
            onGpuLatchedOff: r => coord.LatchEngineGpuOff(VoiceEngine.Supertonic, r),
            onGpuUnlatched: () => coord.UnlatchEngineGpu(VoiceEngine.Supertonic),
            log: _ => { },
            reevaluateDecision: () => coord.Decide(VoiceEngine.Supertonic),
            wantedInterOp: () => Math.Min(Math.Max(1, config.Settings.OnnxInterOpThreads), CpuBudget.MaxInterOp),
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: gpuFirst);

        var preloadTask = switcher.PreloadAsync();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));

        // Trigger replacement swap via defense-in-depth test seam to verify PreloadAsync's
        // ObjectDisposedException replacement retry loop keeps GPU unlatched.
        File.WriteAllText(Path.Combine(Data, "settings.json"), """{"Provider":"gpu","OnnxInterOpThreads":3}""");
        config.Reload(force: true);
        Assert.True(switcher.ReevaluateForReplacementTest());

        exit.Set();
        await preloadTask;

        Assert.Equal(1, builds);
        Assert.Equal([ExecutionProviders.Cuda], builtProviders);
        Assert.Equal(1, gpuReplacement.PreloadCalls);
        Assert.Equal(ExecutionProviders.Cuda, switcher.CurrentDecision.Provider);
        Assert.Contains(ExecutionProviders.Cuda, coord.SweepableGpuProviders(VoiceEngine.Supertonic));
        Assert.True(switcher.IsSessionLoaded);
    }

    [Fact]
    public async Task NEW3_PreloadAsync_concurrent_FallBackToCpu_retries_on_replacement_cleanly_and_Unlatch_defers_until_idle()
    {
        File.WriteAllText(Path.Combine(Data, "settings.json"), """{"Provider":"gpu"}""");
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        // 1. Concurrent FallBackToCpu during PreloadAsync (public API only):
        //    Thread A enters PreloadAsync on gpuFirst; Thread B hits CUDA failure in SynthesizeDetailed -> FallBackToCpu;
        //    gpuFirst.PreloadAsync then throws ObjectDisposedException -> PreloadAsync retries on cpuReplacement!
        using var entered = new ManualResetEventSlim(false);
        using var exit = new ManualResetEventSlim(false);
        var cpuReplacement = new BlockingPreloadAndSynth(
            new ManualResetEventSlim(true), new ManualResetEventSlim(true));

        var gpuFirst = new ConcurrentGpuPreloadSynth(entered, exit);
        int builds = 0;
        var coord1 = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });
        using (var switcher = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false),
            interOpThreads: 1,
            (prov, _, _) =>
            {
                builds++;
                Assert.Equal(ExecutionProviders.Cpu, prov);
                return cpuReplacement;
            },
            cpuFallbackDecision: () => coord1.Decide(VoiceEngine.Supertonic),
            onGpuLatchedOff: r => coord1.LatchEngineGpuOff(VoiceEngine.Supertonic, r),
            onGpuUnlatched: () => coord1.UnlatchEngineGpu(VoiceEngine.Supertonic),
            log: _ => { },
            reevaluateDecision: () => coord1.Decide(VoiceEngine.Supertonic),
            wantedInterOp: () => 1,
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: gpuFirst))
        {
            var preloadTask = switcher.PreloadAsync();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));

            // Concurrent render triggers genuine GPU failure -> FallBackToCpu swaps _current to cpuReplacement.
            var pcm = switcher.Synthesize("fallback", new SupertonicOptions("M1", "en"));
            Assert.NotEmpty(pcm);

            exit.Set();
            await preloadTask;

            Assert.Equal(1, builds);
            Assert.Equal(1, cpuReplacement.PreloadCalls);
            Assert.Equal(ExecutionProviders.Cpu, switcher.CurrentDecision.Provider);
            Assert.True(switcher.IsSessionLoaded);
        }

        // 2. Unlatch clears GPU latch immediately while Busy and rebuilds GPU on next idle check.
        var probe = SpeechStateProbe.Busy;
        int unlatchBuilds = 0;
        var coord2 = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });
        using (var switcher = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false),
            interOpThreads: 1,
            (prov, _, _) =>
            {
                unlatchBuilds++;
                return prov == ExecutionProviders.Cpu
                    ? new TrackedSynth(44100, onSynth: _ => throw new InvalidDataException("corrupt model"))
                    : new TrackedSynth(44100);
            },
            cpuFallbackDecision: () => coord2.Decide(VoiceEngine.Supertonic),
            onGpuLatchedOff: r => coord2.LatchEngineGpuOff(VoiceEngine.Supertonic, r),
            onGpuUnlatched: () => coord2.UnlatchEngineGpu(VoiceEngine.Supertonic),
            log: _ => { },
            reevaluateDecision: () => coord2.Decide(VoiceEngine.Supertonic),
            wantedInterOp: () => 1,
            sessionIdle: () => probe,
            initialSynth: new TrackedSynth(44100, onSynth: _ => throw new InvalidDataException("corrupt model"))))
        {
            Assert.Throws<InvalidDataException>(() => switcher.Synthesize("boom", new SupertonicOptions("M1", "en")));
            // Unlatch restored GPU availability even though rebuild was deferred while session was Busy.
            Assert.Contains(ExecutionProviders.Cuda, coord2.SweepableGpuProviders(VoiceEngine.Supertonic));
            Assert.Equal(1, unlatchBuilds); // only the CPU fallback built during the throwing call

            // Once session becomes Idle, ReevaluateWhenIdle immediately rebuilds back onto CUDA.
            probe = SpeechStateProbe.Idle;
            Assert.True(switcher.ReevaluateWhenIdle());
            Assert.Equal(2, unlatchBuilds);
            Assert.Equal(ExecutionProviders.Cuda, switcher.CurrentDecision.Provider);
        }
    }

    private sealed class ConcurrentGpuPreloadSynth(
        ManualResetEventSlim entered,
        ManualResetEventSlim allowExit) : ISynthesizer
    {
        public int SampleRate => 44100;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            throw new InvalidOperationException("CUDA failure 100: device lost");
        public Task PreloadAsync(CancellationToken ct = default) => Task.Run(() =>
        {
            entered.Set();
            allowExit.Wait(TimeSpan.FromSeconds(5));
            throw new ObjectDisposedException("OrtSynthesizer");
        }, ct);
        public void Dispose() { }
    }

    [Fact]
    public void NEW4_OrtProviders_IsSupported_and_PhonikudPhonemizer_validate_platform_providers()
    {
        Assert.True(Onnx.Shared.OrtProviders.IsSupported(ExecutionProviders.Cpu));
        Assert.True(Onnx.Shared.OrtProviders.IsSupported(ExecutionProviders.Cuda));
        Assert.True(Onnx.Shared.OrtProviders.IsSupported(ExecutionProviders.OpenVino));
        Assert.True(Onnx.Shared.OrtProviders.IsSupported(ExecutionProviders.WebGpu));
        Assert.False(Onnx.Shared.OrtProviders.IsSupported(ExecutionProviders.DirectMl));
        Assert.False(Onnx.Shared.OrtProviders.IsSupported("not-a-provider"));

        Assert.Throws<ArgumentException>(() =>
            new Onnx.Shared.Piper.PhonikudPhonemizer("/tmp/m.onnx", "/tmp/tok.json", "not-a-provider"));
        Assert.Throws<ArgumentException>(() =>
            new Onnx.Shared.Piper.PhonikudPhonemizer("/tmp/m.onnx", "/tmp/tok.json", ExecutionProviders.DirectMl));
    }

    // --------------------- Round 2 Review Fix Regression Tests

    [Fact]
    public async Task Review_ResilientSynthesizer_Unlatch_restores_GPU_when_sole_caller_unwinds_and_defers_while_concurrent_or_busy()
    {
        File.WriteAllText(Path.Combine(Data, "settings.json"), """{"Provider":"gpu"}""");
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        // 1. Sole caller while Idle: after Unlatch unwinds (_activeCalls -> 0), CurrentDecision & _current are restored to CUDA immediately!
        int builds = 0;
        var coord1 = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });
        using (var switcher = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false),
            interOpThreads: 1,
            (prov, _, _) =>
            {
                builds++;
                return prov == ExecutionProviders.Cpu
                    ? new TrackedSynth(44100, onSynth: _ => throw new InvalidDataException("corrupt model"))
                    : new TrackedSynth(44100);
            },
            cpuFallbackDecision: () => coord1.Decide(VoiceEngine.Supertonic),
            onGpuLatchedOff: r => coord1.LatchEngineGpuOff(VoiceEngine.Supertonic, r),
            onGpuUnlatched: () => coord1.UnlatchEngineGpu(VoiceEngine.Supertonic),
            log: _ => { },
            reevaluateDecision: () => coord1.Decide(VoiceEngine.Supertonic),
            wantedInterOp: () => 1,
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: new TrackedSynth(44100, onSynth: _ => throw new InvalidDataException("corrupt model"))))
        {
            Assert.Throws<InvalidDataException>(() => switcher.Synthesize("boom", new SupertonicOptions("M1", "en")));

            Assert.Equal(ExecutionProviders.Cuda, switcher.CurrentDecision.Provider);
            Assert.DoesNotContain("no GPU available", switcher.CurrentDecision.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(ExecutionProviders.Cuda, coord1.SweepableGpuProviders(VoiceEngine.Supertonic));
            Assert.Equal(2, builds); // 1 CPU fallback + 1 immediate CUDA restore after _activeCalls reached 0
        }

        // 2. Concurrent active call in flight while Idle: Unlatch must NOT dispose CPU underneath the concurrent call;
        //    it rebuilds CUDA automatically once the concurrent call completes (_activeCalls -> 0).
        using var synthEntered = new ManualResetEventSlim(false);
        using var synthExit = new ManualResetEventSlim(false);
        using var preloadEntered = new ManualResetEventSlim(false);
        using var preloadExit = new ManualResetEventSlim(false);
        var cpuFallback = new DelegatingCpuUnlatchSynth(synthEntered, synthExit, preloadEntered, preloadExit);
        int concBuilds = 0;
        var coord2 = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });
        using (var switcher = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false),
            interOpThreads: 1,
            (prov, _, _) =>
            {
                concBuilds++;
                return prov == ExecutionProviders.Cpu ? cpuFallback : new TrackedSynth(44100);
            },
            cpuFallbackDecision: () => coord2.Decide(VoiceEngine.Supertonic),
            onGpuLatchedOff: r => coord2.LatchEngineGpuOff(VoiceEngine.Supertonic, r),
            onGpuUnlatched: () => coord2.UnlatchEngineGpu(VoiceEngine.Supertonic),
            log: _ => { },
            reevaluateDecision: () => coord2.Decide(VoiceEngine.Supertonic),
            wantedInterOp: () => 1,
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: new TrackedSynth(44100, onSynth: _ => throw new InvalidDataException("corrupt model"))))
        {
            // Thread A fails on GPU -> falls back to CPU -> pauses inside CPU synth before throwing same exception.
            var failTask = Task.Run(() => Assert.Throws<InvalidDataException>(() =>
                switcher.Synthesize("boom", new SupertonicOptions("M1", "en"))));
            Assert.True(synthEntered.Wait(TimeSpan.FromSeconds(3)));

            // Thread B starts PreloadAsync on the CPU fallback so _activeCalls == 2.
            var concurrentTask = switcher.PreloadAsync();
            Assert.True(preloadEntered.Wait(TimeSpan.FromSeconds(3)));

            // Let Thread A throw and unwind Unlatch while Thread B is STILL inside PreloadAsync (_activeCalls == 1).
            synthExit.Set();
            await failTask;

            // GPU latch is cleared, but CPU fallback MUST NOT have been swapped/disposed underneath Thread B!
            Assert.Contains(ExecutionProviders.Cuda, coord2.SweepableGpuProviders(VoiceEngine.Supertonic));
            Assert.Equal(1, concBuilds);
            Assert.False(cpuFallback.Disposed);

            // Once Thread B completes (_activeCalls -> 0), EndActiveCall automatically restores CUDA!
            preloadExit.Set();
            await concurrentTask;
            Assert.Equal(ExecutionProviders.Cuda, switcher.CurrentDecision.Provider);
            Assert.DoesNotContain("no GPU available", switcher.CurrentDecision.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, concBuilds);
        }

        // 3. Busy session: Unlatch clears GPU latch immediately, does NOT rebuild while Busy, then rebuilds once Idle.
        var probe = SpeechStateProbe.Busy;
        int busyBuilds = 0;
        var coord3 = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });
        using (var switcher = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false),
            interOpThreads: 1,
            (prov, _, _) =>
            {
                busyBuilds++;
                return prov == ExecutionProviders.Cpu
                    ? new TrackedSynth(44100, onSynth: _ => throw new InvalidDataException("corrupt model"))
                    : new TrackedSynth(44100);
            },
            cpuFallbackDecision: () => coord3.Decide(VoiceEngine.Supertonic),
            onGpuLatchedOff: r => coord3.LatchEngineGpuOff(VoiceEngine.Supertonic, r),
            onGpuUnlatched: () => coord3.UnlatchEngineGpu(VoiceEngine.Supertonic),
            log: _ => { },
            reevaluateDecision: () => coord3.Decide(VoiceEngine.Supertonic),
            wantedInterOp: () => 1,
            sessionIdle: () => probe,
            initialSynth: new TrackedSynth(44100, onSynth: _ => throw new InvalidDataException("corrupt model"))))
        {
            Assert.Throws<InvalidDataException>(() => switcher.Synthesize("boom", new SupertonicOptions("M1", "en")));
            Assert.Contains(ExecutionProviders.Cuda, coord3.SweepableGpuProviders(VoiceEngine.Supertonic));
            Assert.Equal(1, busyBuilds); // deferred while Busy

            probe = SpeechStateProbe.Idle;
            Assert.True(switcher.ReevaluateWhenIdle());
            Assert.Equal(2, busyBuilds);
            Assert.Equal(ExecutionProviders.Cuda, switcher.CurrentDecision.Provider);
        }
    }

    private sealed class DelegatingCpuUnlatchSynth(
        ManualResetEventSlim synthEntered,
        ManualResetEventSlim synthExit,
        ManualResetEventSlim preloadEntered,
        ManualResetEventSlim preloadExit) : ISynthesizer
    {
        public int SampleRate => 44100;
        public bool Disposed { get; private set; }
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            synthEntered.Set();
            synthExit.Wait(TimeSpan.FromSeconds(5));
            throw new InvalidDataException("corrupt model");
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.Run(() =>
        {
            preloadEntered.Set();
            preloadExit.Wait(TimeSpan.FromSeconds(5));
            ObjectDisposedException.ThrowIf(Disposed, this);
        }, ct);
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void Review_ResilientSynthesizer_WithGpuFallback_handles_GPU_failure_after_replacement_swap()
    {
        File.WriteAllText(Path.Combine(Data, "settings.json"), """{"Provider":"gpu"}""");
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        ResilientSynthesizer? switcherRef = null;
        var builtProviders = new List<string>();
        var staleCpu = new TrackedSynth(44100, onSynth: _ =>
        {
            Assert.True(switcherRef!.ReevaluateForReplacementTest());
            throw new ObjectDisposedException("old CPU session swapped out");
        });
        var coord = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });

        using var switcher = switcherRef = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(2, ExecutionProviders.Cpu, "cpu", FromProfile: false),
            interOpThreads: 1,
            (prov, _, _) =>
            {
                builtProviders.Add(prov);
                return prov == ExecutionProviders.Cuda
                    ? new TrackedSynth(44100, onSynth: _ => throw new InvalidOperationException("CUDA failure 100: device lost"))
                    : new TrackedSynth(44100);
            },
            cpuFallbackDecision: () => coord.Decide(VoiceEngine.Supertonic),
            onGpuLatchedOff: r => coord.LatchEngineGpuOff(VoiceEngine.Supertonic, r),
            onGpuUnlatched: () => coord.UnlatchEngineGpu(VoiceEngine.Supertonic),
            log: _ => { },
            reevaluateDecision: () => coord.Decide(VoiceEngine.Supertonic),
            wantedInterOp: () => 1,
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: staleCpu);

        var result = switcher.SynthesizeDetailed("hello", new SupertonicOptions("M1", "en"));
        Assert.NotEmpty(result.Pcm);
        Assert.Equal([ExecutionProviders.Cuda, ExecutionProviders.Cpu], builtProviders);
        Assert.Equal(ExecutionProviders.Cpu, switcher.CurrentDecision.Provider);
        Assert.Empty(coord.SweepableGpuProviders(VoiceEngine.Supertonic));
    }

    [Fact]
    public async Task Review_ResilientSynthesizer_Dispose_does_not_trigger_FallBackToCpu_or_leak_session()
    {
        File.WriteAllText(Path.Combine(Data, "settings.json"), """{"Provider":"gpu"}""");
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        using var entered = new ManualResetEventSlim(false);
        using var exit = new ManualResetEventSlim(false);
        var gpuFirst = new BlockingPreloadAndSynth(entered, exit);
        int builds = 0;
        var coord = new EngineExecutionCoordinator(config, ExecutionProviders.Cuda, null, _ => { });

        var switcher = new ResilientSynthesizer(
            "supertonic",
            new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false),
            interOpThreads: 1,
            (_, _, _) => { builds++; return new TrackedSynth(44100); },
            cpuFallbackDecision: () => coord.Decide(VoiceEngine.Supertonic),
            onGpuLatchedOff: r => coord.LatchEngineGpuOff(VoiceEngine.Supertonic, r),
            onGpuUnlatched: () => coord.UnlatchEngineGpu(VoiceEngine.Supertonic),
            log: _ => { },
            reevaluateDecision: () => coord.Decide(VoiceEngine.Supertonic),
            wantedInterOp: () => 1,
            sessionIdle: () => SpeechStateProbe.Idle,
            initialSynth: gpuFirst)
        {
            DisposeDrainTimeout = TimeSpan.FromMilliseconds(20),
        };

        var preloadTask = switcher.PreloadAsync();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));

        // Disposing the switcher while PreloadAsync is in flight disposes gpuFirst -> ObjectDisposedException.
        switcher.Dispose();
        exit.Set();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => preloadTask);
        Assert.Equal(0, builds);
        Assert.False(switcher.ReevaluateWhenIdle());
    }

    [Fact]
    public void Review_EngineRegistry_SelectSupertonic_and_warm_PinVoice_never_leak_lease_on_post_pin_exception()
    {
        InstallPiperVoice("en_US-leakcheck-medium", calibrated: true);
        var builtPiper = new List<TrackedSynth>();
        bool throwOnSupertonicSwitchLog = false;
        int unloadThrows = 0;

        using var reg = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            msg =>
            {
                if (throwOnSupertonicSwitchLog && msg.StartsWith("engine: piper -> supertonic", StringComparison.Ordinal))
                    throw new InvalidOperationException("simulated post-pin Supertonic log failure");
            },
            maxResidentModelMb: () => unloadThrows > 0 ? 1 : 2000,
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(new TrackedSynth(44100)),
                new PiperEngineProvider(
                    new PiperVoiceStore(Models),
                    _ => { var s = new TrackedSynth(22050); builtPiper.Add(s); return s; },
                    isPhonikudResident: () => true,
                    tryUnloadPhonikudGuarded: _ =>
                    {
                        if (unloadThrows > 0)
                        {
                            unloadThrows--;
                            throw new InvalidOperationException("simulated external unload throw");
                        }
                        return true;
                    }),
            ]);

        // 1. SelectSupertonic throwing after PinSpecificLocked must return Selection.Error, null lease, and zero pin leak!
        Assert.Null(reg.Select("piper:en_US-leakcheck-medium").Error);
        throwOnSupertonicSwitchLog = true;
        var stSel = reg.Select("supertonic:M1", out var stLease);
        throwOnSupertonicSwitchLog = false;
        Assert.NotNull(stSel.Error);
        Assert.Null(stLease);

        // 2. Warm PinVoice throwing inside UnloadExternals after PinSpecificLocked must dispose its warmLease!
        unloadThrows = 1;
        var pinLease = reg.PinVoice("piper:en_US-leakcheck-medium", out var pinErr);
        Assert.Null(pinLease);
        Assert.NotNull(pinErr);

        // UnloadVoice must immediately dispose the Piper synth (proving warmLease did NOT leak a pin!).
        Assert.True(reg.UnloadVoice("piper:en_US-leakcheck-medium"));
        Assert.True(SpinWait.SpinUntil(() => builtPiper[0].Disposed, TimeSpan.FromSeconds(2)),
            "Warm PinVoice leaked a pin when UnloadExternals threw!");
    }

    [Fact]
    public void Review_EngineRegistry_AcquireLeaseForOptions_checks_provider_OwnsVoice_before_Create()
    {
        using var reg = TestRegistryFactory.Create(
            new TrackedSynth(44100),
            new PiperVoiceStore(Models),
            _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false);

        var kokoro = new DynamicProvider(
            VoiceEngine.Kokoro, 220, 24000,
            (_, _) => new TrackedSynth(24000),
            owns: v => string.Equals(v.Bare, "af_heart", StringComparison.OrdinalIgnoreCase));
        reg.RegisterProvider(kokoro);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            reg.SynthesizeDetailed("hello", new KokoroOptions("not_installed")));
        Assert.Contains("not installed", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, kokoro.CreateCount);
    }

    [Fact]
    public void Review_PiperVoiceStore_Rescan_ignores_leading_or_trailing_whitespace_directory_names()
    {
        InstallPiperVoice("en_US-lessac-medium");
        foreach (string badId in new[] { " en_US-padded", "en_US-padded " })
        {
            string dir = Path.Combine(Models, PiperVoiceStore.FolderName, badId);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, badId + ".onnx"), "fake");
            File.WriteAllText(Path.Combine(dir, badId + ".onnx.json"), """
                {
                  "audio": { "sample_rate": 22050, "quality": "medium" },
                  "espeak": { "voice": "en-us" },
                  "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
                  "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
                  "num_speakers": 1
                }
                """);
        }

        var store = new PiperVoiceStore(Models);
        Assert.Equal(["en_US-lessac-medium"], store.Voices);
    }

    // ----------------------------------------- Tiny synthetic ONNX helper

    private static void WriteTinySupertonicModels(string root)
    {
        string onnxDir = Path.Combine(root, "onnx");
        string stylesDir = Path.Combine(root, "voice_styles");
        Directory.CreateDirectory(onnxDir);
        Directory.CreateDirectory(stylesDir);

        File.WriteAllText(Path.Combine(onnxDir, "tts.json"),
            """{"ae":{"sample_rate":44100,"base_chunk_size":512},"ttl":{"chunk_compress_factor":6,"latent_dim":24}}""");
        File.WriteAllText(Path.Combine(onnxDir, "unicode_indexer.json"), "[0,1,2]");

        byte[] tiny = BuildIdentityOnnx();
        foreach (string name in new[] { "duration_predictor", "text_encoder", "vector_estimator", "vocoder" })
            File.WriteAllBytes(Path.Combine(onnxDir, name + ".onnx"), tiny);

        File.WriteAllText(Path.Combine(stylesDir, "M1.json"),
            """{"style_ttl":{"dims":[1,1,1],"data":[[[1.0]]]},"style_dp":{"dims":[1,1,1],"data":[[[1.0]]]}}""");
    }

    private static byte[] BuildIdentityOnnx()
    {
        static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
        static byte[] Raw(ulong v)
        {
            var bytes = new List<byte>();
            do
            {
                byte b = (byte)(v & 0x7F);
                v >>= 7;
                if (v != 0) b |= 0x80;
                bytes.Add(b);
            } while (v != 0);
            return bytes.ToArray();
        }
        static byte[] Varint(int field, ulong value) => Concat(Raw((ulong)(field << 3)), Raw(value));
        static byte[] Bytes(int field, byte[] payload) =>
            Concat(Raw((ulong)((field << 3) | 2)), Raw((ulong)payload.Length), payload);
        static byte[] Str(int field, string s) => Bytes(field, Encoding.UTF8.GetBytes(s));

        byte[] tensorType = Concat(Varint(1, 1), Bytes(2, Bytes(1, Varint(1, 1))));
        byte[] ValueInfo(string name) => Concat(Str(1, name), Bytes(2, Bytes(1, tensorType)));
        byte[] node = Concat(Str(1, "x"), Str(2, "y"), Str(3, "n"), Str(4, "Identity"));
        byte[] graph = Concat(Bytes(1, node), Str(2, "g"), Bytes(11, ValueInfo("x")), Bytes(12, ValueInfo("y")));
        return Concat(Varint(1, 8), Str(2, "vst-test"), Bytes(7, graph), Bytes(8, Varint(2, 13)));
    }
}
