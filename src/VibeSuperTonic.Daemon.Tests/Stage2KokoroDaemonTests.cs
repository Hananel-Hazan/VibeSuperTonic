using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Onnx.Ort;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Kokoro;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

public sealed class Stage2KokoroDaemonTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-stage2-daemon-{Guid.NewGuid():N}");

    public Stage2KokoroDaemonTests()
    {
        Directory.CreateDirectory(Models);
    }

    private string Models => Path.Combine(_root, "models");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string InstallFakeKokoroFiles(
        bool fp32 = true,
        bool int8 = false,
        params string[] voiceIds)
    {
        string kokoroDir = KokoroAssets.DirectoryFor(Models);
        string voicesDir = KokoroAssets.VoicesDirectoryFor(Models);
        Directory.CreateDirectory(voicesDir);

        if (fp32) File.WriteAllText(Path.Combine(kokoroDir, KokoroAssets.Fp32ModelFileName), "fake-fp32");
        if (int8) File.WriteAllText(Path.Combine(kokoroDir, KokoroAssets.Int8ModelFileName), "fake-int8");

        byte[] dummyBin = new byte[KokoroVocab.MinStylePackBytes];
        foreach (string id in voiceIds)
            File.WriteAllBytes(Path.Combine(voicesDir, id + ".bin"), dummyBin);

        return kokoroDir;
    }

    // ------------------------------------- KokoroEspeakPhonemizer (Onnx.Ort)

    [Fact]
    public void KokoroEspeakPhonemizer_routes_verified_espeak_voices_and_hard_blocks_zh_and_ja()
    {
        var spy = new SpyEspeakPhonemizer(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en-us"] = "həlˈoʊ wˈɜːld",
            ["en"] = "həlˈəʊ lˈʌndən",
            ["es"] = "ˈola mˈundo",
            ["fr"] = "bɔ\u0303ʒˈuʁ c\u0327a",
            ["hi"] = "nəmˈʌsteː",
            ["it"] = "tʃˈao mˈondo",
            ["pt-br"] = "olˈa mˈũndʊ",
        });

        var phon = new KokoroEspeakPhonemizer(spy);

        Assert.True(phon.SupportsLanguage("en-us"));
        Assert.True(phon.SupportsLanguage("en-gb"));
        Assert.True(phon.SupportsLanguage("es"));
        Assert.True(phon.SupportsLanguage("fr-fr"));
        Assert.True(phon.SupportsLanguage("hi"));
        Assert.True(phon.SupportsLanguage("it"));
        Assert.True(phon.SupportsLanguage("pt-br"));

        // Hard CJK guard: NEVER touches espeak-ng!
        Assert.False(phon.SupportsLanguage("zh"));
        Assert.False(phon.SupportsLanguage("ja"));
        Assert.Throws<NotSupportedException>(() => phon.Phonemize("你好", "zh"));
        Assert.Throws<NotSupportedException>(() => phon.Phonemize("こんにちは", "ja"));
        Assert.Throws<NotSupportedException>(() => phon.Phonemize("東京", "ja-JP"));
        Assert.Empty(spy.Calls);

        // British English calls "en" (NOT "en-gb"), French calls "fr" (NOT "fr-fr")!
        var gb = phon.Phonemize("Hello London!", "en-gb");
        Assert.Equal("en", spy.Calls[^1].Voice);
        Assert.Contains('Q', gb.Phonemes);
        Assert.EndsWith("!", gb.Phonemes);
        Assert.Equal(2, gb.Tokens.Count(t => t.IsWord));
        Assert.Equal("London", "Hello London!".Substring(gb.Tokens[1].CharOffset, gb.Tokens[1].CharLength));

        var fr = phon.Phonemize("Bonjour ça!", "fr-fr");
        Assert.Equal("fr", spy.Calls[^1].Voice);
        Assert.Contains('ç', fr.Phonemes);
        Assert.Contains('\u0303', fr.Phonemes);

        var it = phon.Phonemize("Ciao mondo.", "it");
        Assert.Equal("it", spy.Calls[^1].Voice);
        Assert.Contains('ʧ', it.Phonemes);
    }

    // ----------------------------------------- KokoroVoiceStore (O(1) mtime-cached)

    [Fact]
    public void KokoroVoiceStore_caches_by_mtime_requires_model_and_resolves_fp32_vs_int8_precision()
    {
        var store = new KokoroVoiceStore(Models);
        Assert.False(store.HasAnyModel);
        Assert.Empty(store.Voices);
        Assert.Null(store.VoicePath("af_heart"));
        Assert.Null(store.ResolveModel("auto"));

        // A voice .bin WITHOUT any .onnx model must NOT report as installed!
        string voicesDir = KokoroAssets.VoicesDirectoryFor(Models);
        Directory.CreateDirectory(voicesDir);
        File.WriteAllBytes(Path.Combine(voicesDir, "af_heart.bin"), new byte[KokoroVocab.MinStylePackBytes]);
        store.Invalidate();
        Assert.False(store.HasAnyModel);
        Assert.Empty(store.Voices);
        Assert.Null(store.VoicePath("af_heart"));

        // Add INT8 only -> resolves to int8 even when "fp32" or "auto" is requested.
        InstallFakeKokoroFiles(fp32: false, int8: true, "af_heart", "bf_emma");
        store.Invalidate();
        Assert.True(store.HasInt8Model);
        Assert.False(store.HasFp32Model);
        Assert.Equal(["af_heart", "bf_emma"], store.Voices);
        Assert.Equal(EngineCapabilities.PrecisionInt8, store.ResolvePrecision("auto"));
        Assert.Equal(EngineCapabilities.PrecisionInt8, store.ResolveModel("fp32")!.Value.Precision);

        // Add FP32 -> 64-bit "auto" resolves to fp32; explicit "int8" resolves to int8!
        InstallFakeKokoroFiles(fp32: true, int8: true, "af_heart", "bf_emma");
        store.Invalidate();
        Assert.True(store.HasFp32Model);
        Assert.True(store.HasInt8Model);
        Assert.Equal(EngineCapabilities.Kokoro.DefaultPrecision, store.ResolvePrecision("auto"));
        Assert.Equal(EngineCapabilities.PrecisionFp32, store.ResolveModel("fp32")!.Value.Precision);
        Assert.Equal(EngineCapabilities.PrecisionInt8, store.ResolveModel("int8")!.Value.Precision);

        // Unsafe voice ids are rejected cleanly.
        Assert.Null(store.VoicePath("../evil"));
        Assert.Null(store.VoicePath("a/b"));
    }

    // --------------------- KokoroEngineProvider + EngineRegistry Slots, LRU & Diagnostics

    [Fact]
    public void KokoroEngineProvider_shares_precision_slots_forwards_WordTimings_and_honors_LRU_and_pinning()
    {
        InstallFakeKokoroFiles(fp32: true, int8: true, "af_heart", "am_michael", "bf_emma");

        var piperStore = new PiperVoiceStore(Models);
        var kokoroStore = new KokoroVoiceStore(Models);
        string activePrecision = "fp32";
        long nowMs = 1_000;
        int createCount = 0;
        var createdSynths = new List<RecordingKokoroSynth>();

        using var registry = TestRegistryFactory.Create(
            new StubSupertonic(),
            piperStore,
            _ => throw new InvalidOperationException("Piper should not be created"),
            () => SpeechStateProbe.Idle,
            _ => { },
            maxResidentModelMb: () => 800, // fits fp32 (710 MB), NOT fp32 + int8 (930 MB)
            idleUnloadSeconds: () => 300,
            precisionForVoice: _ => activePrecision,
            nowMs: () => nowMs,
            startIdleTimer: false);

        var provider = new KokoroEngineProvider(kokoroStore, (modelPath, prec) =>
        {
            Interlocked.Increment(ref createCount);
            var s = new RecordingKokoroSynth(prec);
            createdSynths.Add(s);
            return s;
        });
        registry.RegisterProvider(provider);

        // 1. Selecting kokoro:af_heart creates slot "kokoro:fp32" (710 MB, 24000 Hz).
        var sel1 = registry.Select("kokoro:af_heart");
        Assert.Null(sel1.Error);
        Assert.Equal(24000, sel1.SampleRate);
        Assert.Equal(1, createCount);
        Assert.Contains("kokoro:fp32", registry.LoadedEnginesSnapshot);
        Assert.Equal(EngineCapabilities.Kokoro.EstimatedRamMb("fp32"), registry.ResidentModelMb);

        // 2. Switching to kokoro:am_michael reuses the SAME "kokoro:fp32" session (ZERO extra ONNX load!).
        nowMs += 1_000;
        var sel2 = registry.Select("kokoro:am_michael");
        Assert.Null(sel2.Error);
        Assert.Equal(1, createCount);

        // 3. DiagnosticSynthesizer + EngineRegistry forward SynthesisResult.WordTimings intact!
        var tracker = new DiagnosticsTracker();
        var diag = new DiagnosticSynthesizer(registry, tracker);
        var detailed = diag.SynthesizeDetailed("Hello world", new KokoroOptions("am_michael", "en-us"));
        Assert.Equal(24000, detailed.SampleRate);
        Assert.NotNull(detailed.WordTimings);
        Assert.Equal(2, detailed.WordTimings!.Count);
        Assert.Equal("world", "Hello world".Substring(detailed.WordTimings[1].CharOffset, detailed.WordTimings[1].CharLength));

        // 4. Pin kokoro:fp32 while switching to kokoro:int8 -> fp32 must NOT be disposed while pinned!
        var fp32Lease = registry.PinVoice("kokoro:af_heart");
        Assert.NotNull(fp32Lease);
        activePrecision = "int8";
        nowMs += 2_000;
        var selInt8 = registry.Select("kokoro:bf_emma");
        Assert.Null(selInt8.Error);
        Assert.Equal(2, createCount);
        Assert.Contains("kokoro:int8", registry.LoadedEnginesSnapshot);
        Assert.False(createdSynths[0].Disposed); // still pinned; LRU skips pinned slots!

        // Release the pin -> next Select triggers LRU budget enforcement (930 MB > 800 MB),
        // evicting and asynchronously disposing kokoro:fp32 while keeping kokoro:int8 resident!
        fp32Lease!.Dispose();
        Assert.Null(registry.Select("kokoro:bf_emma").Error);
        Assert.True(createdSynths[0].DisposedSignal.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(createdSynths[1].Disposed);
        Assert.Equal(EngineCapabilities.Kokoro.EstimatedRamMb("int8"), registry.ResidentModelMb);

        // 5. SpeechD activity suppresses idle unload for 10 min; after 10+ min idle sweep unloads kokoro:int8.
        registry.NotifySpeechdActivity();
        nowMs += 310_000; // > 300s idle, but < 600s SpeechD suppression window
        registry.SweepIdleNow();
        Assert.Contains("kokoro:int8", registry.LoadedEnginesSnapshot);

        nowMs += 350_000; // now > 600s after SpeechD
        registry.SweepIdleNow();
        Assert.DoesNotContain("kokoro:int8", registry.LoadedEnginesSnapshot);
        Assert.True(createdSynths[1].DisposedSignal.Wait(TimeSpan.FromSeconds(5)));
    }

    // --------------------- KokoroSynthesizer & OrtDrainGate Safety / Concurrency Tests

    [Fact]
    public void KokoroSynthesizer_enforces_contracts_cancellation_and_disposal_without_loading_weights()
    {
        InstallFakeKokoroFiles(fp32: true, int8: false, "af_heart");
        string modelPath = KokoroAssets.ModelPathFor(Models, "fp32");
        string voicesDir = KokoroAssets.VoicesDirectoryFor(Models);

        var spyPhon = new SpyKokoroPhonemizer();
        using var synth = new KokoroSynthesizer(modelPath, voicesDir, spyPhon, enableOptCache: false);

        // SampleRate is free without touching ORT.
        Assert.Equal(24000, synth.SampleRate);
        Assert.False(synth.IsLoaded);
        Assert.Equal("fp32", synth.Precision);

        // Wrong options type fails explicitly naming Kokoro.
        var wrongEx = Assert.Throws<ArgumentException>(() => synth.Synthesize("hello", new PiperOptions("en_US-lessac-medium")));
        Assert.Contains("Kokoro", wrongEx.Message);

        // Unsafe voice id fails before touching disk/ORT.
        Assert.Throws<ArgumentException>(() => synth.Synthesize("hello", new KokoroOptions("../evil")));

        // Blank text returns empty without loading ONNX.
        var empty = synth.SynthesizeDetailed("   ", new KokoroOptions("af_heart"));
        Assert.Empty(empty.Pcm);
        Assert.Equal(24000, empty.SampleRate);
        Assert.False(synth.IsLoaded);

        // Pre-cancelled token throws OperationCanceledException before loading ONNX.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => synth.SynthesizeDetailed("hello", new KokoroOptions("af_heart"), cts.Token));
        Assert.False(synth.IsLoaded);

        // Missing model file throws FileNotFoundException at construction.
        Assert.Throws<FileNotFoundException>(() => new KokoroSynthesizer(Path.Combine(Models, "missing.onnx"), voicesDir, spyPhon));

        // Dispose is idempotent; subsequent calls throw ObjectDisposedException.
        synth.Dispose();
        synth.Dispose();
        Assert.Throws<ObjectDisposedException>(() => synth.PreloadAsync().GetAwaiter().GetResult());
    }

    [Fact]
    public async Task OrtDrainGate_drains_concurrent_Kokoro_calls_before_native_dispose_and_terminates_RunOptions()
    {
        var gate = new OrtDrainGate();
        int nativeDisposed = 0;
        using var allEntered = new CountdownEvent(4);
        using var release = new ManualResetEventSlim(false);

        // Start 4 concurrent "in-flight" calls on the drain gate; wait until ALL 4 have entered before starting Dispose.
        var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            int token = gate.AcquireForCall(this, () => 1);
            try
            {
                allEntered.Signal();
                release.Wait(TimeSpan.FromSeconds(5));
                Assert.Equal(0, Volatile.Read(ref nativeDisposed));
            }
            finally
            {
                gate.ReleaseAfterCall();
            }
        })).ToArray();

        Assert.True(allEntered.Wait(TimeSpan.FromSeconds(5)));

        // Start Dispose concurrently — must wait for all 4 in-flight calls before running native disposal!
        var disposeTask = Task.Run(() =>
            gate.Dispose(_ => () => Interlocked.Increment(ref nativeDisposed)));

        Assert.True(SpinWait.SpinUntil(() => gate.IsDisposed, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, Volatile.Read(ref nativeDisposed));

        // Any new call arriving while Dispose is draining must be rejected immediately with ObjectDisposedException.
        Assert.Throws<ObjectDisposedException>(() => gate.AcquireForCall(this, () => 0));

        release.Set();
        await Task.WhenAll(workers);
        await disposeTask;

        Assert.Equal(1, Volatile.Read(ref nativeDisposed));
        Assert.Equal(1, gate.NativeDisposals);
        Assert.Throws<ObjectDisposedException>(() => gate.AcquireForCall(this, () => 0));

        // Verify OrtDrainGate.CreateRunOptions sets RunOptions.Terminate when token cancels!
        using var cts = new CancellationTokenSource();
        var (runOpts, reg) = OrtDrainGate.CreateRunOptions(cts.Token);
        using (runOpts)
        using (reg)
        {
            Assert.False(runOpts.Terminate);
            cts.Cancel();
            Assert.True(runOpts.Terminate);
        }
    }

    [Fact]
    public void KokoroVoiceStore_detects_added_and_removed_voice_bin_when_directory_mtime_is_preserved()
    {
        string kokoroDir = Path.Combine(Models, "kokoro");
        string voicesDir = Path.Combine(kokoroDir, "voices");
        Directory.CreateDirectory(voicesDir);
        File.WriteAllBytes(Path.Combine(kokoroDir, KokoroAssets.Int8ModelFileName), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(voicesDir, "af_heart.bin"), new byte[KokoroVocab.MinStylePackBytes]);

        var store = new KokoroVoiceStore(Models);
        Assert.Single(store.Voices);
        Assert.Contains("af_heart", store.Voices);

        // Add am_michael.bin and force voicesDir's mtime back to the exact previous tick (coarse filesystem simulation).
        DateTime savedMtime = Directory.GetLastWriteTimeUtc(voicesDir);
        string michaelPath = Path.Combine(voicesDir, "am_michael.bin");
        File.WriteAllBytes(michaelPath, new byte[KokoroVocab.MinStylePackBytes]);
        Directory.SetLastWriteTimeUtc(voicesDir, savedMtime);

        Assert.Equal(2, store.Voices.Count);
        Assert.Contains("am_michael", store.Voices);

        // Remove am_michael.bin and preserve the exact same directory mtime again.
        File.Delete(michaelPath);
        Directory.SetLastWriteTimeUtc(voicesDir, savedMtime);

        Assert.Single(store.Voices);
        Assert.DoesNotContain("am_michael", store.Voices);
    }

    // --------------------------------------------------------- Test Helpers

    private sealed class SpyEspeakPhonemizer(Dictionary<string, string> responses) : IPhonemizer
    {
        public List<(string Voice, string Text)> Calls { get; } = [];

        public IReadOnlyList<IReadOnlyList<string>> Phonemize(string voice, string text)
        {
            Calls.Add((voice, text));
            if (!responses.TryGetValue(voice, out string? ipa))
                return [];
            return [ipa.Select(c => c.ToString()).ToArray()];
        }
    }

    private sealed class SpyKokoroPhonemizer : IKokoroPhonemizer
    {
        public bool SupportsLanguage(string kokoroLanguage) => true;
        public KokoroPhonemization Phonemize(string text, string kokoroLanguage, CancellationToken ct = default) =>
            new("həlˈO", [new KokoroPhonemeToken(text, 0, text.Length, "həlˈO", false, true)]);
    }

    private sealed class RecordingKokoroSynth(string precision) : ISynthesizer
    {
        public string Precision { get; } = precision;
        public bool Disposed { get; private set; }
        public ManualResetEventSlim DisposedSignal { get; } = new(false);
        public int SampleRate => KokoroVocab.SampleRate;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            SynthesizeDetailed(text, options, ct).Pcm;

        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            _ = options.Require<KokoroOptions>("Kokoro");
            var pcm = new short[24000];
            WordTiming[] timings =
            [
                new(0, Math.Min(5, text.Length), 1200, 9600),
                new(Math.Min(6, text.Length), Math.Max(0, text.Length - 6), 10800, 22800),
            ];
            return new SynthesisResult(pcm, KokoroVocab.SampleRate, timings);
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose()
        {
            Disposed = true;
            DisposedSignal.Set();
        }
    }

    private sealed class StubSupertonic : ISynthesizer
    {
        public int SampleRate => 44100;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => new short[4410];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
