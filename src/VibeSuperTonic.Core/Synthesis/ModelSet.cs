using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using VibeSuperTonic.Core.Models;

namespace VibeSuperTonic.Core.Synthesis;

/// <summary>
/// Identity of the ONNX weights a measurement was taken against.
///
/// <para><b>Why it is a staleness trigger.</b> A benchmark profile is a property
/// of <em>this model set</em>, not only of this machine. Swapping the weights
/// changes the cost curve, and a thread count measured against one set and applied
/// to another is an extrapolation nobody performed — the same class of mistake as
/// applying another machine's profile, and less obvious because the folder looks
/// unchanged.</para>
///
/// <para><b>Shared by both platforms as of 2026-08-19.</b> It lived in the Linux
/// daemon beside the <c>/proc</c> readers, which is where it was written rather
/// than where it belongs: there is no platform in it, and the two products index
/// the same <c>models/onnx</c> layout. Two implementations would let Windows and
/// Linux disagree about whether the models had changed — for the same folder.</para>
/// </summary>
public static class ModelSet
{
    private const int MaxCacheEntries = 256;

    private readonly record struct CacheKey(string CanonicalRoot, string DescriptorKey, string VoiceId);

    private readonly record struct WatchedFile(string Path, long Length, long WriteTicks);

    private sealed record CachedFingerprint(
        string Fingerprint,
        long DirWriteTicksHash,
        string[] Dirs,
        WatchedFile[] Files);

    private static readonly ConcurrentDictionary<CacheKey, CachedFingerprint> FingerprintCache = new();

    /// <summary>
    /// Clear the in-process mtime fingerprint cache (e.g. after model install/uninstall or in tests).
    /// </summary>
    public static void InvalidateFingerprintCache() => FingerprintCache.Clear();
    /// <summary>
    /// A short fingerprint of the ONNX files under <paramref name="modelsRoot"/>.
    ///
    /// <para>Names and sizes only — deliberately not mtimes and not content
    /// hashes. A portable folder copied to another machine gets new timestamps and
    /// the same models, and treating that as a model change would invalidate every
    /// profile the moment it travelled; the machine id is what catches the copy,
    /// and it catches it for the right reason. Hashing 380 MB of weights would
    /// answer the same question at a cost paid on every daemon start and every
    /// SAPI activation.</para>
    ///
    /// <para>Returns <c>"none"</c> when there is nothing to fingerprint and
    /// <c>"unknown"</c> when the directory cannot be read. Both are stable values
    /// that compare equal to themselves, so a machine with no models does not
    /// thrash between "stale" and "fresh" — it simply never matches a profile
    /// measured against real weights.</para>
    /// </summary>
    public static string Fingerprint(string modelsRoot) =>
        FingerprintFor(modelsRoot, EngineCapabilities.Supertonic);

