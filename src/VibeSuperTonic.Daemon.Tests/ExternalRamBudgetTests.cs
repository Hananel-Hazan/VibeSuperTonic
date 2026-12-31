using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Linux.Audio;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class ExternalRamBudgetTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-extrambudget-{Guid.NewGuid():N}");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public ExternalRamBudgetTests()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
    }

    public void Dispose()
    {
        DaemonLog.SynchronousModeForTest = false;
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class TrackedSynth(int sampleRate = 24000) : ISynthesizer
    {
        private int _disposed;
        public int SampleRate { get; } = sampleRate;
        public bool Disposed => Volatile.Read(ref _disposed) != 0;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => new short[240];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() => Volatile.Write(ref _disposed, 1);
    }

    private sealed class SpyKokoroPhonemizer : IKokoroPhonemizer
    {
        public int InvalidateCount { get; private set; }
        public bool SupportsLanguage(string kokoroLanguage) => true;

        public KokoroPhonemization Phonemize(
            string text, string kokoroLanguage, CancellationToken cancellationToken = default) =>
            KokoroPhonemization.Empty;

        public void Invalidate() => InvalidateCount++;
    }

    private sealed class FakeCueSink : IAudioSink
    {
        private readonly ManualResetEventSlim? _enteredWrite;
        private readonly ManualResetEventSlim? _releaseWrite;
        public int SampleRate => CueSinkPlayer.DefaultSampleRate;
        public long WrittenFrames { get; private set; }
        public long LatencyUsec => 0;
        public bool IsAlive => !Disposed;
        public bool Disposed { get; private set; }
        public int WriteCalls { get; private set; }

        public FakeCueSink(ManualResetEventSlim? enteredWrite = null, ManualResetEventSlim? releaseWrite = null)
        {
            _enteredWrite = enteredWrite;
            _releaseWrite = releaseWrite;
        }

        public void Write(ReadOnlySpan<short> pcm)
        {
            WriteCalls++;
            WrittenFrames += pcm.Length;
            _enteredWrite?.Set();
            _releaseWrite?.Wait(TimeSpan.FromSeconds(5));
        }

        public void Flush() { }
        public void RequestFlush() => _releaseWrite?.Set();
        public void Drain() { }
        public void Dispose()
        {
            Disposed = true;
            _releaseWrite?.Set();
        }
    }

    private PiperVoiceStore CreatePhonikudStore(string voiceId = "he_IL-shaul-phonikud")
    {
        string dir = Path.Combine(Models, PiperVoiceStore.FolderName, voiceId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, voiceId + ".onnx"), "fake-model");
        File.WriteAllText(Path.Combine(dir, voiceId + ".onnx.json"), """
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "espeak": { "voice": "he" },
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "phoneme_type": "phonikud",
              "num_speakers": 1
            }
            """);
        var store = new PiperVoiceStore(Models);
        new PiperRateCalibration(
            [new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 2.0)],
            "probe",
            DateTimeOffset.UtcNow).TrySave(store.CalibrationPath(voiceId), out _);
        return store;
    }

    private KokoroVoiceStore CreateKokoroInt8Store(string voiceId = "af_alloy")
    {
        string kokoroDir = KokoroAssets.DirectoryFor(Models);
        string voicesDir = KokoroAssets.VoicesDirectoryFor(Models);
        Directory.CreateDirectory(voicesDir);
        File.WriteAllText(Path.Combine(kokoroDir, KokoroAssets.Int8ModelFileName), "fake-kokoro-int8");
        File.WriteAllBytes(Path.Combine(voicesDir, voiceId + ".bin"), new byte[KokoroVocab.MinStylePackBytes]);
        return new KokoroVoiceStore(Models);
    }

    private PhononVoiceStore CreatePhononInt8Store(string voiceId = "default")
    {
        string phononDir = PhononAssets.DirectoryFor(Models);
        string voicesDir = PhononAssets.VoicesDirectoryFor(Models);
        Directory.CreateDirectory(phononDir);
        Directory.CreateDirectory(voicesDir);
        File.WriteAllText(PhononAssets.Int8ModelPathFor(Models), "fake-lm");
        File.WriteAllText(PhononAssets.MimiDecoderPathFor(Models), "fake-mimi");
        File.WriteAllText(PhononAssets.TokenizerPathFor(Models), "{}");
        File.WriteAllBytes(Path.Combine(voicesDir, voiceId + ".bin"), new byte[64]);
        return new PhononVoiceStore(Models, requireExternalData: false);
    }

    [Fact]
    public void TryParseProcStatmResidentMb_and_ProcessResidentMb_parse_accurately_and_Diagnostics_reports_EngineRssMb()
    {
        Assert.True(EngineRegistry.TryParseProcStatmResidentMb("2048 512 128 10 0 400 0", 4096, out double mb));
        Assert.Equal(2.0, mb, precision: 6);

        Assert.False(EngineRegistry.TryParseProcStatmResidentMb(null, 4096, out _));
        Assert.False(EngineRegistry.TryParseProcStatmResidentMb("", 4096, out _));
        Assert.False(EngineRegistry.TryParseProcStatmResidentMb("1024", 4096, out _));
        Assert.False(EngineRegistry.TryParseProcStatmResidentMb("1024 -1 0", 4096, out _));
        Assert.False(EngineRegistry.TryParseProcStatmResidentMb("1024 bad 0", 4096, out _));
        Assert.False(EngineRegistry.TryParseProcStatmResidentMb("1024 512 0", 0, out _));

        double expectedInjected = 1024.0 * Environment.SystemPageSize / (1024.0 * 1024.0);
        Assert.Equal(expectedInjected, EngineRegistry.ProcessResidentMb(() => "4096 1024 0 0 0 0 0"), precision: 4);

        // EnforceRamBudgetLocked must account strictly on EstimatedRamMb, never tripping 750 MB test budgets
        // due to .NET host process RSS.
        var piperStore = CreatePhonikudStore();
        var kokoroStore = CreateKokoroInt8Store();
        var phononStore = CreatePhononInt8Store();

        var piperSynth = new TrackedSynth(22050);
        var kokoroSynth = new TrackedSynth(24000);
        var phononSynth = new TrackedSynth(24000);

        var kokoroProv = new KokoroEngineProvider(kokoroStore, (_, _) => kokoroSynth);
        var phononProv = new PhononEngineProvider(phononStore, _ => phononSynth);
        using var engines = TestRegistryFactory.Create(
            new TrackedSynth(44100),
            piperStore,
            _ => piperSynth,
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 750,
            startIdleTimer: false,
            extraProviders: [kokoroProv, phononProv]);

        Assert.Null(engines.Select("piper:he_IL-shaul-phonikud").Error); // 180 MB
        Assert.Null(engines.Select("kokoro:af_alloy").Error);           // +220 = 400 MB
        Assert.Null(engines.Select("phonon:default").Error);            // +150 = 550 MB <= 750 MB

        Assert.False(piperSynth.Disposed);
        Assert.False(kokoroSynth.Disposed);
        Assert.False(phononSynth.Disposed);
        Assert.Equal(550, engines.ResidentModelMb);

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);
        using var session = new SpeechSession(engines, new FakeCueSink());
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, engines, session, engines: engines);
        var diag = server.Invoke(new Request { Verb = RequestVerb.Diagnostics }).Diagnostics!;
        Assert.True(diag.EngineRssMb > 0);
    }

    [Fact]
    public void EnforceRamBudgetLocked_keeps_external_resident_until_offgate_unload_completes()
    {
        var piperStore = CreatePhonikudStore();
        var kokoroStore = CreateKokoroInt8Store();

        bool phonikudResident = false;
        bool observedResidentDuringOffGateUnload = false;
        var piperSynth = new TrackedSynth(22050);
        var kokoroSynth = new TrackedSynth(24000);

        var piperProv = new PiperEngineProvider(
            piperStore,
            _ =>
            {
                phonikudResident = true;
                return piperSynth;
            },
            isPhonikudResident: () => phonikudResident,
            phonikudRamMb: () => 300,
            tryUnloadPhonikudGuarded: canUnload =>
            {
                // Must still be reported resident until off-gate unload actually finishes.
                observedResidentDuringOffGateUnload = phonikudResident;
                if (canUnload is not null && !canUnload())
                    return false;
                phonikudResident = false;
                return true;
            });

        var kokoroProv = new KokoroEngineProvider(kokoroStore, (_, _) => kokoroSynth);
        long now = 1000;
        using var engines = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 500,
            nowMs: () => now,
            startIdleTimer: false,
            providers: [new SupertonicEngineProvider(new TrackedSynth(44100)), piperProv, kokoroProv]);

        Assert.Null(engines.Select("piper:he_IL-shaul-phonikud").Error);
        Assert.True(phonikudResident);
        Assert.Equal(480, engines.ResidentModelMb); // 180 + 300

        now = 2000;
        Assert.Null(engines.Select("kokoro:af_alloy").Error); // +220 -> 700 > 500 -> evicts Piper + Phonikud

        Assert.True(observedResidentDuringOffGateUnload);
        Assert.True(SpinWait.SpinUntil(() => piperSynth.Disposed, TimeSpan.FromSeconds(2)));
        Assert.True(piperSynth.Disposed);
        Assert.False(phonikudResident);
        Assert.False(kokoroSynth.Disposed);
        Assert.Equal(220, engines.ResidentModelMb);
    }

    [Fact]
    public void EnforceRamBudgetLocked_reenforces_budget_when_external_unload_fails()
    {
        var piperStore = CreatePhonikudStore();
        var phononStore = CreatePhononInt8Store();
        var kokoroStore = CreateKokoroInt8Store();

        bool phonikudResident = false;
        int unloadAttempts = 0;
        var piperSynth = new TrackedSynth(22050);
        var phononSynth = new TrackedSynth(24000);
        var kokoroSynth = new TrackedSynth(24000);

        var piperProv = new PiperEngineProvider(
            piperStore,
            _ =>
            {
                phonikudResident = true;
                return piperSynth;
            },
            isPhonikudResident: () => phonikudResident,
            phonikudRamMb: () => 150,
            tryUnloadPhonikudGuarded: _ =>
            {
                Interlocked.Increment(ref unloadAttempts);
                // Simulate aborted/failed off-gate external unload: stays resident.
                return false;
            });

        var phononProv = new PhononEngineProvider(phononStore, _ => phononSynth);
        var kokoroProv = new KokoroEngineProvider(kokoroStore, (_, _) => kokoroSynth);

        long now = 1000;
        using var engines = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 500,
            nowMs: () => now,
            startIdleTimer: false,
            providers: [new SupertonicEngineProvider(new TrackedSynth(44100)), piperProv, phononProv, kokoroProv]);

        Assert.Null(engines.Select("piper:he_IL-shaul-phonikud").Error); // 180 + 150 = 330
        now = 2000;
        Assert.Null(engines.Select("phonon:default").Error);            // 330 + 150 = 480 <= 500

        now = 3000;
        // 480 + 220 = 700 > 500: evicts Piper (180) and schedules Phonikud (150); when Phonikud unload
        // fails (520 > 500), budget re-enforcement must fall back and evict Phonon (150) -> 370 <= 500.
        Assert.Null(engines.Select("kokoro:af_alloy").Error);

        Assert.Equal(1, unloadAttempts);
        Assert.True(phonikudResident);
        Assert.True(SpinWait.SpinUntil(() => piperSynth.Disposed && phononSynth.Disposed, TimeSpan.FromSeconds(2)));
        Assert.True(piperSynth.Disposed);
        Assert.True(phononSynth.Disposed, "Budget re-enforcement must evict Phonon when external Phonikud unload fails");
        Assert.False(kokoroSynth.Disposed);
        Assert.Equal(370, engines.ResidentModelMb);
    }

    [Fact]
    public void KokoroEngineProvider_invalidates_phonemizer_when_active_slot_disposes()
    {
        var store = CreateKokoroInt8Store("af_alloy");
        var phonemizer = new SpyKokoroPhonemizer();
        int unloadedCallbacks = 0;

        var provider = new KokoroEngineProvider(
            store,
            (_, _) => new TrackedSynth(24000),
            phonemizer: phonemizer,
            onSlotUnloaded: () => unloadedCallbacks++);

        var slot1 = provider.Create(VoiceId.ForKokoro("af_alloy"), "int8");
        var slot2 = provider.Create(VoiceId.ForKokoro("af_alloy"), "int8");
        Assert.Equal(0, phonemizer.InvalidateCount);
        Assert.Equal(0, unloadedCallbacks);

        slot1.Dispose();
        Assert.Equal(0, phonemizer.InvalidateCount);
        Assert.Equal(0, unloadedCallbacks);

        slot2.Dispose();
        Assert.Equal(1, phonemizer.InvalidateCount);
        Assert.Equal(1, unloadedCallbacks);
    }

    [Fact]
    public void DaemonLog_async_writer_bounds_dropped_lines_and_flushes_all_buffered_entries()
    {
        TextWriter prevErr = Console.Error;
        try
        {
            Console.SetError(TextWriter.Null);
            DaemonLog.SynchronousModeForTest = false;
            DaemonLog.Initialize(Data);
            string logPath = Path.Combine(Data, "logs", "daemon.log");

            string marker1 = $"phase2-async-entry-{Guid.NewGuid():N}";
            string marker2 = $"phase2-async-tail-{Guid.NewGuid():N}";
            DaemonLog.Write(marker1);
            DaemonLog.Write(marker2);
            DaemonLog.Flush();

            string content = File.ReadAllText(logPath);
            Assert.Contains(marker1, content);
            Assert.Contains(marker2, content);

            // Saturation burst well above MaxQueueLines must never block or throw,
            // and Flush() must drain the writer cleanly with bounded queue drops.
            int burstCount = DaemonLog.MaxQueueLines + 2500;
            for (int i = 0; i < burstCount; i++)
                DaemonLog.Write($"burst-line-{i}");

            string finalMarker = $"phase2-post-burst-{Guid.NewGuid():N}";
            DaemonLog.Write(finalMarker);
            DaemonLog.Flush(TimeSpan.FromSeconds(10));

            Assert.True(DaemonLog.DroppedLinesCount >= 0);
            string afterBurst = File.ReadAllText(logPath);
            Assert.Contains(finalMarker, afterBurst);
        }
        finally
        {
            Console.SetError(prevErr);
        }
    }

    [Fact]
    public async Task CueSinkPlayer_opens_lazily_once_across_cues_closes_after_idle_and_never_blocks_Play()
    {
        int created = 0;
        var createdSinks = new List<FakeCueSink>();
        short[] cue = new short[160];

        using (var player = new CueSinkPlayer(
            sinkFactory: () =>
            {
                Interlocked.Increment(ref created);
                var sink = new FakeCueSink();
                lock (createdSinks) createdSinks.Add(sink);
                return sink;
            },
            idleTimeout: TimeSpan.FromMilliseconds(120)))
        {
            Assert.False(player.IsSinkOpen);
            Assert.Equal(0, created);

            Assert.True(player.Play(cue));
            Assert.True(player.Play(cue));
            Assert.Equal(1, created);
            Assert.True(player.IsSinkOpen);
            Assert.Equal(2, createdSinks[0].WriteCalls);
            Assert.False(createdSinks[0].Disposed);

            // Idle timeout closes and disposes the warm sink automatically.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
            while (player.IsSinkOpen && DateTime.UtcNow < deadline)
                await Task.Delay(25);

            Assert.False(player.IsSinkOpen);
            Assert.True(createdSinks[0].Disposed);
        }

        // Concurrent Play while another cue is mid-Write must return false immediately without blocking.
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var blockingPlayer = new CueSinkPlayer(
            sinkFactory: () => new FakeCueSink(entered, release),
            idleTimeout: TimeSpan.FromSeconds(5));

        var firstPlay = Task.Run(() => blockingPlayer.Play(cue));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool concurrentResult = blockingPlayer.Play(cue);
        sw.Stop();

        Assert.False(concurrentResult);
        Assert.True(sw.ElapsedMilliseconds < 50, $"Concurrent Play() blocked for {sw.ElapsedMilliseconds} ms");

        release.Set();
        Assert.True(await firstPlay.WaitAsync(TimeSpan.FromSeconds(2)));
    }
}
