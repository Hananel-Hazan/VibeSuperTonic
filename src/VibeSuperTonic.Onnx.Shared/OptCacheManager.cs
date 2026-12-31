using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.ML.OnnxRuntime;

namespace VibeSuperTonic.Onnx.Shared;

/// <summary>
/// Bounded LRU cache manager for ONNX Runtime CPU-optimised graphs stored under
/// <c>models/.optcache/</c> (default budget 1536 MiB).
///
/// <para><b>Safety invariants:</b></para>
/// <list type="bullet">
///   <item><b>External-data guard:</b> split <c>.onnx</c> + <c>.onnx_data</c> /
///   <c>.onnx.data</c> models (e.g. Phonon) are NEVER saved to <c>.optcache/</c>,
///   preventing graph-rewrite corruption of external weight references.</item>
///   <item><b>Owner-namespaced keys:</b> files carry a sanitized <c>ownerTag</c>
///   prefix so two engines with identically named graphs (e.g. Supertonic's and
///   BlueTTS's <c>vocoder.onnx</c>) never collide or prune one another, and
///   <see cref="PurgeOwner"/> deletes only a removed voice's graphs.</item>
///   <item><b>noatime-proof LRU:</b> cache hits update the cached file's
///   <c>LastWriteTimeUtc</c> (the cache key hashes only the <em>source</em> model's
///   metadata), and <see cref="EnforceBudget"/> evicts oldest entries first while
///   never evicting the file just published.</item>
///   <item><b>Atomic publish &amp; read-only tolerance:</b> writes to a private
///   temp file and renames with <c>overwrite: false</c>; unwritable directories or
///   corrupt cached graphs cost the saving, never the session.</item>
/// </list>
/// </summary>
public static class OptCacheManager
{
    /// <summary>Standard subfolder under <c>models/</c> for all cached optimised graphs.</summary>
    public const string DefaultFolderName = ".optcache";

    /// <summary>
    /// Default disk cap across all engines' cached graphs (1536 MiB).
    /// Sized from measured on-disk optimized graph footprints so Supertonic (~380 MiB),
    /// Kokoro FP32 (~310 MiB), BlueTTS INT8 (~205 MiB), and multiple Piper voices (~60 MiB
    /// each) coexist without evicting one another and forcing multi-second re-optimizations.
    /// </summary>
    public const long DefaultMaxBytes = 1536L * 1024 * 1024;

    private static readonly Lazy<string> OrtVersion =
        new(() => OrtEnv.Instance().GetVersionString());

    private static readonly TimeSpan AbandonedTempAge = TimeSpan.FromHours(1);
    private static readonly long TouchThrottleTicks = TimeSpan.FromHours(24).Ticks;
    private static readonly object BudgetGate = new();
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly ConcurrentDictionary<string, bool> WritableDirCache = new(PathComparer);
    private static readonly ConcurrentDictionary<string, long> LastTouchedTicks = new(PathComparer);
    private static int _hasExternalDataChecks;

    internal static int HasExternalDataCheckCountForTest => Volatile.Read(ref _hasExternalDataChecks);

    internal static void InvalidateWritableCacheForTest() => WritableDirCache.Clear();

    internal static void InvalidateTouchCacheForTest() => LastTouchedTicks.Clear();

    private static readonly string CpuFeatures = string.Concat(
        System.Runtime.Intrinsics.X86.Avx.IsSupported ? "avx," : "",
        System.Runtime.Intrinsics.X86.Avx2.IsSupported ? "avx2," : "",
        System.Runtime.Intrinsics.X86.Fma.IsSupported ? "fma," : "",
        System.Runtime.Intrinsics.X86.Avx512F.IsSupported ? "avx512f," : "",
        System.Runtime.Intrinsics.X86.Avx512BW.IsSupported ? "avx512bw," : "",
        System.Runtime.Intrinsics.X86.AvxVnni.IsSupported ? "avxvnni," : "",
        System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported ? "neon," : "");

    /// <summary>Canonical <c>models/.optcache</c> path for a given <paramref name="modelsRoot"/>.</summary>
    public static string CacheDirectoryFor(string modelsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        return Path.Combine(modelsRoot, DefaultFolderName);
    }

