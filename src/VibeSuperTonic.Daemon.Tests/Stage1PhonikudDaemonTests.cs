using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Onnx.Ort;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Piper;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

public sealed class Stage1PhonikudDaemonTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-stage1-daemon-{Guid.NewGuid():N}");

    public Stage1PhonikudDaemonTests()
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

    private string InstallPhonikudPiperVoice(string id = "he_IL-shaul-phonikud", bool withCalibration = true)
    {
        string dir = Path.Combine(Models, PiperVoiceStore.FolderName, id);
        Directory.CreateDirectory(dir);
        string onnx = Path.Combine(dir, id + ".onnx");
        File.WriteAllText(onnx, "fake-onnx");
        File.WriteAllText(onnx + ".json", """
            {
              "phoneme_type": "phonikud",
              "lang_code": "he-IL",
              "audio": { "sample_rate": 22050 },
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": 0, "^": 1, "$": 2, " ": 3, "a": 14 },
              "num_speakers": 1
            }
            """);
        if (withCalibration)
        {
            var curve = new PiperRateCalibration(
                [new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 1.8)],
                PiperCalibrator.HebrewProbeText,
                DateTimeOffset.UtcNow);
            curve.TrySave(Path.Combine(dir, PiperVoiceStore.CalibrationFileName), out _);
        }
        return onnx;
    }

    private string InstallEspeakPiperVoice(string id = "en_US-lessac-medium")
    {
        string dir = Path.Combine(Models, PiperVoiceStore.FolderName, id);
        Directory.CreateDirectory(dir);
        string onnx = Path.Combine(dir, id + ".onnx");
        File.WriteAllText(onnx, "fake-onnx");
        File.WriteAllText(onnx + ".json", """
            {
              "phoneme_type": "espeak",
              "espeak": { "voice": "en-us" },
              "language": { "code": "en_US" },
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2], "a": [14] },
              "num_speakers": 1
            }
            """);
        var curve = new PiperRateCalibration(
            [new PiperRatePoint(1.0f, 1.0), new PiperRatePoint(0.5f, 1.8)],
            PiperCalibrator.ProbeText,
            DateTimeOffset.UtcNow);
        curve.TrySave(Path.Combine(dir, PiperVoiceStore.CalibrationFileName), out _);
        return onnx;
    }

    private sealed class FakePhonemizer : IPhonemizer
    {
        public List<(string Voice, string Text)> Calls { get; } = [];

        public IReadOnlyList<IReadOnlyList<string>> Phonemize(string voice, string text)
        {
            Calls.Add((voice, text));
            return [];
        }
    }

    private sealed class CalibrationRecordingSynth(int sampleRate = 22050) : ISynthesizer
    {
        public int SampleRate => sampleRate;
        public List<string> SeenTexts { get; } = [];

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
        {
            SeenTexts.Add(text);
            float scale = options is PiperOptions p ? p.LengthScale : 1.0f;
            int samples = Math.Max(100, (int)(sampleRate * 2.0 * scale));
            return new short[samples];
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class StubSupertonic : ISynthesizer
    {
        public int SampleRate => 44100;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            new short[4410];
        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    // ----------------------------- PiperSynthesizer never invokes espeak for Phonikud

    [Fact]
    public void PiperSynthesizer_config_factory_never_invokes_espeak_for_Phonikud_voices()
    {
        string modelPath = InstallPhonikudPiperVoice();
        int espeakFactoryCalls = 0;
        int phonikudFactoryCalls = 0;
        var fakePhonikud = new FakePhonemizer();

        using var synth = new PiperSynthesizer(
            modelPath,
            cfg =>
            {
                if (cfg.IsPhonikud)
                {
                    phonikudFactoryCalls++;
                    return fakePhonikud;
                }
                espeakFactoryCalls++;
                throw new InvalidOperationException("espeak factory must never be called for a Phonikud voice");
            });

        Assert.Equal(0, espeakFactoryCalls);
        Assert.Equal(1, phonikudFactoryCalls);
        Assert.True(synth.Voice.IsPhonikud);
        Assert.Equal(22050, synth.SampleRate);

        // Synthesizing empty/punctuation calls the phonikud phonemizer with Hebrew language tag (not empty espeakVoice).
        synth.Synthesize("שלום", synth.Voice.DefaultOptions("he_IL-shaul-phonikud"));
        var call = Assert.Single(fakePhonikud.Calls);
        Assert.Equal("he-IL", call.Voice);
        Assert.Equal("שלום", call.Text);
    }

    // ----------------------------------------- PhonikudPhonemizer lazy & chunking

    [Fact]
    public void PhonikudPhonemizer_is_lazy_zero_RAM_at_construction_and_splits_long_inputs()
    {
        using var pk = PhonikudPhonemizer.FromModelsRoot(Models);
        Assert.False(pk.IsLoaded);
        Assert.Equal(0, pk.ResidentRamMb);
        Assert.False(pk.TryUnloadWhenIdle());

        // Missing weights give an actionable FileNotFoundException naming the model path.
        var ex = Assert.Throws<FileNotFoundException>(() => pk.AddDiacritics("שלום עולם"));
        Assert.Contains(PhonikudAssets.ModelFileName, ex.Message);

        // Chunking matches phonikud_onnx <= 2046 chars rule.
        string longText = string.Concat(Enumerable.Repeat("שלום עולם.\n", 260));
        var chunks = PhonikudPhonemizer.PrepareChunks(longText);
        Assert.True(chunks.Count >= 2);
        Assert.All(chunks, c => Assert.True(c.Length <= PhonikudPhonemizer.MaxContextLength));
        Assert.Equal(longText, string.Concat(chunks));

        // Unbroken 5000-char string hard-splits cleanly into <= 2046 slices.
        string unbroken = new('א', 5000);
        var hardChunks = PhonikudPhonemizer.PrepareChunks(unbroken);
        Assert.Equal(3, hardChunks.Count);
        Assert.All(hardChunks, c => Assert.True(c.Length <= PhonikudPhonemizer.MaxContextLength));
        Assert.Equal(unbroken, string.Concat(hardChunks));
    }

    // --------------------------- EngineRegistry RAM budget, LRU, idle & SpeechD

    [Fact]
    public void EngineRegistry_tracks_Phonikud_RAM_evicts_under_LRU_and_unloads_on_idle_with_SpeechD_suppression()
    {
        InstallPhonikudPiperVoice("he_IL-shaul-phonikud");
        InstallEspeakPiperVoice("en_US-lessac-medium");

        var store = new PiperVoiceStore(Models);
        long nowMs = 1_000;
        bool phonikudLoaded = false;
        int phonikudUnloadCount = 0;

        using var registry = new EngineRegistry(
            new StubSupertonic(),
            store,
            modelPath =>
            {
                if (modelPath.Contains("shaul", StringComparison.OrdinalIgnoreCase))
                    phonikudLoaded = true;
                return new CalibrationRecordingSynth(22050);
            },
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 900,
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            isPhonikudResident: () => phonikudLoaded,
            tryUnloadPhonikud: () =>
            {
                if (!phonikudLoaded) return false;
                phonikudLoaded = false;
                phonikudUnloadCount++;
                return true;
            },
            phonikudRamMb: () => phonikudLoaded ? 640 : 0);

        // Selecting Phonikud voice loads Piper (180 MB) + Phonikud (640 MB) = 820 MB <= 900 MB.
        int piperMb = EngineCapabilities.Piper.EstimatedRamMb();
        var selHe = registry.Select("piper:he_IL-shaul-phonikud");
        Assert.Null(selHe.Error);
        Assert.True(phonikudLoaded);
        Assert.Equal(piperMb + 640, registry.ResidentModelMb);
        Assert.Contains("phonikud", registry.LoadedEnginesSnapshot);

        // Switching to en_US-lessac-medium adds 180 MB -> 1000 MB > 900 MB budget!
        // LRU evicts he_IL-shaul-phonikud AND unloads Phonikud (reclaiming 820 MB!).
        nowMs += 5_000;
        var selEn = registry.Select("piper:en_US-lessac-medium");
        Assert.Null(selEn.Error);
        Assert.False(phonikudLoaded);
        Assert.Equal(1, phonikudUnloadCount);
        Assert.Equal(piperMb, registry.ResidentModelMb);
        Assert.DoesNotContain("phonikud", registry.LoadedEnginesSnapshot);

        // Reload Phonikud voice, record SpeechD activity, advance 305 s -> SpeechD 10-min suppression keeps it warm!
        nowMs += 5_000;
        Assert.Null(registry.Select("piper:he_IL-shaul-phonikud").Error);
        Assert.True(phonikudLoaded);
        registry.NotifySpeechdActivity();
        nowMs += 305_000;
        Assert.Equal(0, registry.SweepIdleNow());
        Assert.True(phonikudLoaded);

        // After 10-min SpeechD suppression expires -> idle sweep unloads BOTH slot AND Phonikud!
        nowMs += 400_000;
        int unloaded = registry.SweepIdleNow();
        Assert.True(unloaded >= 2);
        Assert.False(phonikudLoaded);
        Assert.Equal(2, phonikudUnloadCount);
        Assert.Equal(0, registry.ResidentModelMb);
    }

    [Fact]
    public void EngineRegistry_reserves_prospective_Phonikud_RAM_before_first_lazy_Synthesize()
    {
        InstallPhonikudPiperVoice("he_IL-shaul-phonikud");
        InstallEspeakPiperVoice("en_US-lessac-medium");

        var store = new PiperVoiceStore(Models);
        long nowMs = 1_000;
        bool phonikudLoaded = false;

        using var registry = new EngineRegistry(
            new StubSupertonic(),
            store,
            _ => new CalibrationRecordingSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 900,
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            isPhonikudResident: () => phonikudLoaded,
            tryUnloadPhonikud: () => { phonikudLoaded = false; return true; },
            phonikudRamMb: () => phonikudLoaded ? 640 : 0);

        // Load English Piper voice first (180 MB).
        Assert.Null(registry.Select("piper:en_US-lessac-medium").Error);
        Assert.Contains("piper:en_us-lessac-medium", registry.LoadedEnginesSnapshot);

        // Now select Phonikud voice while Phonikud ONNX is STILL lazy (not yet loaded!).
        // Total prospective RAM = 180 (en) + 180 (he) + 640 (prospective phonikud) = 1000 > 900 MB,
        // so en_US-lessac-medium MUST be evicted proactively before the first Hebrew Synthesize!
        nowMs += 5_000;
        Assert.Null(registry.Select("piper:he_IL-shaul-phonikud").Error);
        Assert.False(phonikudLoaded);
        Assert.DoesNotContain("piper:en_us-lessac-medium", registry.LoadedEnginesSnapshot);
        Assert.Contains("piper:he_il-shaul-phonikud", registry.LoadedEnginesSnapshot);
    }

    // ----------------------------------------- Hebrew calibration via EngineRegistry

    [Fact]
    public async Task EngineRegistry_calibrates_Phonikud_voice_with_Hebrew_probe_text()
    {
        InstallPhonikudPiperVoice("he_IL-shaul-phonikud", withCalibration: false);
        var store = new PiperVoiceStore(Models);
        var synth = new CalibrationRecordingSynth(22050);

        using var registry = new EngineRegistry(
            new StubSupertonic(),
            store,
            _ => synth,
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false);

        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool started = registry.StartCalibration("he_IL-shaul-phonikud", msg =>
        {
            if (msg.StartsWith("calibrated ", StringComparison.Ordinal))
                done.TrySetResult(msg);
        });

        Assert.True(started);
        string finishedMsg = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("he_IL-shaul-phonikud", finishedMsg);

        Assert.NotEmpty(synth.SeenTexts);
        Assert.All(synth.SeenTexts, t => Assert.Equal(PiperCalibrator.HebrewProbeText, t));

        var saved = store.Calibration("he_IL-shaul-phonikud");
        Assert.NotNull(saved);
        Assert.Equal(PiperCalibrator.HebrewProbeText, saved!.ProbeText);
        Assert.True(saved.Points.Count >= 2);
    }

    // ------------------------------- Mixed Hebrew + English routing via HostConfig

    [Fact]
    public void HostConfig_routes_mixed_Hebrew_and_English_to_Phonikud_and_English_voice()
    {
        InstallPhonikudPiperVoice("he_IL-shaul-phonikud");
        InstallEspeakPiperVoice("en_US-lessac-medium");

        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "SchemaVersion": 10,
              "VoiceId": "piper:en_US-lessac-medium",
              "AutoDetectLanguage": true,
              "LanguageVoices": {
                "he": "piper:he_IL-shaul-phonikud",
                "en": "piper:en_US-lessac-medium"
              }
            }
            """);

        var cfg = new HostConfig(Data, Models);
        cfg.Reload(force: true);

        Assert.Equal("he_IL", cfg.LanguageForVoice("piper:he_IL-shaul-phonikud"));
        Assert.Equal(22050, cfg.SampleRateHint("piper:he_IL-shaul-phonikud"));

        // Even a custom-named Phonikud voice without he_IL- prefix resolves to Hebrew.
        InstallPhonikudPiperVoice("custom_shaul");
        cfg.PiperVoices.Invalidate();
        Assert.Equal("he-IL", cfg.LanguageForVoice("piper:custom_shaul"));

        // Mixed English + Hebrew utterance splits into 2 runs routed to their respective voices.
        var runs = cfg.ResolveScriptRuns(
            "Hello world! שלום עולם!",
            explicitVoice: null,
            explicitLanguage: null,
            rateScale: 1.0,
            out string? notice);

        Assert.Null(notice);
        Assert.Equal(2, runs.Count);
        Assert.Equal("en_US-lessac-medium", runs[0].Plan.Synthesis.VoiceId);
        Assert.Equal("he_IL-shaul-phonikud", runs[1].Plan.Synthesis.VoiceId);
        Assert.Equal("he", runs[1].Language);
    }

    // --------------------- DaemonServer voices RAM/size & optcache purge on remove

    private sealed class NullAudioSink : IAudioSink
    {
        public int SampleRate => 44100;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) { }
        public void Drain() { }
        public void Flush() { }
        public void RequestFlush() { }
        public void Dispose() { }
    }

    [Fact]
    public void DaemonServer_Voices_reports_Phonikud_RAM_and_shared_download_size_and_Remove_purges_phonikud_optcache()
    {
        var catalog = new PiperCatalog
        {
            SharedDependencies = new Dictionary<string, PiperSharedDependency>(StringComparer.OrdinalIgnoreCase)
            {
                [PhonikudAssets.DependencyId] = new()
                {
                    Id = PhonikudAssets.DependencyId,
                    Folder = PhonikudAssets.FolderName,
                    EstimatedRamMb = 640,
                    Licence = new("MIT", "public", "https://example.test"),
                    Files =
                    [
                        new() { Name = PhonikudAssets.ModelFileName, Url = "https://example.test/pk.onnx", Sha256 = new string('a', 64), Bytes = 300_000_000 },
                        new() { Name = PhonikudAssets.TokenizerFileName, Url = "https://example.test/tok.json", Sha256 = new string('b', 64), Bytes = 18_000 },
                    ],
                },
            },
            Voices =
            [
                new()
                {
                    Id = "he_IL-shaul-phonikud",
                    Name = "shaul",
                    Quality = "phonikud",
                    PhonemeType = "phonikud",
                    EspeakVoice = "",
                    SharedDependencies = [PhonikudAssets.DependencyId],
                    Language = new("he_IL", "Hebrew", "עברית", "Israel"),
                    SampleRate = 22050,
                    Licence = new("CC BY-NC 4.0", "nc", "https://example.test"),
                    Files =
                    [
                        new() { Name = "he_IL-shaul-phonikud.onnx", Url = "https://example.test/s.onnx", Sha256 = new string('c', 64), Bytes = 60_000_000 },
                        new() { Name = "he_IL-shaul-phonikud.onnx.json", Url = "https://example.test/s.json", Sha256 = new string('d', 64), Bytes = 3_000 },
                    ],
                },
            ],
        };

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        bool phonikudLoaded = true;
        int phonikudUnloads = 0;
        using var engines = new EngineRegistry(
            new StubSupertonic(),
            config.PiperVoices,
            _ => new CalibrationRecordingSynth(22050),
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            isPhonikudResident: () => phonikudLoaded,
            tryUnloadPhonikud: () => { phonikudLoaded = false; phonikudUnloads++; return true; },
            phonikudRamMb: () => phonikudLoaded ? 640 : 0);
        using var session = new SpeechSession(engines, new NullAudioSink());
        using var server = new DaemonServer(new DaemonOptions(Version: "test"), config, engines, session, engines: engines);
        server.SetCatalogForTest(catalog);

        // Before install: available entry includes shared Phonikud bytes (~360 MB) and Piper+Phonikud RAM (820 MB).
        int expectedRamMb = EngineCapabilities.Piper.EstimatedRamMb() + 640;
        var availReply = server.Invoke(new Request { Verb = RequestVerb.Voices });
        Assert.True(availReply.Ok);
        var availShaul = Assert.Single(availReply.Voices!.Available, v => v.Id == "piper:he_IL-shaul-phonikud");
        Assert.Equal(expectedRamMb, availShaul.EstimatedRamMb);
        Assert.Equal(360_021_000, availShaul.Bytes);

        // Install voice + fake optcache entries for both piper voice and phonikud.
        InstallPhonikudPiperVoice("he_IL-shaul-phonikud");
        Directory.CreateDirectory(PhonikudAssets.DirectoryFor(Models));
        File.WriteAllText(PhonikudAssets.ModelPathFor(Models), "pk");
        File.WriteAllText(PhonikudAssets.TokenizerPathFor(Models), "{}");
        string optCache = OptCacheManager.CacheDirectoryFor(Models);
        Directory.CreateDirectory(optCache);
        string piperCache = Path.Combine(optCache, "piper-he_IL-shaul-phonikud__model.optimized-x64-0123456789abcdef.onnx");
        string pkCache = Path.Combine(optCache, "phonikud__phonikud-1.0.int8.optimized-x64-0123456789abcdef.onnx");
        File.WriteAllText(piperCache, "cache1");
        File.WriteAllText(pkCache, "cache2");

        config.PiperVoices.Invalidate();
        var instReply = server.Invoke(new Request { Verb = RequestVerb.Voices });
        var instShaul = Assert.Single(instReply.Voices!.Installed, v => v.Id == "piper:he_IL-shaul-phonikud");
        Assert.Equal(expectedRamMb, instShaul.EstimatedRamMb);

        // Removing the last Phonikud voice removes models/phonikud/, unloads Phonikud, and purges BOTH optcache owners!
        var rmReply = server.Invoke(new Request { Verb = RequestVerb.VoiceRemove, Voice = "piper:he_IL-shaul-phonikud", Force = true });
        Assert.True(rmReply.Ok, rmReply.Error);
        Assert.False(File.Exists(piperCache));
        Assert.False(File.Exists(pkCache));
        Assert.False(Directory.Exists(PhonikudAssets.DirectoryFor(Models)));
        Assert.False(phonikudLoaded);
        Assert.Equal(1, phonikudUnloads);
    }
}