    /// <summary>
    /// Engine-aware model fingerprint for multi-engine benchmark profiles.
    /// </summary>
    public static string FingerprintFor(string modelsRoot, VoiceEngine engine, string? voiceId = null)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot)) return "none";
        var desc = EngineCapabilities.ForOrNull(engine);
        return desc is not null ? FingerprintFor(modelsRoot, desc, voiceId) : "none";
    }

    /// <summary>
    /// Descriptor-driven model fingerprint for multi-engine benchmark profiles.
    /// Derives the target directory solely from <see cref="EngineDescriptor.OnnxFolderName"/>,
    /// <see cref="EngineDescriptor.StoreFolderName"/>, and <see cref="EngineDescriptor.StoreLayout"/>.
    /// </summary>
    public static string FingerprintFor(string modelsRoot, EngineDescriptor desc, string? voiceId = null)
    {
        ArgumentNullException.ThrowIfNull(desc);
        if (string.IsNullOrWhiteSpace(modelsRoot)) return "none";

        string folder = !string.IsNullOrWhiteSpace(desc.OnnxFolderName)
            ? desc.OnnxFolderName
            : desc.StoreFolderName;
        if (string.IsNullOrWhiteSpace(folder)) return "none";

        string baseDir = Path.Combine(modelsRoot, folder);
        string targetDir = desc.StoreLayout == VoiceStoreLayout.PerVoiceSubdir
            ? ResolvePerVoiceDir(baseDir, voiceId)
            : baseDir;

        string canonicalRoot;
        try { canonicalRoot = Path.GetFullPath(modelsRoot); }
        catch { canonicalRoot = modelsRoot; }

        var key = new CacheKey(canonicalRoot, desc.Key, voiceId ?? "");
        if (TryGetCachedFingerprint(key, targetDir, out string cached))
            return cached;

        var computed = ComputeFingerprintWithStamp(targetDir);
        if (computed.Fingerprint != "unknown")
        {
            if (FingerprintCache.Count >= MaxCacheEntries)
                FingerprintCache.Clear();
            FingerprintCache[key] = computed;
        }
        return computed.Fingerprint;
    }

    private static bool TryGetCachedFingerprint(CacheKey key, string targetDir, out string fingerprint)
    {
        fingerprint = "";
        if (!FingerprintCache.TryGetValue(key, out var entry))
            return false;

        try
        {
            bool exists = Directory.Exists(targetDir);
            if (!exists)
            {
                if (entry.Dirs.Length == 0)
                {
                    fingerprint = entry.Fingerprint;
                    return true;
                }
                return false;
            }

            if (entry.Dirs.Length == 0)
                return false;

            long dirHash = ComputeDirWriteTicksHash(entry.Dirs, out bool allExist);
            if (!allExist || dirHash != entry.DirWriteTicksHash)
                return false;

            foreach (var wf in entry.Files)
            {
                var fi = new FileInfo(wf.Path);
                if (!fi.Exists || fi.Length != wf.Length || fi.LastWriteTimeUtc.Ticks != wf.WriteTicks)
                    return false;
            }

            fingerprint = entry.Fingerprint;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static long ComputeDirWriteTicksHash(string[] dirs, out bool allExist)
    {
        long h = 17;
        for (int i = 0; i < dirs.Length; i++)
        {
            var di = new DirectoryInfo(dirs[i]);
            if (!di.Exists)
            {
                allExist = false;
                return 0;
            }
            h = unchecked(h * 31 + di.LastWriteTimeUtc.Ticks);
        }
        allExist = true;
        return h;
    }

    private static CachedFingerprint ComputeFingerprintWithStamp(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
                return new CachedFingerprint("none", 0, [], []);

            var dirList = new List<string> { dir };
            foreach (string sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories))
                dirList.Add(sub);
            string[] dirs = dirList.ToArray();
            long dirHash = ComputeDirWriteTicksHash(dirs, out bool allExist);
            if (!allExist)
                return new CachedFingerprint("unknown", 0, [], []);

            var entries = new List<string>();
            var watched = new List<WatchedFile>();
            foreach (string file in Directory.EnumerateFiles(dir, "*.onnx", SearchOption.AllDirectories))
            {
                // Skip cached ORT-optimized copies if a caller placed them alongside models.
                string name = Path.GetFileName(file);
                if (name.Contains(".optimized-", StringComparison.OrdinalIgnoreCase)) continue;
                var fi = new FileInfo(file);
                long len = fi.Length;
                entries.Add($"{name}:{len}");
                watched.Add(new WatchedFile(file, len, fi.LastWriteTimeUtc.Ticks));
            }

            if (entries.Count == 0)
                return new CachedFingerprint("none", dirHash, dirs, []);

            // Ordinal sort so the fingerprint does not depend on directory
            // enumeration order, which differs between filesystems and therefore
            // between the two platforms reading the same USB stick.
            entries.Sort(StringComparer.Ordinal);
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', entries)));
            string fp = Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
            return new CachedFingerprint(fp, dirHash, dirs, watched.ToArray());
        }
        catch
        {
            return new CachedFingerprint("unknown", 0, [], []);
        }
    }

    private static string ResolvePerVoiceDir(string storeRoot, string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return storeRoot;
        string name = VoiceId.Parse(voiceId).Bare;
        if (!StorePath.IsSafeVoiceId(name)) return storeRoot;
        string? voiceDir = StorePath.Under(storeRoot, name);
        return voiceDir is not null && Directory.Exists(voiceDir) ? voiceDir : storeRoot;
    }
}
