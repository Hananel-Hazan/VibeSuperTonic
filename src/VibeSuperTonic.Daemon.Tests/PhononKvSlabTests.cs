using System.Buffers.Binary;
using System.Reflection;
using Microsoft.ML.OnnxRuntime;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Phonon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Phase 2 Milestone 1 verification tests for <see cref="PhononKvSlab"/> and
/// <see cref="PhononSynthesizer"/>: <c>OnSessionsUnloaded</c> POH/scratch release
/// (<see cref="PhononSynthesizer.HasPooledSlabForTest"/>,
/// <see cref="PhononSynthesizer.HasPooledMimiScratchForTest"/>) and constant/reused
/// step bindings &amp; shapes with zero unbounded per-step allocation growth.
/// </summary>
public sealed class PhononKvSlabTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-phonon-slab-{Guid.NewGuid():N}");

    public PhononKvSlabTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void OnSessionsUnloaded_clears_pooled_slab_and_mimi_scratch_and_reloads_cleanly()
    {
        var paths = CreateWorkspace(eosTriggerAtFrames: 24f);
        using var synth = new PhononSynthesizer(
            paths,
            provider: ExecutionProviders.Cpu,
            intraOpThreads: 1,
            interOpThreads: 1,
            enableVoicePrefixCache: true,
            expandNumbers: false);

        Assert.False(synth.HasPooledSlabForTest);
        Assert.False(synth.HasPooledMimiScratchForTest);

        var opts = new PhononOptions("zoey", Temperature: 0.2f, Seed: 7, MaxFrames: 40, EosThreshold: 4.0f);
        short[] pcm1 = synth.Synthesize("Hello world.", opts);
        Assert.NotEmpty(pcm1);
        Assert.True(synth.IsLoaded);
        Assert.True(synth.HasPooledSlabForTest);
        Assert.True(synth.HasPooledMimiScratchForTest);
        Assert.Equal(0, synth.ActiveOrtValueCount);

        // Idle unload must dispose/release both _pooledSlab and _pooledMimiScratch.
        Assert.True(synth.TryUnloadWhenIdle());
        Assert.False(synth.IsLoaded);
        Assert.False(synth.HasPooledSlabForTest);
        Assert.False(synth.HasPooledMimiScratchForTest);
        Assert.Equal(0, synth.ActiveOrtValueCount);

        // Reloading on demand produces bit-exact identical output and re-pools cleanly.
        short[] pcm2 = synth.Synthesize("Hello world.", opts);
        Assert.Equal(pcm1, pcm2);
        Assert.True(synth.IsLoaded);
        Assert.True(synth.HasPooledSlabForTest);
        Assert.True(synth.HasPooledMimiScratchForTest);
        Assert.Equal(0, synth.ActiveOrtValueCount);

        Assert.True(synth.TryUnloadWhenIdle());
        Assert.False(synth.HasPooledSlabForTest);
        Assert.False(synth.HasPooledMimiScratchForTest);
    }

    [Fact]
    public void PhononKvSlab_reuses_step_bindings_and_shapes_without_allocation_growth_across_steps()
    {
        string lmPath = Path.Combine(_root, "lm.onnx");
        File.WriteAllBytes(lmPath, Stage3PhononDaemonTests.SyntheticPhononOnnx.BuildLmGraph(eosTriggerAtFrames: 500f));

        using var opts = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var lmSession = new InferenceSession(lmPath, opts);
        using var runOpts = new RunOptions();

        const int numLayers = 1;
        const int numHeads = 2;
        const int headDim = 4;
        const int blockFrames = 8;
        const int latentDim = 32;
        const int voiceDim = 512;

        using var slab = new PhononKvSlab(
            numLayers, numHeads, headDim, blockFrames, latentDim, voiceDim,
            initialSeqCapacity: 384, initialFrameCapacity: 256);

        string[] inputNames =
        [
            "input_ids",
            "audio_prompt_latents",
            "attention_mask",
            "position_ids",
            "past_key_values.audio_latents",
            "noise",
            "past_key_values.0.key",
            "past_key_values.0.value",
        ];
        string[] outputNames =
        [
            "audio_latents",
            "present.audio_latents",
            "eos_logits",
            "present.0.key",
            "present.0.value",
        ];

        slab.PrepareForUtterance(requiredSeqLen: 320, requiredFrames: 240);
        int[] promptTokens = [1, 2, 3];
        var voicePrompt = new float[4 * voiceDim];

        // Capture internal binding & shape array references to prove zero per-step reallocation.
        FieldInfo stepInputsField = typeof(PhononKvSlab).GetField("_stepInputs", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo stepOutputsField = typeof(PhononKvSlab).GetField("_stepOutputs", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo inputIdsShapeField = typeof(PhononKvSlab).GetField("_inputIdsShape", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo pastKvShapeField = typeof(PhononKvSlab).GetField("_pastKvShape", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo nextKvShapeField = typeof(PhononKvSlab).GetField("_nextKvShape", BindingFlags.Instance | BindingFlags.NonPublic)!;

        object? inputsRef0 = stepInputsField.GetValue(slab);
        object? outputsRef0 = stepOutputsField.GetValue(slab);
        object? idsShape0 = inputIdsShapeField.GetValue(slab);
        object? pastKvShape0 = pastKvShapeField.GetValue(slab);
        object? nextKvShape0 = nextKvShapeField.GetValue(slab);

        // Warmup step 0 (prefill) + step 1 (decode)
        int pastSeqLen = 0;
        int pastAudioFrames = 0;
        slab.NoiseSpan.Fill(0.01f);
        slab.RunLmStep(lmSession, runOpts, inputNames, outputNames, promptTokens, voicePrompt, 4, pastSeqLen, pastAudioFrames);
        pastSeqLen += 4 + promptTokens.Length + blockFrames;
        pastAudioFrames += blockFrames;

        slab.NoiseSpan.Fill(0.01f);
        slab.RunLmStep(lmSession, runOpts, inputNames, outputNames, ReadOnlySpan<int>.Empty, null, 0, pastSeqLen, pastAudioFrames);
        pastSeqLen += blockFrames;
        pastAudioFrames += blockFrames;

        // Measure allocations across 24 consecutive decode steps inside preallocated capacity.
        const int measuredSteps = 24;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int s = 0; s < measuredSteps; s++)
        {
            slab.RunLmStep(lmSession, runOpts, inputNames, outputNames, ReadOnlySpan<int>.Empty, null, 0, pastSeqLen, pastAudioFrames);
            pastSeqLen += blockFrames;
            pastAudioFrames += blockFrames;
            Assert.Equal(0, slab.ActiveOrtValueCount);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        long allocDelta = allocAfter - allocBefore;

        Assert.Equal(2 + measuredSteps, slab.TotalStepsExecuted);
        Assert.Same(inputsRef0, stepInputsField.GetValue(slab));
        Assert.Same(outputsRef0, stepOutputsField.GetValue(slab));
        Assert.Same(idsShape0, inputIdsShapeField.GetValue(slab));
        Assert.Same(pastKvShape0, pastKvShapeField.GetValue(slab));
        Assert.Same(nextKvShape0, nextKvShapeField.GetValue(slab));

        // Reused bindings/shapes + pinned Memory<T> OrtValue wrappers keep per-step allocation
        // constant (< 2.5 KB/step from ORT OrtValue handle interop, zero buffer/shape growth).
        Assert.True(
            allocDelta < 64 * 1024,
            $"PhononKvSlab allocated {allocDelta} bytes across {measuredSteps} steady-state steps (expected < 65536 bytes).");

        // Dispose releases arrays and guards further use.
        slab.Dispose();
        Assert.Throws<ObjectDisposedException>(() => slab.PrepareForUtterance(16, 16));
        Assert.Throws<ObjectDisposedException>(() =>
            slab.RunLmStep(lmSession, runOpts, inputNames, outputNames, ReadOnlySpan<int>.Empty, null, 0, 0, 0));
    }

    private PhononModelPaths CreateWorkspace(float eosTriggerAtFrames)
    {
        string models = Path.Combine(_root, "models");
        string phononDir = PhononAssets.DirectoryFor(models);
        string voicesDir = PhononAssets.VoicesDirectoryFor(models);
        Directory.CreateDirectory(phononDir);
        Directory.CreateDirectory(voicesDir);

        string lmInt8 = PhononAssets.Int8ModelPathFor(models);
        string mimi = PhononAssets.MimiDecoderPathFor(models);
        string tok = PhononAssets.TokenizerPathFor(models);

        File.WriteAllBytes(lmInt8, Stage3PhononDaemonTests.SyntheticPhononOnnx.BuildLmGraph(eosTriggerAtFrames));
        File.WriteAllBytes(mimi, Stage3PhononDaemonTests.SyntheticPhononOnnx.BuildMimiGraph());
        File.WriteAllBytes(PhononAssets.Int8ModelDataPathFor(models), [1, 2, 3, 4]);
        File.WriteAllBytes(PhononAssets.MimiDecoderDataPathFor(models), [5, 6, 7, 8]);
        File.WriteAllText(tok, """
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
                  ["\u2581", -2.0]
                ]
              }
            }
            """);

        const int frames = PhononConstants.DefaultVoicePromptFrames;
        const int dim = PhononConstants.VoicePromptDim;
        byte[] voiceBytes = new byte[dim * frames * sizeof(float)];
        for (int d = 0; d < dim; d++)
            for (int f = 0; f < frames; f++)
                BinaryPrimitives.WriteSingleLittleEndian(voiceBytes.AsSpan((d * frames + f) * 4, 4), 0.25f + f * 0.001f);
        File.WriteAllBytes(Path.Combine(voicesDir, "zoey.bin"), voiceBytes);

        return new PhononModelPaths(
            LmModelPath: lmInt8,
            MimiDecoderPath: mimi,
            TokenizerPath: tok,
            VoicesDirectory: voicesDir,
            Precision: EngineCapabilities.PrecisionInt8,
            OptCacheDir: OptCacheManager.CacheDirectoryFor(models));
    }
}
