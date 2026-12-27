using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Onnx.Ort;
using VibeSuperTonic.Onnx.Shared;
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

        using var registry = new EngineRegistry(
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
        using var registry2 = new EngineRegistry(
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
    public void OrtSynthesizer_Synthesize_releases_drain_gate_when_CreateRunOptions_throws()
    {
        WriteTinySupertonicModels(Models);
        var synth = new OrtSynthesizer(Models, ExecutionProviders.Cpu, 1, 1)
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
            $"OrtSynthesizer.Dispose blocked for {sw.ElapsedMilliseconds} ms — drain gate leaked!");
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

        using var registry = new EngineRegistry(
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

        // Simulate VoiceRemove deleting models/piper/<id>/ in the exact TOCTOU window
        // AFTER MaySaveCalibration returns true and BEFORE curve.TrySave executes!
        registry.BeforeCalibrationSaveForTest = _ =>
        {
            if (Directory.Exists(voiceDir))
                Directory.Delete(voiceDir, recursive: true);
            hookHit.Set();
        };

        Assert.True(registry.StartCalibration(voiceId));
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

        using var switcher = new ProviderSwitchingSynthesizer(
            config, decision, stFirst,
            (_, _) => new TrackedSynth(44100),
            gpuUnavailable: "none", () => SpeechStateProbe.Idle, _ => { });

        using var registry = regRef = new EngineRegistry(
            switcher,
            config.PiperVoices,
            _ => { var s = new TrackedSynth(22050); builtPiper.Add(s); return s; },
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
            supertonicSwitcher: switcher);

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
    public void EngineRegistry_off_gate_external_unload_aborts_when_Supertonic_or_Phonikud_is_pinned_concurrently()
    {
        long nowMs = 0;
        InstallPiperVoice("he_IL-shaul-phonikud", phonikud: true);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        var decision = new ExecutionDecision(2, "cpu", "test", FromProfile: false);
        var stFirst = new TrackedSynth(44100);
        EngineRegistry? regRef = null;
        EngineRegistry.EngineLease? pinnedDuringUnload = null;
        bool pinSupertonicInBuild = false;

        using var switcher = new ProviderSwitchingSynthesizer(
            config, decision, stFirst,
            (_, _) =>
            {
                if (pinSupertonicInBuild)
                {
                    pinSupertonicInBuild = false;
                    // Another caller pins Supertonic while off-gate TryUnloadWhenIdle is running!
                    pinnedDuringUnload = regRef!.PinVoice("supertonic:M1");
                }
                return new TrackedSynth(44100);
            },
            gpuUnavailable: "none", () => SpeechStateProbe.Idle, _ => { });

        bool phonikudLoaded = true;
        int phonikudUnloads = 0;

        using var registry = regRef = new EngineRegistry(
            switcher,
            config.PiperVoices,
            _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { },
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            supertonicSwitcher: switcher,
            isPhonikudResident: () => phonikudLoaded,
            tryUnloadPhonikud: () =>
            {
                phonikudUnloads++;
                phonikudLoaded = false;
                return true;
            });

        // Warm Supertonic at t=0.
        registry.Synthesize("hi", new SupertonicOptions("M1", "en"));
        Assert.True(switcher.IsSessionLoaded);

        // Advance past idle timeout; during off-gate Supertonic unload, a caller pins Supertonic.
        nowMs = 400_000;
        pinSupertonicInBuild = true;
        int unloaded = registry.SweepIdleNow();

        try
        {
            Assert.NotNull(pinnedDuringUnload);
            Assert.True(switcher.IsSessionLoaded,
                "Off-gate TryUnloadExternal unloaded Supertonic even though it was concurrently pinned!");
            Assert.False(stFirst.Disposed,
                "Pinned Supertonic synthesizer was disposed by a stale off-gate unload!");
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
            using var reg = new EngineRegistry(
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
                // Stay on Supertonic as _currentEngine while Piper slot is resident via PinVoice.
                using (var pLease = reg.PinVoice("piper:en_US-lessac-medium"))
                {
                    Assert.NotNull(pLease);
                }
                Assert.Equal("supertonic", reg.Engine);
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
        using var registry = new EngineRegistry(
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

        using (reg1 = new EngineRegistry(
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

        using (reg2 = new EngineRegistry(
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

        using var registry = new EngineRegistry(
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

        using var registry = new EngineRegistry(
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
    public async Task ProviderSwitchingSynthesizer_SynthesizeStreamAsync_falls_back_to_CPU_on_GPU_failure()
    {
        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        var gpuDecision = new ExecutionDecision(2, ExecutionProviders.Cuda, "gpu", FromProfile: false);
        var builtProviders = new List<string>();

        using var switcher = new ProviderSwitchingSynthesizer(
            config,
            gpuDecision,
            new FailingGpuStreamSynth(failFirstBlock: true),
            (_, prov) =>
            {
                builtProviders.Add(prov);
                return new FailingGpuStreamSynth(failFirstBlock: false);
            },
            gpuUnavailable: null,
            () => SpeechStateProbe.Idle,
            _ => { });

        var blocks = new List<StreamingAudioBlock>();
        await foreach (var b in switcher.SynthesizeStreamAsync("hello", new PhononOptions("en_default")))
            blocks.Add(b);

        Assert.Single(blocks);
        Assert.Equal([10, 20, 30, 40], blocks[0].Pcm);
        Assert.Contains(ExecutionProviders.Cpu, builtProviders);
        Assert.Equal(ExecutionProviders.Cpu, switcher.Decision.Provider);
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
        var decision = new ExecutionDecision(2, "cpu", "test", FromProfile: false);
        using var switcher = new ProviderSwitchingSynthesizer(
            config, decision, new TrackedSynth(44100),
            (_, _) =>
            {
                // Supertonic unloads first; concurrently pin Phonikud BEFORE Phonikud's guarded unload runs!
                pinnedPhonikud ??= regRef!.PinVoice("piper:he_IL-shaul-phonikud");
                return new TrackedSynth(44100);
            },
            gpuUnavailable: "none", () => SpeechStateProbe.Idle, _ => { });

        using var registry = regRef = new EngineRegistry(
            switcher,
            config.PiperVoices,
            _ => new TrackedSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { },
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            supertonicSwitcher: switcher,
            isPhonikudResident: () => phonikudLoaded,
            tryUnloadPhonikudGuarded: canUnload =>
            {
                if (canUnload is not null && !canUnload()) return false;
                phonikudUnloads++;
                phonikudLoaded = false;
                return true;
            });

        // Warm Supertonic; Phonikud is already marked resident with no Piper slot yet.
        registry.Synthesize("hi", new SupertonicOptions("M1", "en"));
        Assert.True(switcher.IsSessionLoaded);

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

        using var registry = new EngineRegistry(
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
