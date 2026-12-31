using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Onnx.Shared;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

/// <summary>
/// Phase 2 Milestone 1 verification tests for <see cref="OptCacheManager"/>:
/// cached directory writability (zero per-lookup disk probes), 24h LRU touch
/// throttle, single <see cref="OptCacheManager.HasExternalData"/> check per load,
/// and concurrent multi-thread publish safety.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class OptCacheManagerTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), $"vst-optcache-p2-{Guid.NewGuid():N}");

    public OptCacheManagerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        OptCacheManager.InvalidateWritableCacheForTest();
        OptCacheManager.InvalidateTouchCacheForTest();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static SessionOptions CpuOptions() => new() { IntraOpNumThreads = 1, InterOpNumThreads = 1 };

    private static float RunOnce(InferenceSession session, float x)
    {
        var input = NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(new[] { x }, new[] { 1 }));
        using var results = session.Run(new[] { input });
        return results.First().AsEnumerable<float>().Single();
    }

    [Fact]
    public void IsDirWritable_caches_writability_without_reprobing_until_invalidated()
    {
        string model = Path.Combine(_dir, "m.onnx");
        File.WriteAllBytes(model, TinyOnnx.Build("Neg", padding: 0));
        string roCache = Path.Combine(_dir, "ro-cache");
        Directory.CreateDirectory(roCache);

        OptCacheManager.InvalidateWritableCacheForTest();
        File.SetUnixFileMode(roCache, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // Root ignores Unix mode bits; skip when chmod does not actually deny writes.
            bool stillWritable;
            try
            {
                File.WriteAllText(Path.Combine(roCache, "probe-check"), "");
                stillWritable = true;
            }
            catch (UnauthorizedAccessException) { stillWritable = false; }
            if (stillWritable) return;

            // 1. First load probes roCache, observes read-only, caches false, returns working session.
            using (var s1 = OptCacheManager.Load(model, roCache, "m", CpuOptions, out bool hit1))
            {
                Assert.False(hit1);
                Assert.Equal(-2f, RunOnce(s1, 2f));
            }
            Assert.Empty(Directory.GetFiles(roCache, "*.optimized-*.onnx"));

            // 2. Restore directory write permissions WITHOUT invalidating WritableDirCache:
            //    repeated Load must NOT re-probe disk, so it still skips writing to roCache.
            File.SetUnixFileMode(roCache, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using (var s2 = OptCacheManager.Load(model, roCache, "m", CpuOptions, out bool hit2))
            {
                Assert.False(hit2);
                Assert.Equal(-2f, RunOnce(s2, 2f));
            }
            Assert.Empty(Directory.GetFiles(roCache, "*.optimized-*.onnx"));

            // 3. After InvalidateWritableCacheForTest(), next Load re-probes and persists cache.
            OptCacheManager.InvalidateWritableCacheForTest();
            using (var s3 = OptCacheManager.Load(model, roCache, "m", CpuOptions, out bool hit3))
            {
                Assert.False(hit3);
                Assert.Equal(-2f, RunOnce(s3, 2f));
            }
            Assert.Single(Directory.GetFiles(roCache, "*.optimized-*.onnx"));
        }
        finally
        {
            try
            {
                File.SetUnixFileMode(roCache, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch { }
        }
    }

    [Fact]
    public void Cache_hit_throttles_SetLastWriteTimeUtc_for_24h_unless_touch_cache_invalidated()
    {
        string cacheDir = OptCacheManager.CacheDirectoryFor(_dir);
        string model = Path.Combine(_dir, "touch.onnx");
        File.WriteAllBytes(model, TinyOnnx.Build("Neg", padding: 0));

        OptCacheManager.InvalidateTouchCacheForTest();
        using (OptCacheManager.Load(model, cacheDir, "touch", CpuOptions, out bool cold))
            Assert.False(cold);

        string cached = OptCacheManager.PathFor(model, cacheDir, "touch");
        Assert.True(File.Exists(cached));

        // Reset disk mtime to 5 days ago and clear touch cache -> next hit MUST touch disk once.
        DateTime stale = DateTime.UtcNow.AddDays(-5);
        File.SetLastWriteTimeUtc(cached, stale);
        OptCacheManager.InvalidateTouchCacheForTest();

        using (OptCacheManager.Load(model, cacheDir, "touch", CpuOptions, out bool hit1))
            Assert.True(hit1);

        DateTime afterFirstHit = File.GetLastWriteTimeUtc(cached);
        Assert.True(afterFirstHit > stale.AddDays(4), $"Expected touch on unthrottled hit, got {afterFirstHit:O}");

        // Overwrite disk mtime with a sentinel 10h ago WITHOUT clearing touch cache ->
        // hit #2 MUST NOT call SetLastWriteTimeUtc because 24h throttle is active.
        DateTime sentinel = DateTime.UtcNow.AddHours(-10);
        File.SetLastWriteTimeUtc(cached, sentinel);

        using (OptCacheManager.Load(model, cacheDir, "touch", CpuOptions, out bool hit2))
            Assert.True(hit2);

        DateTime afterThrottledHit = File.GetLastWriteTimeUtc(cached);
        Assert.True(
            Math.Abs((afterThrottledHit - sentinel).TotalSeconds) < 1.0,
            $"Throttled cache hit unexpectedly updated disk mtime from {sentinel:O} to {afterThrottledHit:O}.");

        // Clearing touch cache allows the next hit to refresh disk mtime again.
        OptCacheManager.InvalidateTouchCacheForTest();
        using (OptCacheManager.Load(model, cacheDir, "touch", CpuOptions, out bool hit3))
            Assert.True(hit3);

        DateTime afterResetHit = File.GetLastWriteTimeUtc(cached);
        Assert.True(afterResetHit > sentinel.AddHours(9), $"Expected touch after cache reset, got {afterResetHit:O}");
    }

    [Fact]
    public void OrtSessionFactory_Create_checks_HasExternalData_only_once_per_load()
    {
        string cacheDir = OptCacheManager.CacheDirectoryFor(_dir);
        string model = Path.Combine(_dir, "single-check.onnx");
        File.WriteAllBytes(model, TinyOnnx.Build("Neg", padding: 0));

        var cfg = new OrtSessionConfig(
            Provider: ExecutionProviders.Cpu,
            IntraOpThreads: 1,
            InterOpThreads: 1,
            EnableOptCache: true,
            OptCacheDir: cacheDir,
            CacheOwnerTag: "chk");

        int beforeCold = OptCacheManager.HasExternalDataCheckCountForTest;
        using (var s1 = OrtSessionFactory.Create(model, cfg, out bool hit1))
        {
            Assert.False(hit1);
            Assert.Equal(-3f, RunOnce(s1, 3f));
        }
        Assert.Equal(1, OptCacheManager.HasExternalDataCheckCountForTest - beforeCold);

        int beforeWarm = OptCacheManager.HasExternalDataCheckCountForTest;
        using (var s2 = OrtSessionFactory.Create(model, cfg, out bool hit2))
        {
            Assert.True(hit2);
            Assert.Equal(-3f, RunOnce(s2, 3f));
        }
        Assert.Equal(1, OptCacheManager.HasExternalDataCheckCountForTest - beforeWarm);

        // External-data model also checks once and bypasses cache.
        string extDir = Path.Combine(_dir, "ext");
        Directory.CreateDirectory(extDir);
        string extModel = Path.Combine(extDir, "ext.onnx");
        File.WriteAllBytes(extModel, TinyOnnx.Build("Identity", padding: 0));
        File.WriteAllBytes(extModel + "_data", [1, 2, 3]);

        int beforeExt = OptCacheManager.HasExternalDataCheckCountForTest;
        using (var s3 = OrtSessionFactory.Create(extModel, cfg, out bool hit3))
        {
            Assert.False(hit3);
            Assert.Equal(3f, RunOnce(s3, 3f));
        }
        Assert.Equal(1, OptCacheManager.HasExternalDataCheckCountForTest - beforeExt);
    }

    [Fact]
    public async Task Concurrent_OptCacheManager_Load_across_distinct_models_and_threads_never_collides()
    {
        string cacheDir = OptCacheManager.CacheDirectoryFor(_dir);
        const int distinctCount = 12;
        string[] models = new string[distinctCount];
        for (int i = 0; i < distinctCount; i++)
        {
            models[i] = Path.Combine(_dir, $"distinct_{i}.onnx");
            File.WriteAllBytes(models[i], TinyOnnx.Build(i % 2 == 0 ? "Neg" : "Identity", padding: 128 + i * 8));
        }

        // Launch 24 tasks concurrently (2 threads per distinct model) into the same cacheDir.
        using var startGate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, distinctCount * 2).Select(idx => Task.Run(() =>
        {
            int modelIdx = idx % distinctCount;
            startGate.Wait();
            using var s = OptCacheManager.Load(
                models[modelIdx],
                cacheDir,
                stem: $"m{modelIdx}",
                CpuOptions,
                out _,
                ownerTag: $"owner-{modelIdx}",
                maxCacheBytes: OptCacheManager.DefaultMaxBytes);
            float expected = modelIdx % 2 == 0 ? -5f : 5f;
            Assert.Equal(expected, RunOnce(s, 5f));
        })).ToArray();

        startGate.Set();
        await Task.WhenAll(tasks);

        Assert.Equal(distinctCount, Directory.GetFiles(cacheDir, "*.optimized-*.onnx").Length);
        Assert.Empty(Directory.GetFiles(cacheDir, "*.tmp"));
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
