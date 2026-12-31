using System.Runtime.InteropServices;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Daemon;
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
        public string PhonemeType => PiperVoiceConfig.PhonikudPhonemeType;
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
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 900,
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(new StubSupertonic()),
                new PiperEngineProvider(
                    store,
                    modelPath =>
                    {
                        if (modelPath.Contains("shaul", StringComparison.OrdinalIgnoreCase))
                            phonikudLoaded = true;
                        return new CalibrationRecordingSynth(22050);
                    },
                    isPhonikudResident: () => phonikudLoaded,
                    tryUnloadPhonikud: () =>
                    {
                        if (!phonikudLoaded) return false;
                        phonikudLoaded = false;
                        phonikudUnloadCount++;
                        return true;
                    },
                    phonikudRamMb: () => phonikudLoaded ? 640 : 0),
            ]);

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
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 900,
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(new StubSupertonic()),
                new PiperEngineProvider(
                    store,
                    _ => new CalibrationRecordingSynth(22050),
                    isPhonikudResident: () => phonikudLoaded,
                    tryUnloadPhonikud: () => { phonikudLoaded = false; return true; },
                    phonikudRamMb: () => phonikudLoaded ? 640 : 0),
            ]);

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

        var (registry, piper) = TestRegistryFactory.CreateWithPiper(
            new StubSupertonic(),
            store,
            _ => synth,
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false);
        using var _ = registry;

        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool started = piper.Calibration.StartCalibration("he_IL-shaul-phonikud", msg =>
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
            () => SpeechStateProbe.Idle,
            _ => { },
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(new StubSupertonic()),
                new PiperEngineProvider(
                    config.PiperVoices,
                    _ => new CalibrationRecordingSynth(22050),
                    isPhonikudResident: () => phonikudLoaded,
                    tryUnloadPhonikud: () => { phonikudLoaded = false; phonikudUnloads++; return true; },
                    phonikudRamMb: () => phonikudLoaded ? 640 : 0),
            ]);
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

    // ----------------------------------------- Stage 1 deep review regression tests

    private const string SyntheticPhonikudTokenizerJson = """
    {
      "normalizer": {
        "type": "Sequence",
        "normalizers": [
          { "type": "NFKC" },
          { "type": "Lowercase" },
          { "type": "StripAccents" },
          { "type": "Replace", "pattern": { "String": "<foreign>" }, "content": "[UNK]" },
          { "type": "Replace", "pattern": { "Regex": "[^\u0590-\u05ff\u0000-\u007f]+" }, "content": "[UNK]" }
        ]
      },
      "pre_tokenizer": {
        "type": "Split",
        "pattern": { "Regex": "(\\[UNK\\]|[\\s\\S])" },
        "behavior": "Removed",
        "invert": true
      },
      "added_tokens": [
        { "id": 0, "content": "[UNK]", "special": true },
        { "id": 1, "content": "[CLS]", "special": true },
        { "id": 2, "content": "[SEP]", "special": true },
        { "id": 3, "content": "[PAD]", "special": true }
      ],
      "model": {
        "type": "WordPiece",
        "unk_token": "[UNK]",
        "continuing_subword_prefix": "##",
        "max_input_chars_per_word": 100,
        "vocab": {
          "[UNK]": 0, "[CLS]": 1, "[SEP]": 2, "[PAD]": 3,
          " ": 10, "!": 11, "f": 12, "i": 13, "a": 14,
          "א": 20, "ב": 21, "ש": 22, "ל": 23, "ו": 24, "ם": 25
        }
      }
    }
    """;

    private (string ModelPath, string TokenizerPath) WriteSyntheticPhonikudAssets()
    {
        string pkDir = PhonikudAssets.DirectoryFor(Models);
        Directory.CreateDirectory(pkDir);
        string modelPath = PhonikudAssets.ModelPathFor(Models);
        string tokPath = PhonikudAssets.TokenizerPathFor(Models);
        File.WriteAllBytes(modelPath, SyntheticPhonikudOnnx.Build(maxSeqLen: 2048));
        File.WriteAllText(tokPath, SyntheticPhonikudTokenizerJson, Encoding.UTF8);
        return (modelPath, tokPath);
    }

    [Fact]
    public void PhonikudPhonemizer_PrepareChunks_never_splits_surrogate_pairs_or_combining_clusters()
    {
        // Surrogate pair ("😀" = 2 UTF-16 code units) straddling index 2045..2046.
        string surrogateEdge = new string('א', PhonikudPhonemizer.MaxContextLength - 1) + "😀" + "ב";
        var chunks = PhonikudPhonemizer.PrepareChunks(surrogateEdge);
        Assert.Equal(surrogateEdge, string.Concat(chunks));
        Assert.All(chunks, c =>
        {
            Assert.True(c.Length <= PhonikudPhonemizer.MaxContextLength);
            Assert.False(char.IsHighSurrogate(c[^1]), "Chunk must not end on an unpaired high surrogate.");
            Assert.False(char.IsLowSurrogate(c[0]), "Chunk must not start on an unpaired low surrogate.");
        });

        // Base letter + combining niqqud straddling index 2045..2047.
        string niqqudEdge = new string('א', PhonikudPhonemizer.MaxContextLength - 1) + "ש\u05B8\u05BC" + "ב";
        var nChunks = PhonikudPhonemizer.PrepareChunks(niqqudEdge);
        Assert.Equal(niqqudEdge, string.Concat(nChunks));
        Assert.All(nChunks, c =>
        {
            Assert.True(c.Length <= PhonikudPhonemizer.MaxContextLength);
            Assert.NotEqual(
                System.Globalization.UnicodeCategory.NonSpacingMark,
                System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c[0]));
        });
    }

    [Fact]
    public void PhonikudPhonemizer_synthetic_ONNX_does_not_duplicate_skipped_marks_before_multichar_tokens()
    {
        var (modelPath, tokPath) = WriteSyntheticPhonikudAssets();
        using var pk = new PhonikudPhonemizer(modelPath, tokPath, ExecutionProviders.Cpu, intraOpThreads: 1);

        // '\u0301' (combining acute) is stripped by StripAccents (creating a tok.Start > prevIndex gap),
        // immediately followed by a multi-UTF-16-code-unit token ("😀" or "<foreign>").
        string emojiResult = pk.AddDiacritics("א\u0301😀ב");
        Assert.Equal(1, emojiResult.Count(c => c == '\u0301'));
        Assert.Equal("א\u05B8\u0301😀ב\u05B8", emojiResult);

        string foreignResult = pk.AddDiacritics("א\u0301<foreign>ב");
        Assert.Equal(1, foreignResult.Count(c => c == '\u0301'));
        Assert.Equal("א\u05B8\u0301<foreign>ב\u05B8", foreignResult);
    }

    [Fact]
    public void PhonikudPhonemizer_synthetic_ONNX_subchunks_when_NFKC_expansion_exceeds_2048_tokens()
    {
        var (modelPath, tokPath) = WriteSyntheticPhonikudAssets();
        using var pk = new PhonikudPhonemizer(modelPath, tokPath, ExecutionProviders.Cpu, intraOpThreads: 1);

        // 1500 'ﬁ' chars (<= 2046 UTF-16 chars) expand under NFKC to 3000 chars -> 3002 tokens (> 2048 BERT limit!).
        string ligatures = new string('\uFB01', 1500) + "שלום";
        string result = pk.AddDiacritics(ligatures);
        Assert.StartsWith(new string('\uFB01', 1500), result);
        Assert.Contains("ש\u05C1\u05B8", result);
    }

    [Fact]
    public async Task PhonikudPhonemizer_concurrent_AddDiacritics_TryUnloadWhenIdle_and_Dispose_stress()
    {
        var (modelPath, tokPath) = WriteSyntheticPhonikudAssets();
        var pk = new PhonikudPhonemizer(modelPath, tokPath, ExecutionProviders.Cpu, intraOpThreads: 1)
        {
            DrainTimeout = TimeSpan.FromSeconds(5),
        };

        try
        {
            using var stopRace = new CancellationTokenSource();
            var unloader = Task.Run(() =>
            {
                while (!stopRace.IsCancellationRequested)
                {
                    pk.TryUnloadWhenIdle();
                    Thread.SpinWait(50);
                }
            });

            var workers = Enumerable.Range(0, 6).Select(workerId => Task.Run(() =>
            {
                for (int i = 0; i < 20; i++)
                {
                    string outText = pk.AddDiacritics("שלום");
                    Assert.Equal("ש\u05C1\u05B8ל\u05B8ו\u05B8ם\u05B8", outText);
                }
            })).ToArray();

            await Task.WhenAll(workers);
            stopRace.Cancel();
            await unloader;

            // Idle unload must succeed cleanly after workers finish.
            if (pk.IsLoaded)
                Assert.True(pk.TryUnloadWhenIdle());
            Assert.False(pk.IsLoaded);
            Assert.Equal(0, pk.ResidentRamMb);

            // Reload once, then race in-flight inference against Dispose().
            var entered = new ManualResetEventSlim(false);
            var releaseRun = new ManualResetEventSlim(false);
            pk.BeforeRunForTest = () =>
            {
                entered.Set();
                releaseRun.Wait(TimeSpan.FromSeconds(5));
            };

            var inflight = Task.Run(() => pk.AddDiacritics("אב"));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

            int disposalsBefore = pk.NativeDisposals;
            var disposeTask = Task.Run(() => pk.Dispose());
            await Task.Delay(50);
            Assert.Equal(disposalsBefore, pk.NativeDisposals);

            releaseRun.Set();
            Assert.Equal("א\u05B8ב\u05B8", await inflight);
            await disposeTask;

            Assert.True(pk.NativeDisposals > disposalsBefore);
            Assert.Throws<ObjectDisposedException>(() => pk.AddDiacritics("אב"));
        }
        finally
        {
            pk.Dispose();
        }
    }

    [Fact]
    public void PiperSynthesizer_refuses_PhonikudPhonemizer_for_espeak_voice()
    {
        var (pkModel, pkTok) = WriteSyntheticPhonikudAssets();
        string espeakModel = InstallEspeakPiperVoice("en_US-lessac-medium");
        using var pk = new PhonikudPhonemizer(pkModel, pkTok);

        var ex = Assert.Throws<InvalidOperationException>(() => new PiperSynthesizer(espeakModel, pk));
        Assert.Contains("Phonikud", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EngineRegistry_StartCalibration_pins_Phonikud_and_VoiceRemove_unloads_retired_Phonikud_on_release()
    {
        InstallPhonikudPiperVoice("he_IL-shaul-phonikud", withCalibration: false);
        InstallEspeakPiperVoice("en_US-lessac-medium");
        var store = new PiperVoiceStore(Models);

        long nowMs = 1_000;
        bool phonikudLoaded = false;
        int phonikudUnloads = 0;
        var enteredCal = new ManualResetEventSlim(false);
        var releaseCal = new ManualResetEventSlim(false);

        var blockingSynth = new BlockingCalibrationSynth(22050, () =>
        {
            Volatile.Write(ref phonikudLoaded, true);
            enteredCal.Set();
            releaseCal.Wait(TimeSpan.FromSeconds(5));
        });

        var piper = new PiperEngineProvider(
            store,
            modelPath => modelPath.Contains("shaul", StringComparison.OrdinalIgnoreCase)
                ? blockingSynth
                : new CalibrationRecordingSynth(22050),
            isPhonikudResident: () => Volatile.Read(ref phonikudLoaded),
            tryUnloadPhonikud: () =>
            {
                if (!Volatile.Read(ref phonikudLoaded)) return false;
                Volatile.Write(ref phonikudLoaded, false);
                Interlocked.Increment(ref phonikudUnloads);
                return true;
            },
            phonikudRamMb: () => Volatile.Read(ref phonikudLoaded) ? 640 : 0);

        using var registry = new EngineRegistry(
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 900,
            idleUnloadSeconds: () => 300,
            nowMs: () => nowMs,
            startIdleTimer: false,
            providers:
            [
                new SupertonicEngineProvider(new StubSupertonic()),
                piper,
            ]);

        Assert.True(registry.NotifyVoiceInstalled(VoiceEngine.Piper, "he_IL-shaul-phonikud"));
        Assert.True(enteredCal.Wait(TimeSpan.FromSeconds(5)));

        // Advance well past IdleUnloadSeconds while calibration is in-flight -> MUST NOT unload Phonikud!
        nowMs += 600_000;
        registry.SweepIdleNow();
        Assert.True(Volatile.Read(ref phonikudLoaded), "SweepIdleNow must not unload Phonikud during active StartCalibration!");
        Assert.Equal(0, Volatile.Read(ref phonikudUnloads));

        // Selecting another voice exceeding RAM budget while calibration holds Phonikud -> MUST NOT unload Phonikud!
        Assert.Null(registry.Select("piper:en_US-lessac-medium").Error);
        Assert.True(Volatile.Read(ref phonikudLoaded), "LRU eviction must not unload Phonikud during active StartCalibration!");

        // Now simulate VoiceRemove cancelling calibration + calling UnloadVoice while calibration still unwinding.
        registry.NotifyBeforeVoiceRemove(VoiceEngine.Piper, "he_IL-shaul-phonikud");
        registry.UnloadVoice("piper:he_IL-shaul-phonikud");
        // Still pinned until calibration exits:
        Assert.True(Volatile.Read(ref phonikudLoaded));

        // Let calibration unwind -> retired Phonikud MUST unload automatically once the last pin releases!
        releaseCal.Set();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref phonikudLoaded) && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.False(Volatile.Read(ref phonikudLoaded), "Retired Phonikud must unload once cancelled calibration releases its pin!");
        Assert.Equal(1, Volatile.Read(ref phonikudUnloads));
    }

    [Fact]
    public void HostConfig_LanguageForVoice_resolves_custom_hyphenated_Phonikud_voice_name()
    {
        InstallPhonikudPiperVoice("shaul-phonikud");
        var cfg = new HostConfig(Data, Models);
        cfg.Reload(force: true);
        Assert.Equal("he-IL", cfg.LanguageForVoice("piper:shaul-phonikud"));
    }

    private sealed class BlockingCalibrationSynth(int sampleRate, Action onFirstSynthesize) : ISynthesizer
    {
        private int _called;
        public int SampleRate => sampleRate;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _called, 1) == 0)
                onFirstSynthesize();
            cancellationToken.ThrowIfCancellationRequested();
            float scale = options is PiperOptions p ? p.LengthScale : 1.0f;
            return new short[Math.Max(100, (int)(sampleRate * 2.0 * scale))];
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    /// <summary>
    /// Minimal valid ONNX IR v8 / opset 13 protobuf graph matching Phonikud's exact
    /// input/output contract (<c>input_ids</c>, <c>attention_mask</c>, <c>token_type_ids</c> ->
    /// <c>nikud_logits [1,S,29]</c>, <c>shin_logits [1,S,2]</c>, <c>additional_logits [1,S,3]</c>)
    /// AND enforcing <c>S &lt;= maxSeqLen</c> via a real <c>Range</c> + <c>Gather</c> over a
    /// <c>[maxSeqLen]</c> position table (just like BERT's position embedding table).
    /// Always predicts Kamatz (class 11) and Shin (class 0) with no extra flags.
    /// </summary>
    private static class SyntheticPhonikudOnnx
    {
        private const int TensorFloat = 1;
        private const int TensorInt64 = 7;

        public static byte[] Build(int maxSeqLen = 2048)
        {
            var nikudBias = new float[29];
            nikudBias[11] = 5.0f; // Kamatz (\u05B8)
            float[] shinBias = [1.0f, 0.0f]; // Shin (\u05C1)
            float[] addBias = [-1.0f, -1.0f, -1.0f];
            var posTable = new float[maxSeqLen]; // all zeros

            byte[][] initializers =
            [
                Int64Tensor("idx_one", [], [1]),
                Int64Tensor("zero_scalar", [], [0]),
                Int64Tensor("one_scalar", [], [1]),
                Int64Tensor("axes_0_2", [2], [0, 2]),
                FloatTensor("pos_table", [maxSeqLen], posTable),
                FloatTensor("nikud_bias", [1, 1, 29], nikudBias),
                FloatTensor("shin_bias", [1, 1, 2], shinBias),
                FloatTensor("add_bias", [1, 1, 3], addBias),
            ];

            byte[][] nodes =
            [
                Node("Shape", ["input_ids"], ["shp"], "n_shape"),
                Node("Gather", ["shp", "idx_one"], ["seq_len"], "n_seq"),
                Node("Range", ["zero_scalar", "seq_len", "one_scalar"], ["pos_ids"], "n_range"),
                Node("Gather", ["pos_table", "pos_ids"], ["pos_zero"], "n_pos_gather"),
                Node("Unsqueeze", ["pos_zero", "axes_0_2"], ["pos_3d"], "n_unsq"),
                Node("Add", ["pos_3d", "nikud_bias"], ["nikud_logits"], "n_nikud"),
                Node("Add", ["pos_3d", "shin_bias"], ["shin_logits"], "n_shin"),
                Node("Add", ["pos_3d", "add_bias"], ["additional_logits"], "n_add"),
            ];

            byte[][] inputs =
            [
                ValueInfo("input_ids", TensorInt64, [DimVal(1), DimParam("S")]),
                ValueInfo("attention_mask", TensorInt64, [DimVal(1), DimParam("S")]),
                ValueInfo("token_type_ids", TensorInt64, [DimVal(1), DimParam("S")]),
            ];

            byte[][] outputs =
            [
                ValueInfo("nikud_logits", TensorFloat, [DimVal(1), DimParam("S"), DimVal(29)]),
                ValueInfo("shin_logits", TensorFloat, [DimVal(1), DimParam("S"), DimVal(2)]),
                ValueInfo("additional_logits", TensorFloat, [DimVal(1), DimParam("S"), DimVal(3)]),
            ];

            var graphParts = new List<byte[]>();
            foreach (var n in nodes) graphParts.Add(Bytes(1, n));
            graphParts.Add(Str(2, "synthetic_phonikud"));
            foreach (var init in initializers) graphParts.Add(Bytes(5, init));
            foreach (var inp in inputs) graphParts.Add(Bytes(11, inp));
            foreach (var outp in outputs) graphParts.Add(Bytes(12, outp));

            return Concat(
                Varint(1, 8),
                Str(2, "vst-test"),
                Bytes(7, Concat(graphParts.ToArray())),
                Bytes(8, Varint(2, 13)));
        }

        private static byte[] Node(string op, string[] inputs, string[] outputs, string name)
        {
            var parts = new List<byte[]>();
            foreach (string i in inputs) parts.Add(Str(1, i));
            foreach (string o in outputs) parts.Add(Str(2, o));
            parts.Add(Str(3, name));
            parts.Add(Str(4, op));
            return Concat(parts.ToArray());
        }

        private static byte[] FloatTensor(string name, long[] dims, float[] data)
        {
            var parts = new List<byte[]>();
            foreach (long d in dims) parts.Add(Varint(1, (ulong)d));
            parts.Add(Varint(2, TensorFloat));
            parts.Add(Str(8, name));
            parts.Add(Bytes(9, MemoryMarshal.AsBytes(data.AsSpan()).ToArray()));
            return Concat(parts.ToArray());
        }

        private static byte[] Int64Tensor(string name, long[] dims, long[] data)
        {
            var parts = new List<byte[]>();
            foreach (long d in dims) parts.Add(Varint(1, (ulong)d));
            parts.Add(Varint(2, TensorInt64));
            parts.Add(Str(8, name));
            parts.Add(Bytes(9, MemoryMarshal.AsBytes(data.AsSpan()).ToArray()));
            return Concat(parts.ToArray());
        }

        private static byte[] DimVal(long v) => Bytes(1, Varint(1, (ulong)v));
        private static byte[] DimParam(string p) => Bytes(1, Str(2, p));

        private static byte[] ValueInfo(string name, int elemType, byte[][] dims)
        {
            byte[] shape = Concat(dims);
            byte[] tensorType = Concat(Varint(1, (ulong)elemType), Bytes(2, shape));
            byte[] typeProto = Bytes(1, tensorType);
            return Concat(Str(1, name), Bytes(2, typeProto));
        }

        private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

        private static byte[] Raw(ulong v)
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

        private static byte[] Varint(int field, ulong value) => Concat(Raw((ulong)(field << 3)), Raw(value));
        private static byte[] Bytes(int field, byte[] payload) =>
            Concat(Raw((ulong)((field << 3) | 2)), Raw((ulong)payload.Length), payload);
        private static byte[] Str(int field, string s) => Bytes(field, Encoding.UTF8.GetBytes(s));
    }
}