    /// <summary>
    /// True when <paramref name="modelPath"/> has companion external-data files
    /// (<c>*.onnx_data*</c>, <c>*.onnx.data*</c>, or <c>&lt;stem&gt;.data</c>) in the
    /// same directory. ORT's <c>OptimizedModelFilePath</c> can corrupt relative
    /// external-tensor references when saved to another folder, so such models
    /// bypass the disk cache.
    /// </summary>
    public static bool HasExternalData(string modelPath)
    {
        Interlocked.Increment(ref _hasExternalDataChecks);
        if (string.IsNullOrWhiteSpace(modelPath)) return false;

        string fullPath = Path.GetFullPath(modelPath);
        if (File.Exists(fullPath + "_data") || File.Exists(fullPath + ".data"))
            return true;

        string? dir = Path.GetDirectoryName(fullPath);
        string fileName = Path.GetFileName(fullPath);
        string stem = Path.GetFileNameWithoutExtension(fullPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return false;

        if (File.Exists(Path.Combine(dir, stem + ".data"))
            || File.Exists(Path.Combine(dir, stem + ".onnx_data")))
        {
            return true;
        }

        try
        {
            // Catch sharded files like model.onnx_data_0, model.onnx.data_0, decoder.data_0, or decoder.data.0.
            foreach (string candidate in Directory.EnumerateFiles(dir, fileName + "_data*"))
                if (candidate.Length > 0) return true;
            foreach (string candidate in Directory.EnumerateFiles(dir, fileName + ".data*"))
                if (candidate.Length > 0) return true;
            foreach (string candidate in Directory.EnumerateFiles(dir, stem + ".data_*"))
                if (candidate.Length > 0) return true;
            foreach (string candidate in Directory.EnumerateFiles(dir, stem + ".data.*"))
                if (candidate.Length > 0) return true;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return false;
    }

    /// <summary>16 hex characters naming one (source file, ORT version, CPU features[, opt level]) tuple.</summary>
    public static string Key(string sourcePath, GraphOptimizationLevel optimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL)
    {
        var source = new FileInfo(sourcePath);
        string material = optimizationLevel == GraphOptimizationLevel.ORT_ENABLE_ALL
            ? string.Join("|",
                source.Name,
                source.Length.ToString(CultureInfo.InvariantCulture),
                source.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                OrtVersion.Value,
                CpuFeatures)
            : string.Join("|",
                source.Name,
                source.Length.ToString(CultureInfo.InvariantCulture),
                source.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                OrtVersion.Value,
                CpuFeatures,
                optimizationLevel.ToString());
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>Full path of the cached optimised graph inside <paramref name="cacheDir"/>.</summary>
    public static string PathFor(
        string sourcePath,
        string cacheDir,
        string stem,
        string? ownerTag = null,
        GraphOptimizationLevel optimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL) =>
        Path.Combine(cacheDir, Prefix(stem, ownerTag) + Key(sourcePath, optimizationLevel) + ".onnx");

    /// <summary>
    /// Load a CPU <see cref="InferenceSession"/> using <paramref name="cacheDir"/>
    /// with bounded LRU eviction (<paramref name="maxCacheBytes"/>). Automatically
    /// bypasses caching for external-data models or unwritable directories.
    /// </summary>
    public static InferenceSession Load(
        string sourcePath,
        string cacheDir,
        string stem,
        Func<SessionOptions> newOptions,
        out bool cacheHit,
        string? ownerTag = null,
        long maxCacheBytes = DefaultMaxBytes,
        GraphOptimizationLevel optimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        bool hasExternalData = maxCacheBytes > 0 && HasExternalData(sourcePath);
        return Load(
            sourcePath,
            cacheDir,
            stem,
            newOptions,
            out cacheHit,
            hasExternalData,
            ownerTag,
            maxCacheBytes,
            optimizationLevel);
    }

    internal static InferenceSession Load(
        string sourcePath,
        string cacheDir,
        string stem,
        Func<SessionOptions> newOptions,
        out bool cacheHit,
        bool hasExternalData,
        string? ownerTag = null,
        long maxCacheBytes = DefaultMaxBytes,
        GraphOptimizationLevel optimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(stem);
        ArgumentNullException.ThrowIfNull(newOptions);

        // Zero/negative cache budget disables disk caching; external-data models bypass disk cache.
        if (maxCacheBytes <= 0 || hasExternalData)
        {
            cacheHit = false;
            using var directOpts = newOptions();
            directOpts.GraphOptimizationLevel = optimizationLevel;
            return new InferenceSession(sourcePath, directOpts);
        }

        string final = PathFor(sourcePath, cacheDir, stem, ownerTag, optimizationLevel);

        if (File.Exists(final))
        {
            using var hitOptions = newOptions();
            hitOptions.GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL;
            try
            {
                var session = new InferenceSession(final, hitOptions);
                TryTouch(final);
                cacheHit = true;
                return session;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Corrupt or truncated cached graph: delete and rebuild cleanly.
                TryDelete(final);
            }
        }

        cacheHit = false;

        try { Directory.CreateDirectory(cacheDir); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        if (!IsDirWritable(cacheDir))
        {
            using var plainRo = newOptions();
            plainRo.GraphOptimizationLevel = optimizationLevel;
            return new InferenceSession(sourcePath, plainRo);
        }

        string temp = string.Concat(
            final,
            ".",
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            ".",
            Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture),
            ".",
            Guid.NewGuid().ToString("N"),
            ".tmp");

        InferenceSession built;
        try
        {
            using var options = newOptions();
            options.GraphOptimizationLevel = optimizationLevel;
            options.OptimizedModelFilePath = temp;
            built = new InferenceSession(sourcePath, options);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex is IOException or UnauthorizedAccessException)
                InvalidateWritableCache(cacheDir);
            TryDelete(temp);
            using var plain = newOptions();
            plain.GraphOptimizationLevel = optimizationLevel;
            return new InferenceSession(sourcePath, plain);
        }

        lock (BudgetGate)
        {
            Publish(temp, final, cacheDir);
            PruneStem(cacheDir, stem, ownerTag, keep: final);
            EnforceBudgetLocked(cacheDir, maxCacheBytes, protectedPath: final);
        }
        return built;
    }

    /// <summary>
    /// Enforce the total byte cap on <c>*.optimized-*.onnx</c> files in
    /// <paramref name="cacheDir"/> by deleting least-recently-used files first,
    /// never evicting <paramref name="protectedPath"/>.
    /// </summary>
    /// <returns>Number of cached files evicted.</returns>
    public static int EnforceBudget(string cacheDir, long maxBytes = DefaultMaxBytes, string? protectedPath = null)
    {
        lock (BudgetGate)
            return EnforceBudgetLocked(cacheDir, maxBytes, protectedPath);
    }

    private static int EnforceBudgetLocked(string cacheDir, long maxBytes, string? protectedPath)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || maxBytes < 0 || !Directory.Exists(cacheDir))
            return 0;

        string? fullProtected = string.IsNullOrWhiteSpace(protectedPath) ? null : Path.GetFullPath(protectedPath);

        var entries = new List<(string Path, long Length, DateTime LastUsedUtc)>();
        long total = 0;

        try
        {
            foreach (string file in Directory.EnumerateFiles(cacheDir, "*.optimized-*.onnx"))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (!fi.Exists) continue;
                    DateTime lastUsedUtc = fi.LastWriteTimeUtc;
                    if (LastTouchedTicks.TryGetValue(fi.FullName, out long touchedTicks)
                        && touchedTicks > lastUsedUtc.Ticks)
                    {
                        lastUsedUtc = new DateTime(touchedTicks, DateTimeKind.Utc);
                    }
                    entries.Add((fi.FullName, fi.Length, lastUsedUtc));
                    total += fi.Length;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }

        if (total <= maxBytes) return 0;

        // Evict oldest (least recently used) first; tie-break by ordinal path.
        entries.Sort((a, b) =>
        {
            int cmp = a.LastUsedUtc.CompareTo(b.LastUsedUtc);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Path, b.Path);
        });

