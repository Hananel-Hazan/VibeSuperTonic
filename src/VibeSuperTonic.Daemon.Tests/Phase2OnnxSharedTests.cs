using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Supertonic;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Phase 2 Milestone 1 unit &amp; guardrail tests for <see cref="OrtSessionFactory"/>,
/// <see cref="OrtProviders"/>, <see cref="SupertonicPipeline"/> (<c>SampleNoisyLatentFlat</c>
/// Box-Muller pairing), and <see cref="AudioBuffer.FloatToPcm16"/> SIMD/scalar equivalence.
/// </summary>
public sealed class Phase2OnnxSharedTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-phase2-onnx-{Guid.NewGuid():N}");

    public Phase2OnnxSharedTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    // =========================================================================
    // 1. OrtSessionFactory thread / spin / arena / parallel degree contracts
    // =========================================================================

    [Fact]
    public void OrtSessionFactory_ShouldDisableIntraOpSpinning_defaults_false_and_respects_explicit_false_on_cpu_only()
    {
        var defaultCpu = new OrtSessionConfig();
        if (Environment.GetEnvironmentVariable("VST_ORT_ALLOW_SPINNING") is null)
            Assert.False(OrtSessionFactory.ShouldDisableIntraOpSpinning(defaultCpu));

        Assert.True(OrtSessionFactory.ShouldDisableIntraOpSpinning(
            new OrtSessionConfig(Provider: ExecutionProviders.Cpu, AllowIntraOpSpinning: false)));

        Assert.False(OrtSessionFactory.ShouldDisableIntraOpSpinning(
            new OrtSessionConfig(Provider: ExecutionProviders.Cpu, AllowIntraOpSpinning: true)));

        // GPU providers must never apply CPU intra-op spinning session config.
        Assert.False(OrtSessionFactory.ShouldDisableIntraOpSpinning(
            new OrtSessionConfig(Provider: ExecutionProviders.Cuda, AllowIntraOpSpinning: false)));
        Assert.False(OrtSessionFactory.ShouldDisableIntraOpSpinning(
            new OrtSessionConfig(Provider: ExecutionProviders.DirectMl, AllowIntraOpSpinning: false)));
    }

    [Fact]
    public void OrtSessionFactory_ShouldDisablePerSessionThreads_skips_sweeps_optouts_gpu_and_mismatched_threads()
    {
        // Attempt global pool initialization; may return false if an earlier test in this
        // single-process runner already initialized OrtEnv.
        _ = OrtSessionFactory.TryInitializeGlobalThreadPool(intraOpThreads: 2, interOpThreads: 1, allowSpinning: true);

        int activeThreads = OrtSessionFactory.IsGlobalThreadPoolActive
            ? OrtSessionFactory.GlobalIntraOpThreads
            : 2;

        // Benchmark sweeps MUST always measure per-candidate thread scaling.
        Assert.False(OrtSessionFactory.ShouldDisablePerSessionThreads(new OrtSessionConfig(
            Provider: ExecutionProviders.Cpu,
            IntraOpThreads: activeThreads,
            AllowGlobalThreadPool: true,
            IsBenchmarkSweep: true)));

        // Explicit opt-out MUST disable per-session thread sharing.
        Assert.False(OrtSessionFactory.ShouldDisablePerSessionThreads(new OrtSessionConfig(
            Provider: ExecutionProviders.Cpu,
            IntraOpThreads: activeThreads,
            AllowGlobalThreadPool: false,
            IsBenchmarkSweep: false)));

        // GPU providers never share the CPU global intra-op pool.
        Assert.False(OrtSessionFactory.ShouldDisablePerSessionThreads(new OrtSessionConfig(
            Provider: ExecutionProviders.Cuda,
            IntraOpThreads: activeThreads,
            AllowGlobalThreadPool: true,
            IsBenchmarkSweep: false)));

        // Mismatched per-engine thread count MUST NOT force global pool thread count.
        int mismatched = activeThreads == 999 ? 998 : 999;
        Assert.False(OrtSessionFactory.ShouldDisablePerSessionThreads(new OrtSessionConfig(
            Provider: ExecutionProviders.Cpu,
            IntraOpThreads: mismatched,
            AllowGlobalThreadPool: true,
            IsBenchmarkSweep: false)));

        // Matching CPU config returns true iff global pool initialization actually won.
        bool actual = OrtSessionFactory.ShouldDisablePerSessionThreads(new OrtSessionConfig(
            Provider: ExecutionProviders.Cpu,
            IntraOpThreads: activeThreads,
            AllowGlobalThreadPool: true,
            IsBenchmarkSweep: false));
        Assert.Equal(OrtSessionFactory.IsGlobalThreadPoolActive, actual);
    }

    [Fact]
    public void OrtSessionFactory_ParallelDegreeFor_bounds_concurrency_cleanly()
    {
        int expectedCap = Math.Max(2, Environment.ProcessorCount / 2);

        Assert.Equal(1, OrtSessionFactory.ParallelDegreeFor(0));
        Assert.Equal(1, OrtSessionFactory.ParallelDegreeFor(1));
        Assert.Equal(Math.Min(2, expectedCap), OrtSessionFactory.ParallelDegreeFor(2));
        Assert.Equal(Math.Min(4, expectedCap), OrtSessionFactory.ParallelDegreeFor(4));
        Assert.Equal(expectedCap, OrtSessionFactory.ParallelDegreeFor(64));
        Assert.InRange(OrtSessionFactory.ParallelDegreeFor(16), 2, expectedCap);
    }

    [Fact]
    public void OrtSessionFactory_preserves_DirectML_and_GPU_EnableMemoryPattern_false_invariant()
    {
        // Runtime provider classification
        Assert.False(OrtProviders.IsGpu(ExecutionProviders.Cpu));
        Assert.True(OrtProviders.IsGpu(ExecutionProviders.Cuda));
        Assert.True(OrtProviders.IsGpu(ExecutionProviders.DirectMl));
        Assert.True(OrtProviders.IsGpu(ExecutionProviders.OpenVino));
        Assert.True(OrtProviders.IsGpu(ExecutionProviders.WebGpu));

        // Verify CPU session creation succeeds with spinning disabled, arena toggles, and sweep mode.
        string model = Path.Combine(_root, "tiny.onnx");
        File.WriteAllBytes(model, TinyOnnx.BuildIdentity("x", "y"));
        string optCache = OptCacheManager.CacheDirectoryFor(_root);

        using (var s1 = OrtSessionFactory.Create(model, new OrtSessionConfig(
            Provider: ExecutionProviders.Cpu,
            IntraOpThreads: 1,
            InterOpThreads: 1,
            EnableOptCache: true,
            OptCacheDir: optCache,
            CacheOwnerTag: "p2test",
            EnableCpuMemArena: true,
            EnableMemoryPattern: true,
            AllowIntraOpSpinning: false)))
        {
            Assert.NotNull(s1);
        }

        using (var s2 = OrtSessionFactory.Create(model, new OrtSessionConfig(
            Provider: ExecutionProviders.Cpu,
            IntraOpThreads: 1,
            InterOpThreads: 1,
            EnableOptCache: false,
            EnableCpuMemArena: false,
            EnableMemoryPattern: false,
            IsBenchmarkSweep: true,
            AllowIntraOpSpinning: true)))
        {
            Assert.NotNull(s2);
        }

        // Static source guardrail: #if ORT_DIRECTML branch in OrtSessionFactory.cs MUST keep
        // EnableMemoryPattern = false on GPU sessions (`!isGpu && config.EnableMemoryPattern`).
        string? repoRoot = TryFindRepoRoot();
        if (repoRoot is not null)
        {
            string factoryPath = Path.Combine(repoRoot, "src", "VibeSuperTonic.Onnx.Shared", "OrtSessionFactory.cs");
            string source = File.ReadAllText(factoryPath);
            Assert.Contains("#if ORT_DIRECTML", source, StringComparison.Ordinal);
            Assert.Contains("!isGpu && config.EnableMemoryPattern", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OrtSessionFactory_CreateParallel_loads_multiple_models_and_cleans_up_on_error()
    {
        string optCache = OptCacheManager.CacheDirectoryFor(_root);
        string[] paths = new string[4];
        var configs = new OrtSessionConfig[4];
        for (int i = 0; i < 4; i++)
        {
            paths[i] = Path.Combine(_root, $"graph_{i}.onnx");
            File.WriteAllBytes(paths[i], TinyOnnx.BuildIdentity("x", "y"));
            configs[i] = new OrtSessionConfig(
                IntraOpThreads: 1,
                InterOpThreads: 1,
                OptCacheDir: optCache,
                CacheOwnerTag: $"par{i}");
        }

        var sessions = new InferenceSession?[4];
        var hits = new bool[4];
        try
        {
            OrtSessionFactory.CreateParallel(paths, configs, sessions, hits);
            Assert.All(sessions, Assert.NotNull);
            Assert.All(hits, h => Assert.False(h));
        }
        finally
        {
            foreach (var s in sessions) s?.Dispose();
        }

        // Missing model in batch must throw and leave zero undisposed sessions in sessionsOut.
        string[] badPaths = [paths[0], Path.Combine(_root, "does-not-exist.onnx"), paths[2]];
        var badSessions = new InferenceSession?[3];
        var badHits = new bool[3];
        Assert.ThrowsAny<Exception>(() =>
            OrtSessionFactory.CreateParallel(badPaths, configs[..3], badSessions, badHits));
        Assert.All(badSessions, Assert.Null);
    }

    // =========================================================================
    // 2. SupertonicPipeline.SampleNoisyLatentFlat (Box-Muller) & FloatToPcm16
    // =========================================================================

    [Theory]
    [InlineData(1)]    // single odd element
    [InlineData(7)]    // small odd
    [InlineData(8)]    // small even
    [InlineData(1000)] // large even
    [InlineData(1001)] // large odd (trailing element uses single Box-Muller draw)
    public void SupertonicPipeline_SampleNoisyLatentFlat_handles_odd_and_even_lengths_with_unit_gaussian_stats(int latentLen)
    {
        string supDir = Path.Combine(_root, $"sup-{latentLen}");
        WriteSyntheticSupertonic(supDir, sampleRate: 1000, baseChunkSize: 1, compressFactor: 1, latentDim: 8);

        using var pipeline = SupertonicPipeline.Load(
            Path.Combine(supDir, "onnx"),
            ExecutionProviders.Cpu,
            deviceId: 0,
            intraOpThreads: 1,
            interOpThreads: 1,
            optCacheDir: null,
            maxOptCacheBytes: 0);

        MethodInfo? method = typeof(SupertonicPipeline).GetMethod(
            "SampleNoisyLatentFlat",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        // Batch of 2 with different active lengths to verify padding mask = 0 beyond active frames.
        float[] durations = latentLen >= 4
            ? [latentLen / 1000f, (latentLen - 2) / 1000f]
            : [latentLen / 1000f, latentLen / 1000f];

        object? rawResult = method!.Invoke(pipeline, [durations]);
        Assert.NotNull(rawResult);
        var (noisyLatent, latentMask, latentDim, outLen) =
            ((float[] NoisyLatent, float[] LatentMask, int LatentDim, int LatentLen))rawResult!;

        Assert.Equal(8, latentDim);
        Assert.Equal(latentLen, outLen);
        Assert.Equal(2 * latentDim * latentLen, noisyLatent.Length);
        Assert.Equal(2 * latentLen, latentMask.Length);

        // Row 0 active for all latentLen frames; Row 1 masked to 0 on trailing 2 frames when latentLen >= 4.
        for (int t = 0; t < latentLen; t++)
            Assert.Equal(1.0f, latentMask[t]);

        if (latentLen >= 4)
        {
            for (int t = 0; t < latentLen - 2; t++)
                Assert.Equal(1.0f, latentMask[latentLen + t]);
            Assert.Equal(0.0f, latentMask[latentLen + latentLen - 2]);
            Assert.Equal(0.0f, latentMask[latentLen + latentLen - 1]);
        }

        // All entries must be finite (zero NaN/Inf) and active region must not collapse to zero.
        double sum = 0.0;
        double sumSq = 0.0;
        int activeCount = 0;
        int nonZeroCount = 0;
        for (int b = 0; b < 2; b++)
        {
            int active = b == 1 && latentLen >= 4 ? latentLen - 2 : latentLen;
            for (int d = 0; d < latentDim; d++)
            {
                int rowBase = (b * latentDim + d) * latentLen;
                for (int t = 0; t < active; t++)
                {
                    float v = noisyLatent[rowBase + t];
                    Assert.True(float.IsFinite(v), $"Non-finite sample at [{b},{d},{t}]: {v}");
                    if (v != 0.0f) nonZeroCount++;
                    sum += v;
                    sumSq += (double)v * v;
                    activeCount++;
                }
                for (int t = active; t < latentLen; t++)
                {
                    Assert.Equal(0.0f, noisyLatent[rowBase + t]);
                }
            }
        }

        Assert.Equal(activeCount, nonZeroCount);
        if (activeCount >= 4000)
        {
            double mean = sum / activeCount;
            double variance = (sumSq / activeCount) - (mean * mean);
            Assert.InRange(mean, -0.08, 0.08);
            Assert.InRange(variance, 0.85, 1.15);
        }
    }

    [Fact]
    public void AudioBuffer_FloatToPcm16_matches_scalar_conversion_and_SupertonicPipeline_CallPcm16_matches_Call()
    {
        float[] edgePalette =
        [
            -2.5f, -1.0f, -0.75f, -0.12345f, -0.0f, 0.0f,
            0.12345f, 0.5f, 0.9999f, 1.0f, 2.5f,
            float.NaN, float.PositiveInfinity, float.NegativeInfinity,
        ];

        static short ScalarConvert(float s)
        {
            if (!float.IsFinite(s)) s = 0f;
            else if (s > 1f) s = 1f;
            else if (s < -1f) s = -1f;
            return (short)(s * 32767f);
        }

        int[] lengths = [0, 1, 3, 7, 8, 15, 16, 17, 31, 32, 33, 1023, 1024, 1025];
        foreach (int len in lengths)
        {
            var input = new float[len];
            for (int i = 0; i < len; i++)
                input[i] = edgePalette[(i * 7 + len) % edgePalette.Length];

            short[] actual = AudioBuffer.FloatToPcm16(input);
            Assert.Equal(len, actual.Length);
            for (int i = 0; i < len; i++)
                Assert.Equal(ScalarConvert(input[i]), actual[i]);
        }

        // End-to-end deterministic SupertonicPipeline Call vs CallPcm16 parity
        string supDir = Path.Combine(_root, "sup-e2e");
        WriteSyntheticSupertonic(supDir, sampleRate: 16000, baseChunkSize: 4, compressFactor: 1, latentDim: 2);
        using var pipeline = SupertonicPipeline.Load(
            Path.Combine(supDir, "onnx"),
            ExecutionProviders.Cpu,
            deviceId: 0,
            intraOpThreads: 1,
            interOpThreads: 1,
            optCacheDir: null,
            maxOptCacheBytes: 0);

        var style = new SupertonicStyle([1.0f], [1, 1, 1], [1.0f], [1, 1, 1]);
        var (wav, _) = pipeline.Call("Hello", "en", style, totalStep: 2, speed: 1.0f, silenceDuration: 0.0f);
        var (pcm, _) = pipeline.CallPcm16("Hello", "en", style, totalStep: 2, speed: 1.0f, silenceDuration: 0.0f);

        Assert.NotEmpty(wav);
        Assert.Equal(AudioBuffer.FloatToPcm16(wav), pcm);
    }

    private static string? TryFindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VibeSuperTonic.linux.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private static void WriteSyntheticSupertonic(
        string root,
        int sampleRate,
        int baseChunkSize,
        int compressFactor,
        int latentDim)
    {
        string onnxDir = Path.Combine(root, "onnx");
        Directory.CreateDirectory(onnxDir);

        File.WriteAllText(
            Path.Combine(onnxDir, "tts.json"),
            $$$"""{"ae":{"sample_rate":{{{sampleRate}}},"base_chunk_size":{{{baseChunkSize}}}},"ttl":{"chunk_compress_factor":{{{compressFactor}}},"latent_dim":{{{latentDim}}}}}""");
        File.WriteAllText(Path.Combine(onnxDir, "unicode_indexer.json"), "[0,1,2,3,4,5]");

        // duration_predictor: outputs fixed [0.02f] duration [1]
        File.WriteAllBytes(Path.Combine(onnxDir, "duration_predictor.onnx"), TinyOnnx.BuildConstDuration(0.02f));
        // text_encoder: accepts text_ids, style_ttl, text_mask -> Identity(text_mask) -> text_emb [1,1,-1]
        File.WriteAllBytes(Path.Combine(onnxDir, "text_encoder.onnx"), TinyOnnx.BuildTextEncoder());
        // vector_estimator: deterministic denoised_latent = Mul(noisy_latent, 0) + 0.25f
        File.WriteAllBytes(Path.Combine(onnxDir, "vector_estimator.onnx"), TinyOnnx.BuildDeterministicLatent(0.25f));
        // vocoder: Identity(latent) -> wav_tts
        File.WriteAllBytes(Path.Combine(onnxDir, "vocoder.onnx"), TinyOnnx.BuildIdentity("latent", "wav_tts", [1, -1, -1]));
    }

    private static class TinyOnnx
    {
        private const int TensorFloat = 1;
        private const int TensorInt64 = 7;

        public static byte[] BuildIdentity(string inputName, string outputName, long[]? dims = null)
        {
            long[] shape = dims ?? [-1];
            byte[] node = Node("Identity", [inputName], [outputName]);
            return Wrap("id", [node], [], [ValueInfo(inputName, TensorFloat, shape)], [ValueInfo(outputName, TensorFloat, shape)]);
        }

        public static byte[] BuildTextEncoder()
        {
            var inputs = new List<byte[]>
            {
                ValueInfo("text_ids", TensorInt64, [1, -1]),
                ValueInfo("style_ttl", TensorFloat, [1, 1, 1]),
                ValueInfo("text_mask", TensorFloat, [1, 1, -1]),
            };
            var outputs = new List<byte[]> { ValueInfo("text_emb", TensorFloat, [1, 1, -1]) };
            var nodes = new List<byte[]> { Node("Identity", ["text_mask"], ["text_emb"]) };
            return Wrap("enc", nodes, [], inputs, outputs);
        }

        public static byte[] BuildConstDuration(float seconds)
        {
            var inputs = new List<byte[]>
            {
                ValueInfo("text_ids", TensorInt64, [1, -1]),
                ValueInfo("style_dp", TensorFloat, [1, 1, 1]),
                ValueInfo("text_mask", TensorFloat, [1, 1, -1]),
            };
            var outputs = new List<byte[]> { ValueInfo("duration", TensorFloat, [1]) };
            var inits = new List<byte[]> { FloatTensor("const_dur", [1], [seconds]) };
            var nodes = new List<byte[]> { Node("Identity", ["const_dur"], ["duration"]) };
            return Wrap("dp", nodes, inits, inputs, outputs);
        }

        public static byte[] BuildDeterministicLatent(float value)
        {
            var inputs = new List<byte[]>
            {
                ValueInfo("noisy_latent", TensorFloat, [1, -1, -1]),
                ValueInfo("text_emb", TensorFloat, [1, 1, -1]),
                ValueInfo("style_ttl", TensorFloat, [1, 1, 1]),
                ValueInfo("text_mask", TensorFloat, [1, 1, -1]),
                ValueInfo("latent_mask", TensorFloat, [1, 1, -1]),
                ValueInfo("total_step", TensorFloat, [1]),
                ValueInfo("current_step", TensorFloat, [1]),
            };
            var outputs = new List<byte[]> { ValueInfo("denoised_latent", TensorFloat, [1, -1, -1]) };
            var inits = new List<byte[]>
            {
                FloatTensor("const_zero", [1], [0.0f]),
                FloatTensor("const_val", [1], [value]),
            };
            var nodes = new List<byte[]>
            {
                Node("Mul", ["noisy_latent", "const_zero"], ["zeroed"]),
                Node("Add", ["zeroed", "const_val"], ["denoised_latent"]),
            };
            return Wrap("vec", nodes, inits, inputs, outputs);
        }

        private static byte[] Wrap(
            string name,
            List<byte[]> nodes,
            List<byte[]> inits,
            List<byte[]> inputs,
            List<byte[]> outputs)
        {
            var graphParts = new List<byte[]>();
            foreach (var n in nodes) graphParts.Add(Bytes(1, n));
            graphParts.Add(Str(2, name));
            foreach (var init in inits) graphParts.Add(Bytes(5, init));
            foreach (var inp in inputs) graphParts.Add(Bytes(11, inp));
            foreach (var outp in outputs) graphParts.Add(Bytes(12, outp));
            return Concat(Varint(1, 8), Str(2, "vst-test"), Bytes(7, Concat(graphParts.ToArray())), Bytes(8, Varint(2, 13)));
        }

        private static byte[] Node(string op, string[] ins, string[] outs)
        {
            var parts = new List<byte[]>();
            foreach (string i in ins) parts.Add(Str(1, i));
            foreach (string o in outs) parts.Add(Str(2, o));
            parts.Add(Str(4, op));
            return Concat(parts.ToArray());
        }

        private static byte[] ValueInfo(string name, int elemType, long[] dims)
        {
            var dimParts = new List<byte[]>();
            int dyn = 0;
            foreach (long d in dims)
                dimParts.Add(Bytes(1, d >= 0 ? Varint(1, (ulong)d) : Str(2, $"d{dyn++}")));
            byte[] tensorType = Concat(Varint(1, (ulong)elemType), Bytes(2, Concat(dimParts.ToArray())));
            return Concat(Str(1, name), Bytes(2, Bytes(1, tensorType)));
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

        private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
        private static byte[] Raw(ulong v)
        {
            var b = new List<byte>();
            do { byte x = (byte)(v & 0x7F); v >>= 7; if (v != 0) x |= 0x80; b.Add(x); } while (v != 0);
            return b.ToArray();
        }
        private static byte[] Varint(int field, ulong v) => Concat(Raw((ulong)(field << 3)), Raw(v));
        private static byte[] Bytes(int field, byte[] p) => Concat(Raw((ulong)((field << 3) | 2)), Raw((ulong)p.Length), p);
        private static byte[] Str(int field, string s) => Bytes(field, Encoding.UTF8.GetBytes(s));
    }
}

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class Phase2OnnxSharedEnvironmentTests
{
    [Fact]
    public void OrtSessionFactory_ShouldDisableIntraOpSpinning_reads_VST_ORT_ALLOW_SPINNING_when_unset_in_config()
    {
        string? prev = Environment.GetEnvironmentVariable("VST_ORT_ALLOW_SPINNING");
        try
        {
            Environment.SetEnvironmentVariable("VST_ORT_ALLOW_SPINNING", null);
            Assert.False(OrtSessionFactory.ShouldDisableIntraOpSpinning(new OrtSessionConfig()));

            Environment.SetEnvironmentVariable("VST_ORT_ALLOW_SPINNING", "0");
            Assert.True(OrtSessionFactory.ShouldDisableIntraOpSpinning(new OrtSessionConfig()));
            // Explicit AllowIntraOpSpinning = true overrides the env var.
            Assert.False(OrtSessionFactory.ShouldDisableIntraOpSpinning(
                new OrtSessionConfig(AllowIntraOpSpinning: true)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("VST_ORT_ALLOW_SPINNING", prev);
        }
    }
}
