using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Daemon;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Phonon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

public sealed class Stage3PhononDaemonTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"vst-stage3-daemon-{Guid.NewGuid():N}");

    private string Models => Path.Combine(_root, "models");

    public Stage3PhononDaemonTests() => Directory.CreateDirectory(Models);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // --------------------------------------------------- synthetic Phonon ONNX workspace

    private PhononModelPaths CreateSyntheticPhononWorkspace(
        bool includeExternalDataMarker = true,
        bool includeFp32 = false,
        float eosTriggerAtFrames = 24f)
    {
        string phononDir = PhononAssets.DirectoryFor(Models);
        string voicesDir = PhononAssets.VoicesDirectoryFor(Models);
        Directory.CreateDirectory(phononDir);
        Directory.CreateDirectory(voicesDir);

        byte[] lmGraph = SyntheticPhononOnnx.BuildLmGraph(eosTriggerAtFrames);
        byte[] mimiGraph = SyntheticPhononOnnx.BuildMimiGraph();

        string lmInt8 = PhononAssets.Int8ModelPathFor(Models);
        string mimi = PhononAssets.MimiDecoderPathFor(Models);
        string tok = PhononAssets.TokenizerPathFor(Models);

        File.WriteAllBytes(lmInt8, lmGraph);
        File.WriteAllBytes(mimi, mimiGraph);
        File.WriteAllText(tok, MinimalUnigramTokenizerJson);

        if (includeExternalDataMarker)
        {
            // Companion .onnx_data files trigger OptCacheManager.HasExternalData(path) == true!
            File.WriteAllBytes(PhononAssets.Int8ModelDataPathFor(Models), [0x01, 0x02, 0x03, 0x04]);
            File.WriteAllBytes(PhononAssets.MimiDecoderDataPathFor(Models), [0x05, 0x06, 0x07, 0x08]);
        }

        if (includeFp32)
        {
            File.WriteAllBytes(PhononAssets.Fp32ModelPathFor(Models), lmGraph);
            if (includeExternalDataMarker)
                File.WriteAllBytes(PhononAssets.Fp32ModelDataPathFor(Models), [0x09, 0x0A, 0x0B, 0x0C]);
        }

        WriteSyntheticVoice(Path.Combine(voicesDir, "zoey.bin"), seedVal: 0.25f);
        WriteSyntheticVoice(Path.Combine(voicesDir, "easton.bin"), seedVal: -0.35f);

        return new PhononModelPaths(
            LmModelPath: lmInt8,
            MimiDecoderPath: mimi,
            TokenizerPath: tok,
            VoicesDirectory: voicesDir,
            Precision: EngineCapabilities.PrecisionInt8,
            OptCacheDir: OptCacheManager.CacheDirectoryFor(Models));
    }

    private static void WriteSyntheticVoice(string path, float seedVal, int frames = PhononConstants.DefaultVoicePromptFrames)
    {
        const int dim = PhononConstants.VoicePromptDim;
        byte[] bytes = new byte[dim * frames * sizeof(float)];
        for (int d = 0; d < dim; d++)
            for (int f = 0; f < frames; f++)
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan((d * frames + f) * 4, 4), seedVal + (f * 0.001f));
        File.WriteAllBytes(path, bytes);
    }

    // --------------------------------------------------- synthesizer streaming, batch, KV prefix & EOS

    [Fact]
    public async Task PhononSynthesizer_streaming_matches_batch_and_caches_125_frame_voice_prefix_with_automatic_fallback()
    {
        var paths = CreateSyntheticPhononWorkspace(includeExternalDataMarker: true);

        using var synth = new PhononSynthesizer(
            paths,
            provider: ExecutionProviders.Cpu,
            intraOpThreads: 1,
            interOpThreads: 1,
            enableVoicePrefixCache: true,
            expandNumbers: false);

        Assert.Equal(24000, synth.SampleRate);
        Assert.True(synth.CanStream(new PhononOptions("zoey")));
        Assert.False(synth.CanStream(new KokoroOptions("af_heart")));
        Assert.False(synth.CanStream(new SupertonicOptions("M1", "en")));

        var opts = new PhononOptions("zoey", Temperature: 0.3f, Seed: 42, MaxFrames: 40, EosThreshold: 4.0f);

        // 1. Utterance 1 populates cached 125-frame voice-prompt KV prefix (0 hits before, cached after).
        Assert.Equal(0, synth.VoicePrefixCacheHits);
        var batch1 = synth.SynthesizeDetailed("Hello world.", opts);
        Assert.Equal(24000, batch1.SampleRate);
        Assert.Null(batch1.WordTimings);
        // Synthetic LM crosses EOS at frame 24 -> stopFrame = 24 + 3 (short text <=4 words) + 1 = 28?
        // Actually EOS crosses on block 2 (frames 16..23 -> present has 24 frames -> logit 24-20+... > 4.0 at index 0 -> frame 16 + 3 + 1 = 20).
        Assert.True(batch1.Pcm.Length >= 16 * PhononConstants.SamplesPerFrame);
        Assert.Equal(0, synth.ActiveOrtValueCount);

        // 2. Utterance 2 with SAME voice hits cached 125-frame KV prefix AND matches full prefill bit-for-bit!
        var batch2 = synth.SynthesizeDetailed("Hello world.", opts);
        Assert.Equal(1, synth.VoicePrefixCacheHits);
        Assert.True(batch1.Pcm.AsSpan().SequenceEqual(batch2.Pcm));
        Assert.Equal(0, synth.ActiveOrtValueCount);

        // 3. 2-stage overlapped streaming produces exact sample-for-sample parity with batch!
        var streamed = new List<short>();
        int blockCount = 0;
        bool sawFinal = false;
        await foreach (var block in synth.SynthesizeStreamAsync("Hello world.", opts))
        {
            Assert.Equal(24000, block.SampleRate);
            Assert.False(sawFinal, "No block may arrive after IsFinal=true.");
            if (block.IsFinal) sawFinal = true;
            streamed.AddRange(block.Pcm);
            blockCount++;
        }
        Assert.True(sawFinal);
        Assert.True(blockCount >= 2, $"Expected >=2 incremental streaming blocks, got {blockCount}");
        Assert.True(batch1.Pcm.AsSpan().SequenceEqual(streamed.ToArray()));
        Assert.Equal(0, synth.ActiveOrtValueCount);

        // 4. Hard MaxFrames cap enforced even when EosThreshold is unreachable.
        short[] capped = synth.Synthesize("Hello world.", new PhononOptions("zoey", Temperature: 0f, MaxFrames: 16, EosThreshold: 999f));
        Assert.Equal(16 * PhononConstants.SamplesPerFrame, capped.Length);
        Assert.Equal(0, synth.ActiveOrtValueCount);

        // 5. Corrupt/mismatched cached prefix triggers automatic fallback to full prefill!
        string zoeyFull = Path.GetFullPath(Path.Combine(paths.VoicesDirectory, "zoey.bin"));
        var fi = new FileInfo(zoeyFull);
        synth.InjectVoicePrefixForTest(new PhononVoicePrefixEntry(
            VoiceKey: zoeyFull,
            FileLength: fi.Length,
            FileLastWriteTicks: fi.LastWriteTimeUtc.Ticks,
            ModelFingerprint: "mismatched-fp",
            VoiceFrames: 99,
            VoiceDim: 512,
            NumLayers: 1,
            NumHeads: 2,
            HeadDim: 4,
            KvTensors: []));
        int fallbacksBefore = synth.VoicePrefixCacheFallbacks;
        short[] recovered = synth.Synthesize("Hello world.", opts);
        Assert.Equal(fallbacksBefore + 1, synth.VoicePrefixCacheFallbacks);
        Assert.True(batch1.Pcm.AsSpan().SequenceEqual(recovered));
        Assert.Equal(0, synth.ActiveOrtValueCount);
    }

    // --------------------------------------------------- 100x mid-KV-step cancel storm (< 100 ms, 0 OrtValue leak)

    [Fact]
    public async Task PhononSynthesizer_survives_100x_mid_KV_step_cancel_storm_under_100ms_with_zero_OrtValue_leaks()
    {
        var paths = CreateSyntheticPhononWorkspace(includeExternalDataMarker: true, eosTriggerAtFrames: 200f);

        using var synth = new PhononSynthesizer(
            paths,
            provider: ExecutionProviders.Cpu,
            intraOpThreads: 1,
            interOpThreads: 1,
            enableVoicePrefixCache: true,
            expandNumbers: false);

        await synth.PreloadAsync();

        var opts = new PhononOptions("zoey", Temperature: 0f, MaxFrames: 120, EosThreshold: 999f);
        double maxUnwindMs = 0;

        for (int iter = 0; iter < 100; iter++)
        {
            using var cts = new CancellationTokenSource();
            int cancelAtStep = iter % 3; // cancel on step 0, 1, or 2
            var swCancel = new Stopwatch();

            synth.BeforeLmStepForTest = (step, _) =>
            {
                if (step == cancelAtStep)
                {
                    swCancel.Start();
                    cts.Cancel();
                }
            };

            bool streamMode = (iter % 2) == 0;
            if (streamMode)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await foreach (var _ in synth.SynthesizeStreamAsync("Hello world.", opts, cts.Token))
                    {
                    }
                });
            }
            else
            {
                Assert.ThrowsAny<OperationCanceledException>(() =>
                    synth.Synthesize("Hello world.", opts, cts.Token));
            }

            swCancel.Stop();
            double unwindMs = swCancel.Elapsed.TotalMilliseconds;
            if (unwindMs > maxUnwindMs) maxUnwindMs = unwindMs;

            Assert.True(unwindMs < 100.0, $"Iteration {iter} took {unwindMs:F1} ms to unwind (ceiling 100 ms).");
            Assert.Equal(0, synth.ActiveOrtValueCount);
        }

        // Synthesizer must remain completely healthy after 100 consecutive cancellations!
        Assert.True(maxUnwindMs < 100.0);
        synth.BeforeLmStepForTest = null;
        short[] healthy = synth.Synthesize("Hello world.", new PhononOptions("zoey", Temperature: 0f, MaxFrames: 16, EosThreshold: 999f));
        Assert.Equal(16 * PhononConstants.SamplesPerFrame, healthy.Length);
        Assert.Equal(0, synth.ActiveOrtValueCount);
    }

    [Fact]
    public async Task PhononSynthesizer_propagates_mid_Mimi_cancel_and_error_cleanly_with_zero_leaks()
    {
        var paths = CreateSyntheticPhononWorkspace(includeExternalDataMarker: true, eosTriggerAtFrames: 24f);
        using var synth = new PhononSynthesizer(paths, ExecutionProviders.Cpu, intraOpThreads: 1, interOpThreads: 1, expandNumbers: false);
        await synth.PreloadAsync();

        var opts = new PhononOptions("zoey", Temperature: 0f, MaxFrames: 40, EosThreshold: 4.0f);

        // 1. Mid-Mimi cancellation unwinds cleanly with zero leaks.
        using (var cts = new CancellationTokenSource())
        {
            synth.BeforeMimiDecodeForTest = (blockIdx, _) =>
            {
                if (blockIdx == 1) cts.Cancel();
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var _ in synth.SynthesizeStreamAsync("Hello world.", opts, cts.Token))
                {
                }
            });
            Assert.Equal(0, synth.ActiveOrtValueCount);
        }

        // 2. Exception thrown inside Mimi stage propagates to consumer and stops LM stage cleanly.
        synth.BeforeMimiDecodeForTest = (blockIdx, _) =>
        {
            if (blockIdx == 0) throw new InvalidOperationException("injected-mimi-boom");
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in synth.SynthesizeStreamAsync("Hello world.", opts))
            {
            }
        });
        Assert.Contains("injected-mimi-boom", ex.Message);
        Assert.Equal(0, synth.ActiveOrtValueCount);
    }

    // --------------------------------------------------- external-data .optcache safety

    [Fact]
    public async Task PhononSynthesizer_external_data_models_never_write_into_optcache_and_tolerate_corrupt_optcache()
    {
        var paths = CreateSyntheticPhononWorkspace(includeExternalDataMarker: true);
        string optCacheDir = paths.OptCacheDir!;
        Directory.CreateDirectory(optCacheDir);

        // Seed corrupt garbage in .optcache/ to prove Phonon never reads or crashes on it.
        File.WriteAllText(Path.Combine(optCacheDir, "phonon__model_int8.optimized-x64-deadbeef.onnx"), "CORRUPT");

        Assert.True(OptCacheManager.HasExternalData(paths.LmModelPath));
        Assert.True(OptCacheManager.HasExternalData(paths.MimiDecoderPath));

        using var synth = new PhononSynthesizer(paths, ExecutionProviders.Cpu, intraOpThreads: 1, interOpThreads: 1, expandNumbers: false);
        await synth.PreloadAsync();
        short[] pcm = synth.Synthesize("Hello world.", new PhononOptions("zoey", Temperature: 0f, MaxFrames: 16, EosThreshold: 999f));
        Assert.Equal(16 * PhononConstants.SamplesPerFrame, pcm.Length);

        // Must NOT have added any new cached graph into .optcache/!
        Assert.Single(Directory.GetFiles(optCacheDir, "*.optimized-*.onnx"));
    }

    [Fact]
    public async Task PhononSynthesizer_single_file_models_tag_optcache_with_precision_owner_so_PurgeOwner_clears_them()
    {
        var int8Paths = CreateSyntheticPhononWorkspace(includeExternalDataMarker: false, includeFp32: true);
        string optCacheDir = int8Paths.OptCacheDir!;

        // 1. Single-file INT8 Phonon models MUST tag .optcache entries with "phonon-int8" (not bare "phonon").
        Assert.False(OptCacheManager.HasExternalData(int8Paths.LmModelPath));
        Assert.False(OptCacheManager.HasExternalData(int8Paths.MimiDecoderPath));

        using (var synthInt8 = new PhononSynthesizer(int8Paths, ExecutionProviders.Cpu, intraOpThreads: 1, interOpThreads: 1, expandNumbers: false))
        {
            await synthInt8.PreloadAsync();
        }

        string[] int8CacheFiles = Directory.GetFiles(optCacheDir, "*.optimized-*.onnx");
        Assert.NotEmpty(int8CacheFiles);
        Assert.All(int8CacheFiles, f =>
            Assert.StartsWith("phonon-int8__", Path.GetFileName(f), StringComparison.Ordinal));

        int purgedInt8 = OptCacheManager.PurgeOwner(optCacheDir, "phonon-int8");
        Assert.Equal(int8CacheFiles.Length, purgedInt8);
        Assert.Empty(Directory.GetFiles(optCacheDir, "*.optimized-*.onnx"));

        // 2. Single-file FP32 Phonon models MUST tag .optcache entries with "phonon-fp32".
        var fp32Paths = int8Paths with
        {
            LmModelPath = PhononAssets.Fp32ModelPathFor(Models),
            Precision = EngineCapabilities.PrecisionFp32,
        };

        using (var synthFp32 = new PhononSynthesizer(fp32Paths, ExecutionProviders.Cpu, intraOpThreads: 1, interOpThreads: 1, expandNumbers: false))
        {
            await synthFp32.PreloadAsync();
        }

        string[] fp32CacheFiles = Directory.GetFiles(optCacheDir, "*.optimized-*.onnx");
        Assert.NotEmpty(fp32CacheFiles);
        Assert.All(fp32CacheFiles, f =>
            Assert.StartsWith("phonon-fp32__", Path.GetFileName(f), StringComparison.Ordinal));

        int purgedFp32 = OptCacheManager.PurgeOwner(optCacheDir, "phonon-fp32");
        Assert.Equal(fp32CacheFiles.Length, purgedFp32);
        Assert.Empty(Directory.GetFiles(optCacheDir, "*.optimized-*.onnx"));
    }

    // --------------------------------------------------- PhononVoiceStore O(1) cache & validation

    [Fact]
    public void PhononVoiceStore_caches_by_mtime_rejects_incomplete_models_and_resolves_int8_fp32()
    {
        var store = new PhononVoiceStore(Models, requireExternalData: true);
        Assert.False(store.HasAnyModel);
        Assert.Empty(store.Voices);

        // Voice file WITHOUT shared ONNX models -> MUST NOT report installed!
        string voicesDir = PhononAssets.VoicesDirectoryFor(Models);
        Directory.CreateDirectory(voicesDir);
        File.WriteAllBytes(Path.Combine(voicesDir, "zoey.bin"), new byte[16]);
        store.Invalidate();
        Assert.False(store.HasAnyModel);
        Assert.False(store.HasVoice("zoey"));
        Assert.Empty(store.Voices);

        // Add model_int8.onnx WITHOUT model_int8.onnx_data -> STILL incomplete!
        File.WriteAllBytes(PhononAssets.Int8ModelPathFor(Models), [1]);
        File.WriteAllBytes(PhononAssets.MimiDecoderPathFor(Models), [1]);
        File.WriteAllBytes(PhononAssets.MimiDecoderDataPathFor(Models), [1]);
        File.WriteAllText(PhononAssets.TokenizerPathFor(Models), "{}");
        store.Invalidate();
        Assert.False(store.HasInt8Model);
        Assert.False(store.HasVoice("zoey"));

        // Add model_int8.onnx_data -> complete INT8!
        File.WriteAllBytes(PhononAssets.Int8ModelDataPathFor(Models), [1]);
        Assert.True(store.HasInt8Model);
        Assert.False(store.HasFp32Model);
        Assert.True(store.HasVoice("zoey"));
        Assert.Equal(["zoey"], store.Voices);

        // O(1) cache hit: repeated queries do NOT increment ScanCount.
        int scansAfterFirst = store.ScanCount;
        for (int i = 0; i < 10; i++)
        {
            Assert.True(store.HasVoice("zoey"));
            Assert.Equal("int8", store.ResolveEffectivePrecision("auto"));
            // Graceful fallback when fp32 requested but only int8 is installed!
            Assert.Equal("int8", store.ResolveEffectivePrecision("fp32"));
        }
        Assert.Equal(scansAfterFirst, store.ScanCount);

        // Adding FP32 model invalidates automatically and enables fp32 resolution!
        File.WriteAllBytes(PhononAssets.Fp32ModelPathFor(Models), [1]);
        File.WriteAllBytes(PhononAssets.Fp32ModelDataPathFor(Models), [1]);
        Assert.True(store.HasFp32Model);
        Assert.Equal("fp32", store.ResolveEffectivePrecision("fp32"));
        Assert.Equal("int8", store.ResolveEffectivePrecision("auto"));

        // Unsafe voice filename (leading dot) is ignored.
        File.WriteAllBytes(Path.Combine(voicesDir, ".hidden.bin"), [1]);
        Assert.False(store.HasVoice(".hidden"));
        Assert.DoesNotContain(".hidden", store.Voices);
    }

    // --------------------------------------------------- PhononEngineProvider + EngineRegistry + OrtDrainGate concurrency

    [Fact]
    public async Task PhononEngineProvider_shares_slot_across_voices_forwards_streaming_and_survives_concurrent_churn()
    {
        _ = CreateSyntheticPhononWorkspace(includeExternalDataMarker: true, includeFp32: true);
        var phononStore = new PhononVoiceStore(Models, requireExternalData: true);
        var piperStore = new PiperVoiceStore(Models);

        int createdCount = 0;
        var createdPrecisions = new List<string>();
        var builtSynths = new List<PhononSynthesizer>();

        var provider = new PhononEngineProvider(phononStore, p =>
        {
            Interlocked.Increment(ref createdCount);
            lock (createdPrecisions) createdPrecisions.Add(p.Precision);
            var s = new PhononSynthesizer(p, ExecutionProviders.Cpu, intraOpThreads: 1, interOpThreads: 1, expandNumbers: false);
            lock (builtSynths) builtSynths.Add(s);
            return s;
        });

        Assert.Equal("phonon:int8", provider.SlotKey(VoiceId.ForPhonon("zoey"), "auto"));
        Assert.Equal("phonon:int8", provider.SlotKey(VoiceId.ForPhonon("easton"), "int8"));
        Assert.Equal("phonon:fp32", provider.SlotKey(VoiceId.ForPhonon("zoey"), "fp32"));
        Assert.Equal(24000, provider.KnownSampleRate(VoiceId.ForPhonon("zoey")));
        Assert.True(provider.SupportsStreaming);
        Assert.False(provider.OwnsVoice(VoiceId.ForKokoro("zoey")));

        string activePrecision = "auto";
        using var registry = new EngineRegistry(
            supertonic: new StubSupertonic(),
            piperStore: piperStore,
            buildPiper: _ => new StubSupertonic(),
            sessionIdle: () => SpeechStateProbe.Idle,
            log: _ => { },
            precisionForVoice: _ => activePrecision,
            startIdleTimer: false);
        registry.RegisterProvider(provider);

        var tracker = new DiagnosticsTracker();
        using var diag = new DiagnosticSynthesizer(registry, tracker);

        // Selecting zoey then easton shares ONE "phonon:int8" slot (createdCount stays 1!).
        var sel1 = registry.Select("phonon:zoey");
        Assert.Null(sel1.Error);
        Assert.Equal(24000, sel1.SampleRate);
        Assert.Equal("phonon", registry.Engine);
        Assert.Equal(1, Volatile.Read(ref createdCount));

        var sel2 = registry.Select("phonon:easton");
        Assert.Null(sel2.Error);
        Assert.Equal(1, Volatile.Read(ref createdCount));

        // Streaming forwarding works end-to-end through DiagnosticSynthesizer -> EngineRegistry -> PhononSynthesizer!
        Assert.True(diag.CanStream(new PhononOptions("easton")));
        int blocks = 0;
        await foreach (var b in diag.SynthesizeStreamAsync("Hello world.", new PhononOptions("easton", Temperature: 0f, MaxFrames: 16, EosThreshold: 999f)))
        {
            Assert.Equal(24000, b.SampleRate);
            blocks++;
        }
        Assert.True(blocks >= 2);

        // Switching precision to fp32 loads a separate "phonon:fp32" slot cleanly!
        activePrecision = "fp32";
        var selFp32 = registry.Select("phonon:zoey");
        Assert.Null(selFp32.Error);
        Assert.Equal(2, Volatile.Read(ref createdCount));
        Assert.Contains("phonon:fp32", registry.LoadedEnginesSnapshot);

        // Concurrent PinVoice + SynthesizeStreamAsync + InvalidateStores storm (zero races, zero crashes).
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            string vid = (i % 2 == 0) ? "phonon:zoey" : "phonon:easton";
            using var lease = registry.PinVoice(vid, out string? err);
            Assert.Null(err);
            Assert.NotNull(lease);
            var opts = new PhononOptions(i % 2 == 0 ? "zoey" : "easton", Temperature: 0f, MaxFrames: 16, EosThreshold: 999f);
            Assert.True(lease!.CanStream(opts));
            int total = 0;
            await foreach (var b in lease.SynthesizeStreamAsync("Hello world.", opts))
            {
                total += b.Pcm.Length;
            }
            Assert.Equal(16 * PhononConstants.SamplesPerFrame, total);
            if (i == 3) registry.InvalidateStores();
        })).ToArray();

        await Task.WhenAll(tasks);

        // Dispose registry -> OrtDrainGate cleanly disposes native sessions for every created PhononSynthesizer.
        registry.Dispose();
        foreach (var s in builtSynths)
        {
            Assert.Equal(0, s.ActiveOrtValueCount);
            Assert.Equal(1, s.NativeDisposals);
        }
    }

    // --------------------------------------------------- helpers & synthetic ONNX builder

    private sealed class StubSupertonic : ISynthesizer
    {
        public int SampleRate => 44100;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => new short[4410];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private const string MinimalUnigramTokenizerJson = """
        {
          "version": "1.0",
          "added_tokens": [{ "id": 0, "content": "<unk>", "special": true }],
          "pre_tokenizer": { "type": "Metaspace", "replacement": "\u2581", "prepend_scheme": "always", "split": true },
          "model": {
            "type": "Unigram",
            "unk_id": 0,
            "vocab": [
              ["<unk>", 0.0],
              ["\u2581Hello", -1.0],
              ["\u2581world", -1.0],
              [".", -1.0],
              ["\u2581", -2.0],
              ["a", -3.0], ["e", -3.0], ["h", -3.0], ["l", -3.0], ["o", -3.0], ["r", -3.0], ["w", -3.0], ["d", -3.0]
            ]
          }
        }
        """;

    /// <summary>
    /// Builds minimal, 100%-valid ONNX opset-13 protobuf graphs implementing the exact
    /// tensor contract of <c>onnx-community/phonon-31m-en-ONNX</c> (<c>model_int8.onnx</c> +
    /// <c>mimi_decoder.onnx</c>) so ONNX Runtime tests run in-process with zero downloaded weights.
    /// </summary>
    internal static class SyntheticPhononOnnx
    {
        private const int TensorFloat = 1;
        private const int TensorInt64 = 7;

        public static byte[] BuildLmGraph(float eosTriggerAtFrames)
        {
            // Shape contract:
            //   numLayers = 1, numHeads = 2, headDim = 4, blockFrames = 8, latentDim = 32, voiceDim = 512.
            var inputs = new List<byte[]>
            {
                ValueInfo("input_ids", TensorInt64, [1, -1]),
                ValueInfo("audio_prompt_latents", TensorFloat, [1, -1, 512]),
                ValueInfo("attention_mask", TensorInt64, [1, -1]),
                ValueInfo("position_ids", TensorInt64, [1, -1]),
                ValueInfo("past_key_values.audio_latents", TensorFloat, [1, -1, 32]),
                ValueInfo("noise", TensorFloat, [1, 8, 32]),
                ValueInfo("past_key_values.0.key", TensorFloat, [1, 2, -1, 4]),
                ValueInfo("past_key_values.0.value", TensorFloat, [1, 2, -1, 4]),
            };

            var outputs = new List<byte[]>
            {
                ValueInfo("audio_latents", TensorFloat, [1, -1, 32]),
                ValueInfo("present.audio_latents", TensorFloat, [1, -1, 32]),
                ValueInfo("eos_logits", TensorFloat, [1, 8]),
                ValueInfo("present.0.key", TensorFloat, [1, 2, -1, 4]),
                ValueInfo("present.0.value", TensorFloat, [1, 2, -1, 4]),
            };

            var inits = new List<byte[]>
            {
                FloatTensor("const_step_bias", [1], [0.15f]),
                FloatTensor("const_eos_offset", [1], [eosTriggerAtFrames - 4.5f]),
                Int64Tensor("const_eos_shape", [2], [1, 8]),
                Int64Tensor("const_kv_reshape", [4], [1, 1, -1, 1]),
                Int64Tensor("const_kv_expand", [4], [1, 2, 1, 4]),
                Int64Tensor("const_idx_1", [], [1]),
            };

            var nodes = new List<byte[]>
            {
                // 1) new_lat = Add(noise, 0.15f)  [1, 8, 32]
                Node("Add", ["noise", "const_step_bias"], ["new_lat"]),
                // 2) present.audio_latents = Concat(past_key_values.audio_latents, new_lat, axis=1)
                Node("Concat", ["past_key_values.audio_latents", "new_lat"], ["present.audio_latents"], AttrInt("axis", 1)),
                // 3) audio_latents = Identity(present.audio_latents)
                Node("Identity", ["present.audio_latents"], ["audio_latents"]),
                // 4) cur_frames = Gather(Shape(present.audio_latents), 1) -> Cast(float) -> Sub(eosTriggerAtFrames - 4.5) -> Expand([1, 8])
                //    When cur_frames >= eosTriggerAtFrames, logit >= 4.5 > 4.0!
                Node("Shape", ["present.audio_latents"], ["lat_shape"]),
                Node("Gather", ["lat_shape", "const_idx_1"], ["cur_frames_i64"], AttrInt("axis", 0)),
                Node("Cast", ["cur_frames_i64"], ["cur_frames_f32"], AttrInt("to", TensorFloat)),
                Node("Sub", ["cur_frames_f32", "const_eos_offset"], ["eos_scalar"]),
                Node("Expand", ["eos_scalar", "const_eos_shape"], ["eos_logits"]),
                // 5) new_kv = Expand(Reshape(Cast(position_ids, float), [1, 1, -1, 1]), [1, 2, 1, 4])
                Node("Cast", ["position_ids"], ["pos_f32"], AttrInt("to", TensorFloat)),
                Node("Reshape", ["pos_f32", "const_kv_reshape"], ["pos_4d"]),
                Node("Expand", ["pos_4d", "const_kv_expand"], ["new_kv"]),
                // 6) present.0.{key,value} = Concat(past_key_values.0.{key,value}, new_kv, axis=2)
                Node("Concat", ["past_key_values.0.key", "new_kv"], ["present.0.key"], AttrInt("axis", 2)),
                Node("Concat", ["past_key_values.0.value", "new_kv"], ["present.0.value"], AttrInt("axis", 2)),
            };

            return WrapModel("phonon_lm_synth", nodes, inits, inputs, outputs);
        }

        public static byte[] BuildMimiGraph()
        {
            var inputs = new List<byte[]>
            {
                ValueInfo("audio_latents", TensorFloat, [1, -1, 32]),
                ValueInfo("num_frames", TensorInt64, [1]),
            };

            var outputs = new List<byte[]>
            {
                ValueInfo("audio_values", TensorFloat, [1, 1, -1]),
                ValueInfo("audio_lengths", TensorInt64, [1]),
            };

            var inits = new List<byte[]>
            {
                Int64Tensor("const_1920", [1], [1920]),
                Int64Tensor("const_slice_starts", [1], [0]),
                Int64Tensor("const_slice_ends", [1], [1]),
                Int64Tensor("const_slice_axes", [1], [2]),
                Int64Tensor("const_expand_shape", [3], [1, 1, 1920]),
                Int64Tensor("const_out_reshape", [3], [1, 1, -1]),
            };

            var nodes = new List<byte[]>
            {
                // audio_lengths = Mul(num_frames, 1920)
                Node("Mul", ["num_frames", "const_1920"], ["audio_lengths"]),
                // Take channel 0 of each frame: Slice(audio_latents, [0], [1], [2]) -> [1, F, 1]
                Node("Slice", ["audio_latents", "const_slice_starts", "const_slice_ends", "const_slice_axes"], ["ch0"]),
                // Expand to [1, F, 1920] then Reshape to [1, 1, F*1920]
                Node("Expand", ["ch0", "const_expand_shape"], ["expanded"]),
                Node("Reshape", ["expanded", "const_out_reshape"], ["audio_values"]),
            };

            return WrapModel("phonon_mimi_synth", nodes, inits, inputs, outputs);
        }

        private static byte[] WrapModel(
            string graphName,
            List<byte[]> nodes,
            List<byte[]> inits,
            List<byte[]> inputs,
            List<byte[]> outputs)
        {
            var graphParts = new List<byte[]>();
            foreach (var n in nodes) graphParts.Add(Bytes(1, n));
            graphParts.Add(Str(2, graphName));
            foreach (var init in inits) graphParts.Add(Bytes(5, init));
            foreach (var inp in inputs) graphParts.Add(Bytes(11, inp));
            foreach (var outp in outputs) graphParts.Add(Bytes(12, outp));
            byte[] graph = Concat(graphParts.ToArray());

            return Concat(
                Varint(1, 8),               // ir_version = 8
                Str(2, "vst-phonon-test"),  // producer_name
                Bytes(7, graph),            // graph
                Bytes(8, Varint(2, 13)));   // opset_import: version 13
        }

        private static byte[] Node(string opType, string[] inputs, string[] outputs, params byte[][] attrs)
        {
            var parts = new List<byte[]>();
            foreach (string i in inputs) parts.Add(Str(1, i));
            foreach (string o in outputs) parts.Add(Str(2, o));
            parts.Add(Str(4, opType));
            foreach (var a in attrs) parts.Add(Bytes(5, a));
            return Concat(parts.ToArray());
        }

        private static byte[] AttrInt(string name, long value) =>
            Concat(
                Str(1, name),
                Varint(3, (ulong)value), // i
                Varint(20, 2));          // type = INT

        private static byte[] ValueInfo(string name, int elemType, long[] dims)
        {
            var dimParts = new List<byte[]>();
            int dynIdx = 0;
            foreach (long d in dims)
            {
                byte[] dimMsg = d >= 0 ? Varint(1, (ulong)d) : Str(2, $"d{dynIdx++}");
                dimParts.Add(Bytes(1, dimMsg));
            }
            byte[] shape = Concat(dimParts.ToArray());
            byte[] tensorType = Concat(Varint(1, (ulong)elemType), Bytes(2, shape));
            byte[] typeProto = Bytes(1, tensorType);
            return Concat(Str(1, name), Bytes(2, typeProto));
        }

        private static byte[] FloatTensor(string name, long[] dims, float[] values)
        {
            var parts = new List<byte[]>();
            foreach (long d in dims) parts.Add(Varint(1, (ulong)d));
            parts.Add(Varint(2, TensorFloat));
            parts.Add(Str(8, name));
            byte[] raw = new byte[values.Length * 4];
            for (int i = 0; i < values.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 4, 4), values[i]);
            parts.Add(Bytes(9, raw));
            return Concat(parts.ToArray());
        }

        private static byte[] Int64Tensor(string name, long[] dims, long[] values)
        {
            var parts = new List<byte[]>();
            foreach (long d in dims) parts.Add(Varint(1, (ulong)d));
            parts.Add(Varint(2, TensorInt64));
            parts.Add(Str(8, name));
            byte[] raw = new byte[values.Length * 8];
            for (int i = 0; i < values.Length; i++)
                BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(i * 8, 8), values[i]);
            parts.Add(Bytes(9, raw));
            return Concat(parts.ToArray());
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