        int evicted = 0;
        foreach (var entry in entries)
        {
            if (total <= maxBytes) break;
            if (fullProtected is not null
                && string.Equals(entry.Path, fullProtected, PathComparison))
            {
                continue;
            }

            if (TryDelete(entry.Path))
            {
                total -= entry.Length;
                evicted++;
            }
        }

        return evicted;
    }

    /// <summary>
    /// Delete all cached optimised graphs belonging to <paramref name="ownerTag"/>
    /// (called on <c>voice remove</c> or engine cleanup).
    /// </summary>
    /// <returns>Number of files deleted.</returns>
    public static int PurgeOwner(string cacheDir, string ownerTag)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || string.IsNullOrWhiteSpace(ownerTag) || !Directory.Exists(cacheDir))
            return 0;

        string safeOwner = SanitizeOwnerTag(ownerTag);
        if (safeOwner.Length == 0) return 0;

        lock (BudgetGate)
        {
            int deleted = 0;
            try
            {
                foreach (string file in Directory.EnumerateFiles(cacheDir, safeOwner + "__*.optimized-*.onnx"))
                    if (TryDelete(file)) deleted++;
                foreach (string tmp in Directory.EnumerateFiles(cacheDir, safeOwner + "__*.tmp"))
                    if (TryDelete(tmp)) deleted++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            return deleted;
        }
    }

    /// <summary>Delete all cached optimised graphs and temp files in <paramref name="cacheDir"/>.</summary>
    public static int PurgeAll(string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || !Directory.Exists(cacheDir))
            return 0;

        lock (BudgetGate)
        {
            int deleted = 0;
            try
            {
                foreach (string file in Directory.EnumerateFiles(cacheDir, "*.optimized-*.onnx"))
                    if (TryDelete(file)) deleted++;
                foreach (string tmp in Directory.EnumerateFiles(cacheDir, "*.tmp"))
                    if (TryDelete(tmp)) deleted++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            return deleted;
        }
    }

    /// <summary>Total bytes currently occupied by cached optimised graphs in <paramref name="cacheDir"/>.</summary>
    public static long GetCacheSizeBytes(string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(cacheDir) || !Directory.Exists(cacheDir))
            return 0;

        long total = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(cacheDir, "*.optimized-*.onnx"))
            {
                try { total += new FileInfo(file).Length; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return total;
    }

    internal static string Prefix(string stem, string? ownerTag = null)
    {
        string safeStem = SanitizeTag(stem);
        string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ownerTag))
            return $"{safeStem}.optimized-{arch}-";

        string safeOwner = SanitizeOwnerTag(ownerTag);
        return $"{safeOwner}__{safeStem}.optimized-{arch}-";
    }

    /// <summary>
    /// Sanitize an owner tag so it never contains the <c>__</c> owner/stem separator
    /// (preventing <see cref="PurgeOwner"/> prefix collisions between e.g. <c>piper</c>
    /// and <c>piper__alt</c>) while keeping normal owner tags unchanged.
    /// </summary>
    internal static string SanitizeOwnerTag(string ownerTag)
    {
        string safe = SanitizeTag(ownerTag);
        if (!safe.Contains("__", StringComparison.Ordinal))
            return safe;

        string collapsed = safe;
        while (collapsed.Contains("__", StringComparison.Ordinal))
            collapsed = collapsed.Replace("__", "_", StringComparison.Ordinal);

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(ownerTag.Trim()));
        string suffix = Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
        return $"{collapsed}-{suffix}";
    }

    internal static string SanitizeTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return "";
        var sb = new StringBuilder(tag.Length);
        foreach (char c in tag.Trim())
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
                sb.Append(c);
            else
                sb.Append('_');
        }
        // Prevent path traversal tokens like ".." or leading dots.
        return sb.ToString().Replace("..", "_", StringComparison.Ordinal).Trim('.');
    }

    private static bool IsDirWritable(string dir)
    {
        string fullDir = Path.GetFullPath(dir);
        if (WritableDirCache.TryGetValue(fullDir, out bool cached))
            return cached;

        bool writable = ProbeDirWritable(fullDir);
        WritableDirCache[fullDir] = writable;
        return writable;
    }

    private static void InvalidateWritableCache(string dir)
    {
        try
        {
            WritableDirCache.TryRemove(Path.GetFullPath(dir), out _);
        }
        catch (Exception) { }
    }

    private static bool ProbeDirWritable(string dir)
    {
        string probe = Path.Combine(
            dir,
            $".vst-write-probe-{Environment.ProcessId}-{Environment.CurrentManagedThreadId}-{Guid.NewGuid():N}.tmp");
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            TryDelete(probe);
        }
    }

    private static void Publish(string temp, string final, string cacheDir)
    {
        try
        {
            File.Move(temp, final, overwrite: false);
        }
        catch (IOException)
        {
            if (!File.Exists(final))
                InvalidateWritableCache(cacheDir);
            TryDelete(temp);
        }
        catch (UnauthorizedAccessException)
        {
            InvalidateWritableCache(cacheDir);
            TryDelete(temp);
        }
    }

    private static void PruneStem(string cacheDir, string stem, string? ownerTag, string keep)
    {
        string prefix = Prefix(stem, ownerTag);
        string fullKeep = Path.GetFullPath(keep);
        try
        {
            foreach (string old in Directory.GetFiles(cacheDir, prefix + "*.onnx"))
                if (!string.Equals(Path.GetFullPath(old), fullKeep, PathComparison))
                    TryDelete(old);

            DateTime cutoff = DateTime.UtcNow - AbandonedTempAge;
            foreach (string temp in Directory.GetFiles(cacheDir, prefix + "*.tmp"))
                if (File.GetLastWriteTimeUtc(temp) < cutoff)
                    TryDelete(temp);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryTouch(string path)
    {
        string fullPath = Path.GetFullPath(path);
        long nowTicks = DateTime.UtcNow.Ticks;
        if (LastTouchedTicks.TryGetValue(fullPath, out long prevTicks)
            && (nowTicks - prevTicks) < TouchThrottleTicks)
        {
            return;
        }

        LastTouchedTicks[fullPath] = nowTicks;
        try { File.SetLastWriteTimeUtc(fullPath, new DateTime(nowTicks, DateTimeKind.Utc)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            LastTouchedTicks.TryRemove(Path.GetFullPath(path), out _);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
