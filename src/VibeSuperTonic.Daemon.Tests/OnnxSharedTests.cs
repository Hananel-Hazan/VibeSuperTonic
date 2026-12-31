using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Piper;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Verification suite for <c>src/VibeSuperTonic.Onnx.Shared/</c>:
/// <see cref="OptCacheManager"/> (512 MB LRU eviction, owner-namespaced keys,
/// purge on voice remove, external-data <c>.onnx_data</c> guard, corrupt-file
/// rebuild), <see cref="OrtSessionFactory"/>, and <see cref="OrtDrainGate"/>.
/// </summary>
public sealed class OnnxSharedTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), $"vst-onnx-shared-{Guid.NewGuid():N}");

    public OnnxSharedTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static float RunOnce(InferenceSession session, float x)
    {
        var input = NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(new[] { x }, new[] { 1 }));
        using var results = session.Run(new[] { input });
        return results.First().AsEnumerable<float>().Single();
    }

    [Fact]
    public void OrtSessionFactory_caches_in_optcache_and_hits_on_second_load()
    {
        string model = Path.Combine(_dir, "vocoder.onnx");
        File.WriteAllBytes(model, TinyOnnx.Build("Neg", padding: 0));
        string optCache = OptCacheManager.CacheDirectoryFor(_dir);

        var cfg = new OrtSessionConfig(
            Provider: ExecutionProviders.Cpu,
            IntraOpThreads: 1,
            InterOpThreads: 1,
            EnableOptCache: true,
            OptCacheDir: optCache,
            CacheOwnerTag: "bluetts");

        using (var cold = OrtSessionFactory.Create(model, cfg, out bool hit1))
        {
            Assert.False(hit1);
            Assert.Equal(-3f, RunOnce(cold, 3f));
        }

        Assert.True(Directory.Exists(optCache));
        Assert.True(OptCacheManager.GetCacheSizeBytes(optCache) > 0);

        using (var warm = OrtSessionFactory.Create(model, cfg, out bool hit2))
        {
            Assert.True(hit2);
            Assert.Equal(-3f, RunOnce(warm, 3f));
        }
    }

    [Fact]
    public void OptCacheManager_namespaces_identical_model_names_across_engines_and_purges_only_target_owner()
    {
        string optCache = OptCacheManager.CacheDirectoryFor(_dir);
        string supDir = Path.Combine(_dir, "supertonic");
        string btDir = Path.Combine(_dir, "bluetts");
        Directory.CreateDirectory(supDir);
        Directory.CreateDirectory(btDir);

        string supVocoder = Path.Combine(supDir, "vocoder.onnx");
        string btVocoder = Path.Combine(btDir, "vocoder.onnx");
        File.WriteAllBytes(supVocoder, TinyOnnx.Build("Identity", padding: 0));
        File.WriteAllBytes(btVocoder, TinyOnnx.Build("Neg", padding: 16));

        var supCfg = new OrtSessionConfig(IntraOpThreads: 1, InterOpThreads: 1, OptCacheDir: optCache, CacheOwnerTag: "supertonic");
        var btCfg = new OrtSessionConfig(IntraOpThreads: 1, InterOpThreads: 1, OptCacheDir: optCache, CacheOwnerTag: "bluetts");

        using (var s1 = OrtSessionFactory.Create(supVocoder, supCfg, out bool h1))
        {
            Assert.False(h1);
            Assert.Equal(5f, RunOnce(s1, 5f));
        }
        using (var s2 = OrtSessionFactory.Create(btVocoder, btCfg, out bool h2))
        {
            Assert.False(h2);
            Assert.Equal(-5f, RunOnce(s2, 5f));
        }

        // Neither pruned the other despite identical filename "vocoder.onnx"!
        Assert.Equal(2, Directory.GetFiles(optCache, "*.optimized-*.onnx").Length);

        using (var s1Warm = OrtSessionFactory.Create(supVocoder, supCfg, out bool h1Warm))
        {
            Assert.True(h1Warm);
            Assert.Equal(5f, RunOnce(s1Warm, 5f));
        }

        // Purging bluetts leaves supertonic untouched!
        int purged = OptCacheManager.PurgeOwner(optCache, "bluetts");
        Assert.Equal(1, purged);
        Assert.Single(Directory.GetFiles(optCache, "*.optimized-*.onnx"));
        Assert.True(File.Exists(OptCacheManager.PathFor(supVocoder, optCache, "vocoder", "supertonic")));
    }

    [Fact]
    public void OptCacheManager_enforces_LRU_byte_budget_keeping_recently_used_and_protected_files()
    {
        string optCache = OptCacheManager.CacheDirectoryFor(_dir);
        Directory.CreateDirectory(optCache);

        string m1 = Path.Combine(_dir, "m1.onnx");
        string m2 = Path.Combine(_dir, "m2.onnx");
        string m3 = Path.Combine(_dir, "m3.onnx");
        File.WriteAllBytes(m1, TinyOnnx.Build("Identity", padding: 512));
        File.WriteAllBytes(m2, TinyOnnx.Build("Neg", padding: 512));
        File.WriteAllBytes(m3, TinyOnnx.Build("Identity", padding: 512));

        var cfg1 = new OrtSessionConfig(IntraOpThreads: 1, InterOpThreads: 1, OptCacheDir: optCache, CacheOwnerTag: "e1", MaxOptCacheBytes: 10_000_000);
        var cfg2 = new OrtSessionConfig(IntraOpThreads: 1, InterOpThreads: 1, OptCacheDir: optCache, CacheOwnerTag: "e2", MaxOptCacheBytes: 10_000_000);

        using (OrtSessionFactory.Create(m1, cfg1, out _)) { }
        using (OrtSessionFactory.Create(m2, cfg2, out _)) { }

        string cached1 = OptCacheManager.PathFor(m1, optCache, "m1", "e1");
        string cached2 = OptCacheManager.PathFor(m2, optCache, "m2", "e2");

        // Make m1 look older, then hit m1 so its LRU timestamp refreshes past m2!
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(cached1, baseTime);
        File.SetLastWriteTimeUtc(cached2, baseTime.AddMinutes(5));

        using (OrtSessionFactory.Create(m1, cfg1, out bool hit1))
        {
            Assert.True(hit1); // refreshes cached1's LRU timestamp to UtcNow!
        }

        // Now load m3 with a tight budget that fits only 2 cached files -> m2 (oldest) must be evicted, m1 + m3 survive!
        long oneFileSize = new FileInfo(cached1).Length;
        long budgetForTwo = oneFileSize * 2 + 128;
        var cfg3 = new OrtSessionConfig(IntraOpThreads: 1, InterOpThreads: 1, OptCacheDir: optCache, CacheOwnerTag: "e3", MaxOptCacheBytes: budgetForTwo);
        using (OrtSessionFactory.Create(m3, cfg3, out bool hit3))
        {
            Assert.False(hit3);
        }

        string cached3 = OptCacheManager.PathFor(m3, optCache, "m3", "e3");
        Assert.True(File.Exists(cached1), "Recently hit cached1 must survive LRU eviction.");
        Assert.False(File.Exists(cached2), "Least-recently-used cached2 must be evicted.");
        Assert.True(File.Exists(cached3), "Newly published cached3 must be protected from eviction.");
        Assert.True(OptCacheManager.GetCacheSizeBytes(optCache) <= budgetForTwo);
    }

    [Theory]
    [InlineData("model.onnx_data")]
    [InlineData("model.onnx.data")]
    [InlineData("model.onnx_data_0")]
    public void OptCacheManager_bypasses_disk_cache_when_external_data_file_exists(string companionName)
    {
        string modelDir = Path.Combine(_dir, "split-" + companionName.Replace('.', '_'));
        Directory.CreateDirectory(modelDir);
        string model = Path.Combine(modelDir, "model.onnx");
        File.WriteAllBytes(model, TinyOnnx.Build("Neg", padding: 0));
        File.WriteAllBytes(Path.Combine(modelDir, companionName), [1, 2, 3, 4]);

        Assert.True(OptCacheManager.HasExternalData(model));

        string optCache = OptCacheManager.CacheDirectoryFor(_dir);
        var cfg = new OrtSessionConfig(IntraOpThreads: 1, InterOpThreads: 1, OptCacheDir: optCache, CacheOwnerTag: "phonon");

        using (var s = OrtSessionFactory.Create(model, cfg, out bool hit))
        {
            Assert.False(hit);
            Assert.Equal(-4f, RunOnce(s, 4f));
        }

        // Must NOT have written anything into .optcache/!
        Assert.Equal(0, OptCacheManager.GetCacheSizeBytes(optCache));
    }

    [Fact]
    public void OptCacheManager_rebuilds_cleanly_when_cached_file_is_corrupted_and_sanitizes_traversal_tags()
    {
        string optCache = OptCacheManager.CacheDirectoryFor(_dir);
        string model = Path.Combine(_dir, "m.onnx");
        File.WriteAllBytes(model, TinyOnnx.Build("Neg", padding: 0));

        // Path traversal owner tag cannot escape optCache!
        string targetPath = OptCacheManager.PathFor(model, optCache, "m", "../../../etc/passwd");
        Assert.Equal(Path.GetFullPath(optCache), Path.GetDirectoryName(Path.GetFullPath(targetPath)));

        var cfg = new OrtSessionConfig(IntraOpThreads: 1, InterOpThreads: 1, OptCacheDir: optCache, CacheOwnerTag: "safe");
        using (OrtSessionFactory.Create(model, cfg, out _)) { }

        string cached = OptCacheManager.PathFor(model, optCache, "m", "safe");
        File.WriteAllText(cached, "CORRUPTED PROTOBUF GARBAGE");

        using (var rebuilt = OrtSessionFactory.Create(model, cfg, out bool hit))
        {
            Assert.False(hit);
            Assert.Equal(-7f, RunOnce(rebuilt, 7f));
        }
    }

    [Fact]
    public async Task PiperSynthesizer_routes_cache_into_optcache_when_configured()
    {
        string optCache = OptCacheManager.CacheDirectoryFor(_dir);
        string voiceDir = Path.Combine(_dir, "he_IL-shaul-phonikud");
        Directory.CreateDirectory(voiceDir);
        string model = Path.Combine(voiceDir, "he_IL-shaul-phonikud.onnx");
        File.WriteAllBytes(model, TinyOnnx.Build("Neg", padding: 0));
        File.WriteAllText(model + ".json", """
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "phoneme_type": "phonikud",
              "inference": { "noise_scale": 0.667, "length_scale": 1, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);

        using (var synth = new PiperSynthesizer(
            model, new NoPhonemes(), ExecutionProviders.Cpu,
            intraOpThreads: 1, interOpThreads: 1,
            optCacheDir: optCache, cacheOwnerTag: "piper-he_IL-shaul-phonikud"))
        {
            await synth.PreloadAsync();
        }

        // Graph saved in models/.optcache/, NOT beside the voice .onnx!
        Assert.Empty(Directory.GetFiles(voiceDir, "*.optimized-*.onnx"));
        Assert.Single(Directory.GetFiles(optCache, "piper-he_IL-shaul-phonikud__*.optimized-*.onnx"));
        Assert.Equal(1, OptCacheManager.PurgeOwner(optCache, "piper-he_IL-shaul-phonikud"));
        Assert.Empty(Directory.GetFiles(optCache, "*.optimized-*.onnx"));
    }

    [Fact]
    public async Task OrtDrainGate_drains_in_flight_calls_before_native_disposal()
    {
        var gate = new OrtDrainGate();
        var entered = new ManualResetEventSlim(false);
        var allowFinish = new ManualResetEventSlim(false);
        int disposedCount = 0;

        var callTask = Task.Run(() =>
        {
            gate.AcquireForCall(this, () => 42);
            try
            {
                entered.Set();
                allowFinish.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                gate.ReleaseAfterCall();
            }
        });

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        var disposeTask = Task.Run(() =>
            gate.Dispose(drained => drained ? () => Interlocked.Increment(ref disposedCount) : null));

        // Still in flight -> must NOT dispose yet!
        await Task.Delay(50);
        Assert.Equal(0, Volatile.Read(ref disposedCount));
        Assert.Throws<ObjectDisposedException>(() => gate.AcquireForCall(this, () => 0));

        allowFinish.Set();
        await Task.WhenAll(callTask, disposeTask);
        Assert.Equal(1, Volatile.Read(ref disposedCount));
        Assert.Equal(1, gate.NativeDisposals);
    }

    [Fact]
    public void OrtSessionFactory_rejects_unknown_provider_even_when_optcache_is_enabled()
    {
        string model = Path.Combine(_dir, "m.onnx");
        File.WriteAllBytes(model, TinyOnnx.Build("Neg", padding: 0));
        string optCache = OptCacheManager.CacheDirectoryFor(_dir);

        var badCfg = new OrtSessionConfig(
            Provider: "cudaa",
            IntraOpThreads: 1,
            InterOpThreads: 1,
            EnableOptCache: true,
            OptCacheDir: optCache,
            CacheOwnerTag: "test");

        Assert.Throws<ArgumentException>(() => OrtSessionFactory.Create(model, badCfg, out _));
        Assert.Equal(0, OptCacheManager.GetCacheSizeBytes(optCache));
    }

    [Fact]
    public void OptCacheManager_zero_max_bytes_disables_disk_caching()
    {
        string model = Path.Combine(_dir, "m.onnx");
        File.WriteAllBytes(model, TinyOnnx.Build("Neg", padding: 0));
        string optCache = OptCacheManager.CacheDirectoryFor(_dir);

        var zeroBudgetCfg = new OrtSessionConfig(
            Provider: ExecutionProviders.Cpu,
            IntraOpThreads: 1,
            InterOpThreads: 1,
            EnableOptCache: true,
            OptCacheDir: optCache,
            CacheOwnerTag: "test",
            MaxOptCacheBytes: 0);

        using (var s = OrtSessionFactory.Create(model, zeroBudgetCfg, out bool hit))
        {
            Assert.False(hit);
            Assert.Equal(-2f, RunOnce(s, 2f));
        }

        Assert.Equal(0, OptCacheManager.GetCacheSizeBytes(optCache));
    }

    [Fact]
    public void OptCacheManager_PurgeOwner_isolates_prefix_collisions_and_HasExternalData_detects_sharded_stem_data()
    {
        string optCache = OptCacheManager.CacheDirectoryFor(_dir);
        string m1 = Path.Combine(_dir, "m1.onnx");
        string m2 = Path.Combine(_dir, "m2.onnx");
        File.WriteAllBytes(m1, TinyOnnx.Build("Identity", padding: 0));
        File.WriteAllBytes(m2, TinyOnnx.Build("Neg", padding: 0));

        // Owner tag containing "__" (or "::" -> "__") must not collide with shorter prefix owner tag on PurgeOwner!
        var cfgShort = new OrtSessionConfig(IntraOpThreads: 1, InterOpThreads: 1, OptCacheDir: optCache, CacheOwnerTag: "piper");
        var cfgNested = new OrtSessionConfig(IntraOpThreads: 1, InterOpThreads: 1, OptCacheDir: optCache, CacheOwnerTag: "piper__alt");

        using (OrtSessionFactory.Create(m1, cfgShort, out _)) { }
        using (OrtSessionFactory.Create(m2, cfgNested, out _)) { }
        Assert.Equal(2, Directory.GetFiles(optCache, "*.optimized-*.onnx").Length);

        int purged = OptCacheManager.PurgeOwner(optCache, "piper");
        Assert.Equal(1, purged);
        Assert.Single(Directory.GetFiles(optCache, "*.optimized-*.onnx"));
        Assert.True(File.Exists(OptCacheManager.PathFor(m2, optCache, "m2", "piper__alt")));

        // Sharded <stem>.data_0 companion file must also trigger external-data guard.
        string shardDir = Path.Combine(_dir, "sharded-stem");
        Directory.CreateDirectory(shardDir);
        string shardModel = Path.Combine(shardDir, "decoder.onnx");
        File.WriteAllBytes(shardModel, TinyOnnx.Build("Neg", padding: 0));
        File.WriteAllBytes(Path.Combine(shardDir, "decoder.data_0"), [1, 2, 3]);
        Assert.True(OptCacheManager.HasExternalData(shardModel));
    }

    [Fact]
    public async Task OptCacheManager_concurrent_publishes_stay_within_budget_without_errors()
    {
        string optCache = OptCacheManager.CacheDirectoryFor(_dir);
        const int count = 6;
        string[] models = new string[count];
        for (int i = 0; i < count; i++)
        {
            models[i] = Path.Combine(_dir, $"concurrent_{i}.onnx");
            File.WriteAllBytes(models[i], TinyOnnx.Build(i % 2 == 0 ? "Neg" : "Identity", padding: 512 + i * 16));
        }

        // Measure one cached file size first to set a tight 2-file budget.
        using (OrtSessionFactory.Create(models[0], new OrtSessionConfig(
            IntraOpThreads: 1, InterOpThreads: 1, OptCacheDir: optCache, CacheOwnerTag: "c0"), out _)) { }
        long oneSize = OptCacheManager.GetCacheSizeBytes(optCache);
        long tightBudget = oneSize * 2 + 256;

        // Hammer OptCacheManager concurrently across all 6 models under the tight budget.
        var tasks = Enumerable.Range(0, count).Select(i => Task.Run(() =>
        {
            var cfg = new OrtSessionConfig(
                IntraOpThreads: 1,
                InterOpThreads: 1,
                OptCacheDir: optCache,
                CacheOwnerTag: $"c{i}",
                MaxOptCacheBytes: tightBudget);
            using var s = OrtSessionFactory.Create(models[i], cfg, out _);
            float expected = i % 2 == 0 ? -3f : 3f;
            Assert.Equal(expected, RunOnce(s, 3f));
        })).ToArray();

        await Task.WhenAll(tasks);

        long finalSize = OptCacheManager.GetCacheSizeBytes(optCache);
        Assert.True(finalSize > 0, "Cache should retain at least the protected/recent entries.");
        Assert.True(finalSize <= tightBudget, $"Concurrent publishes exceeded budget: {finalSize} > {tightBudget}");
    }

    private sealed class NoPhonemes : IPhonemizer
    {
        public string PhonemeType => PiperVoiceConfig.PhonikudPhonemeType;
        public IReadOnlyList<IReadOnlyList<string>> Phonemize(string voice, string text) => [];
    }

    private static class TinyOnnx
    {
        public static byte[] Build(string op, int padding)
        {
            byte[] tensorType = Concat(
                Varint(1, 1),
                Bytes(2, Bytes(1, Varint(1, 1))));
            byte[] ValueInfo(string name) => Concat(Str(1, name), Bytes(2, Bytes(1, tensorType)));

            byte[] node = Concat(Str(1, "x"), Str(2, "y"), Str(3, "n"), Str(4, op));
            byte[] graph = Concat(Bytes(1, node), Str(2, "g"), Bytes(11, ValueInfo("x")), Bytes(12, ValueInfo("y")));

            return Concat(
                Varint(1, 8),
                Str(2, "vst-test"),
                Str(6, new string('p', padding)),
                Bytes(7, graph),
                Bytes(8, Varint(2, 13)));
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
