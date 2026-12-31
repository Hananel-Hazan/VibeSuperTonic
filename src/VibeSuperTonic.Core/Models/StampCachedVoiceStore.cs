using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Core.Models;

/// <summary>
/// Immutable point-in-time snapshot of an engine's on-disk voice store, produced by
/// <see cref="StampCachedVoiceStore"/>.
/// </summary>
public sealed record VoiceStoreSnapshot(
    long StampHash,
    long Generation,
    bool HasModel,
    IReadOnlyList<string> InstalledVoices,
    IReadOnlyDictionary<string, string> VoicePaths,
    IReadOnlyList<string> RawVoiceIds);

/// <summary>
/// Descriptor-driven, order-independent stamp-cached voice store for any engine in
/// <see cref="EngineCapabilities"/>.
///
/// <para>Drives all discovery purely from <see cref="EngineDescriptor"/> metadata
/// (<see cref="EngineDescriptor.StoreLayout"/>, <see cref="EngineDescriptor.StoreFolderName"/>,
/// <see cref="EngineDescriptor.OnnxFolderName"/>, <see cref="EngineDescriptor.VoiceFilePatterns"/>,
/// <see cref="EngineDescriptor.RequiredOnnxAssets"/>, <see cref="EngineDescriptor.LegacySyntheticMarkers"/>,
/// <see cref="EngineDescriptor.AssetStampPaths"/>, and <see cref="EngineDescriptor.ValidateEngineAssets"/>)
/// with zero per-engine switch statements.</para>
///
/// <para>Uses an order-independent commutative hash (<c>xor + sum</c> over
/// <c>(Path, LastWriteTimeUtc.Ticks, Length)</c>) so differing filesystem enumeration
/// orders never invalidate caches. Never throws on missing, unreadable, or vanishing
/// directories.</para>
/// </summary>
public sealed class StampCachedVoiceStore
{
    private readonly string _modelsRoot;
    private readonly EngineDescriptor _descriptor;
    private readonly Func<string, bool>? _assetValidatorOverride;
    private readonly object _gate = new();

    private long _stamp = long.MinValue;
    private bool _everScanned;
    private long _generation;
    private int _scanCount;
    private VoiceStoreSnapshot? _cached;

    public StampCachedVoiceStore(
        string modelsRoot,
        EngineDescriptor descriptor,
        Func<string, bool>? assetValidatorOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        ArgumentNullException.ThrowIfNull(descriptor);

        _modelsRoot = modelsRoot;
        _descriptor = descriptor;
        _assetValidatorOverride = assetValidatorOverride;

        StoreRoot = string.IsNullOrWhiteSpace(descriptor.StoreFolderName)
            ? modelsRoot
            : Path.Combine(modelsRoot, descriptor.StoreFolderName);

        OnnxRoot = string.IsNullOrWhiteSpace(descriptor.OnnxFolderName)
            ? StoreRoot
            : Path.Combine(modelsRoot, descriptor.OnnxFolderName);

        VoicesRoot = descriptor.StoreLayout switch
        {
            VoiceStoreLayout.VoicesSubdir => Path.Combine(StoreRoot, "voices"),
            _ => StoreRoot,
        };
    }

    public string ModelsRoot => _modelsRoot;
    public EngineDescriptor Descriptor => _descriptor;
    public string StoreRoot { get; }
    public string OnnxRoot { get; }
    public string VoicesRoot { get; }

    public int ScanCount => Volatile.Read(ref _scanCount);

    public long Generation
    {
        get
        {
            lock (_gate) return _generation;
        }
    }

    public long StampHash
    {
        get
        {
            lock (_gate) return _stamp;
        }
    }

    public bool HasModel => Snapshot().HasModel;

    public IReadOnlyList<string> Voices => Snapshot().InstalledVoices;

    public bool HasVoice(string? voiceId) => VoicePath(voiceId) is not null;

    public string? VoicePath(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return null;
        string bare = VoiceId.Parse(voiceId).Bare;
        if (!StorePath.IsSafeVoiceId(bare) || bare.Length != bare.Trim().Length)
            return null;

        var snap = Snapshot();
        if (!snap.HasModel) return null;
        return snap.VoicePaths.TryGetValue(bare, out string? path) ? path : null;
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _everScanned = false;
            _stamp = long.MinValue;
        }
    }

    public VoiceStoreSnapshot Snapshot()
    {
        long stamp = ComputeStampSafe();
        lock (_gate)
        {
            if (_everScanned && _cached is not null && stamp == _stamp)
                return _cached;

            var rebuilt = ScanStore(stamp, _generation + 1);
            _stamp = stamp;
            _everScanned = true;
            _generation = rebuilt.Generation;
            _cached = rebuilt;
            Interlocked.Increment(ref _scanCount);
            return rebuilt;
        }
    }

    private VoiceStoreSnapshot ScanStore(long stamp, long nextGeneration)
    {
        bool hasModel = false;
        var voicePaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rawIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            switch (_descriptor.StoreLayout)
            {
                case VoiceStoreLayout.FlatStylesWithOnnx:
                    hasModel = EvaluateAssetsReady();
                    ScanVoiceDirectory(VoicesRoot, voicePaths, rawIds);
                    break;

                case VoiceStoreLayout.PerVoiceSubdir:
                    hasModel = ScanPerVoiceSubdirs(StoreRoot, voicePaths, rawIds);
                    break;

                case VoiceStoreLayout.VoicesSubdir:
                default:
                    hasModel = EvaluateAssetsReady();
                    ScanVoiceDirectory(VoicesRoot, voicePaths, rawIds);
                    break;
            }
        }
        catch
        {
            // Never throw on unreadable/vanishing directories.
        }

        string[] sortedRaw = rawIds.Count == 0
            ? Array.Empty<string>()
            : rawIds.OrderBy(id => id, StringComparer.Ordinal).ToArray();

        if (!hasModel)
        {
            return new VoiceStoreSnapshot(
                StampHash: stamp,
                Generation: nextGeneration,
                HasModel: false,
                InstalledVoices: Array.Empty<string>(),
                VoicePaths: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                RawVoiceIds: sortedRaw);
        }

        string[] sortedInstalled = voicePaths.Count == 0
            ? Array.Empty<string>()
            : voicePaths.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray();

        return new VoiceStoreSnapshot(
            StampHash: stamp,
            Generation: nextGeneration,
            HasModel: true,
            InstalledVoices: sortedInstalled,
            VoicePaths: voicePaths,
            RawVoiceIds: sortedRaw);
    }

    private bool EvaluateAssetsReady()
    {
        try
        {
            var validator = _assetValidatorOverride ?? _descriptor.ValidateEngineAssets;

            if (_descriptor.StoreLayout == VoiceStoreLayout.FlatStylesWithOnnx)
            {
                if (validator is not null)
                    return validator(_modelsRoot);

                var required = _descriptor.RequiredOnnxAssets;
                if (required is { Count: > 0 })
                {
                    if (!TryResolveExistingDirectory(OnnxRoot, out _)) return false;
                    foreach (string req in required)
                    {
                        if (!TryResolveExistingFile(Path.Combine(OnnxRoot, req), out _))
                            return false;
                    }
                    return true;
                }

                return HasAnyOnnxFile(OnnxRoot);
            }

            // VoicesSubdir
            var markers = _descriptor.LegacySyntheticMarkers;
            if (markers is { Count: > 0 })
            {
                if (!TryResolveExistingDirectory(OnnxRoot, out _)) return false;
                if (!HasAnyOnnxFile(OnnxRoot)) return false;

                bool hasRealMarker = false;
                foreach (string marker in markers)
                {
                    if (TryResolveExistingFile(Path.Combine(OnnxRoot, marker), out _))
                    {
                        hasRealMarker = true;
                        break;
                    }
                }

                if (hasRealMarker && validator is not null)
                    return validator(_modelsRoot);

                return true;
            }

            if (validator is not null)
                return validator(_modelsRoot);

            var onnxRequired = _descriptor.RequiredOnnxAssets;
            if (onnxRequired is { Count: > 0 })
            {
                if (!TryResolveExistingDirectory(OnnxRoot, out _)) return false;
                foreach (string req in onnxRequired)
                {
                    if (!TryResolveExistingFile(Path.Combine(OnnxRoot, req), out _))
                        return false;
                }
                return true;
            }

            return !string.IsNullOrWhiteSpace(_descriptor.OnnxFolderName)
                ? TryResolveExistingDirectory(OnnxRoot, out _)
                : TryResolveExistingDirectory(VoicesRoot, out _);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasAnyOnnxFile(string dir)
    {
        try
        {
            return TryResolveExistingDirectory(dir, out _)
                   && Directory.EnumerateFiles(dir, "*.onnx", SearchOption.TopDirectoryOnly)
                       .Any(file => TryResolveExistingFile(file, out _));
        }
        catch { return false; }
    }

    private void ScanVoiceDirectory(
        string voicesDir,
        Dictionary<string, string> voicePaths,
        HashSet<string> rawIds)
    {
        if (!TryResolveExistingDirectory(voicesDir, out _)) return;

        IReadOnlyList<string> patterns = _descriptor.VoiceFilePatterns is { Count: > 0 } configured
            ? configured
            : ["*"];

        foreach (string pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            try
            {
                foreach (string file in Directory.EnumerateFiles(voicesDir, pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (!TryResolveExistingFile(file, out _)) continue;
                        string id = Path.GetFileNameWithoutExtension(file);
                        if (!IsValidVoiceId(id)) continue;
                        if (StorePath.Under(voicesDir, Path.GetFileName(file)) is not { } safePath) continue;

                        rawIds.Add(id);
                        voicePaths.TryAdd(id, safePath);
                    }
                    catch { /* vanished mid-scan */ }
                }
            }
            catch { /* unreadable pattern */ }
        }
    }

    private static bool ScanPerVoiceSubdirs(
        string storeDir,
        Dictionary<string, string> voicePaths,
        HashSet<string> rawIds)
    {
        if (!TryResolveExistingDirectory(storeDir, out _)) return false;

        foreach (string sub in Directory.EnumerateDirectories(storeDir))
        {
            try
            {
                if (!TryResolveExistingDirectory(sub, out _)) continue;
                string id = Path.GetFileName(sub);
                if (!IsValidVoiceId(id)) continue;

                rawIds.Add(id);
                string onnx = Path.Combine(sub, id + ".onnx");
                if (TryResolveExistingFile(onnx, out _) && TryResolveExistingFile(onnx + ".json", out _))
                    voicePaths[id] = onnx;
            }
            catch { /* vanished mid-scan */ }
        }

        return voicePaths.Count > 0;
    }

    private long ComputeStampSafe()
    {
        try
        {
            var acc = new OrderIndependentStamp();

            switch (_descriptor.StoreLayout)
            {
                case VoiceStoreLayout.FlatStylesWithOnnx:
                    FoldDirectoryAndFiles(ref acc, "onnx-dir", OnnxRoot, "*.onnx");
                    foreach (string req in _descriptor.RequiredOnnxAssets ?? [])
                        FoldFile(ref acc, "req:" + req, Path.Combine(OnnxRoot, req));
                    FoldVoiceDirectory(ref acc, "voices-dir", VoicesRoot);
                    break;

                case VoiceStoreLayout.PerVoiceSubdir:
                    FoldPerVoiceSubdirs(ref acc, StoreRoot);
                    break;

                case VoiceStoreLayout.VoicesSubdir:
                default:
                    FoldDirectoryAndFiles(ref acc, "onnx-dir", OnnxRoot, "*.onnx");
                    foreach (string req in _descriptor.RequiredOnnxAssets ?? [])
                        FoldFile(ref acc, "req:" + req, Path.Combine(OnnxRoot, req));
                    foreach (string rel in _descriptor.AssetStampPaths ?? [])
                    {
                        if (StorePath.Under(OnnxRoot, rel) is { } assetPath)
                            FoldPath(ref acc, "asset:" + rel, assetPath);
                    }
                    FoldVoiceDirectory(ref acc, "voices-dir", VoicesRoot);
                    break;
            }

            return acc.Finish();
        }
        catch
        {
            return long.MinValue;
        }
    }

    private void FoldVoiceDirectory(ref OrderIndependentStamp acc, string tag, string dir)
    {
        if (!TryResolveExistingDirectory(dir, out var di) || di is null)
        {
            acc.Add(tag + ":missing", 0, -1);
            return;
        }

        try
        {
            acc.Add(tag, di.LastWriteTimeUtc.Ticks, 0);
        }
        catch { return; }

        IReadOnlyList<string> patterns = _descriptor.VoiceFilePatterns is { Count: > 0 } configured
            ? configured
            : ["*"];

        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (string pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (TryResolveExistingFile(file, out var resolved) && resolved is not null)
                        {
                            string fileName = Path.GetFileName(file);
                            if (seenFiles.Add(fileName))
                                acc.Add(tag + ":v:" + fileName, resolved.LastWriteTimeUtc.Ticks, resolved.Length);
                        }
                    }
                    catch { /* vanished mid-scan */ }
                }
            }
            catch { }
        }
    }

    private static void FoldDirectoryAndFiles(
        ref OrderIndependentStamp acc,
        string tag,
        string dir,
        string searchPattern)
    {
        if (!TryResolveExistingDirectory(dir, out var di) || di is null)
        {
            acc.Add(tag + ":missing", 0, -1);
            return;
        }

        try
        {
            acc.Add(tag, di.LastWriteTimeUtc.Ticks, 0);

            foreach (string file in Directory.EnumerateFiles(dir, searchPattern, SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (TryResolveExistingFile(file, out var resolved) && resolved is not null)
                        acc.Add(tag + ":" + Path.GetFileName(file), resolved.LastWriteTimeUtc.Ticks, resolved.Length);
                }
                catch { }
            }
        }
        catch { }
    }

    private static void FoldPerVoiceSubdirs(ref OrderIndependentStamp acc, string storeDir)
    {
        if (!TryResolveExistingDirectory(storeDir, out var rootInfo) || rootInfo is null)
        {
            acc.Add("pervoice:missing", 0, -1);
            return;
        }

        try
        {
            acc.Add("pervoice:root", rootInfo.LastWriteTimeUtc.Ticks, 0);

            foreach (string sub in Directory.EnumerateDirectories(storeDir))
            {
                try
                {
                    if (!TryResolveExistingDirectory(sub, out var di) || di is null) continue;
                    string id = Path.GetFileName(sub);
                    if (!IsValidVoiceId(id)) continue;

                    acc.Add("pv:dir:" + id, di.LastWriteTimeUtc.Ticks, 0);
                    FoldFile(ref acc, "pv:onnx:" + id, Path.Combine(sub, id + ".onnx"));
                    FoldFile(ref acc, "pv:cfg:" + id, Path.Combine(sub, id + ".onnx.json"));
                }
                catch { }
            }
        }
        catch { }
    }

    private static void FoldFile(ref OrderIndependentStamp acc, string key, string path)
    {
        try
        {
            if (TryResolveExistingFile(path, out var fi) && fi is not null)
                acc.Add(key, fi.LastWriteTimeUtc.Ticks, fi.Length);
        }
        catch { }
    }

    private static void FoldPath(ref OrderIndependentStamp acc, string key, string path)
    {
        try
        {
            if (TryResolveExistingDirectory(path, out var di) && di is not null)
            {
                acc.Add(key + ":dir", di.LastWriteTimeUtc.Ticks, 0);
                return;
            }

            if (TryResolveExistingFile(path, out var fi) && fi is not null)
                acc.Add(key, fi.LastWriteTimeUtc.Ticks, fi.Length);
        }
        catch { }
    }

    private static bool TryResolveExistingFile(string path, out FileInfo? resolvedInfo)
    {
        resolvedInfo = null;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
                return false;

            if (fi.LinkTarget is null)
            {
                resolvedInfo = fi;
                return true;
            }

            FileSystemInfo? target = fi.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not { Exists: true })
                return false;

            var targetFile = target as FileInfo ?? new FileInfo(target.FullName);
            if (!targetFile.Exists)
                return false;

            resolvedInfo = targetFile;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryResolveExistingDirectory(string path, out DirectoryInfo? resolvedInfo)
    {
        resolvedInfo = null;
        try
        {
            var di = new DirectoryInfo(path);
            if (!di.Exists)
                return false;

            if (di.LinkTarget is null)
            {
                resolvedInfo = di;
                return true;
            }

            FileSystemInfo? target = di.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not { Exists: true })
                return false;

            var targetDir = target as DirectoryInfo ?? new DirectoryInfo(target.FullName);
            if (!targetDir.Exists)
                return false;

            resolvedInfo = targetDir;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidVoiceId(string? id) =>
        !string.IsNullOrEmpty(id)
        && id.Length == id.Trim().Length
        && StorePath.IsSafeVoiceId(id);

    private struct OrderIndependentStamp
    {
        private int _count;
        private long _xor;
        private long _sum;

        public void Add(string key, long ticks, long length)
        {
            long eh = EntryHash(key, ticks, length);
            _count++;
            _xor ^= eh;
            _sum = unchecked(_sum + eh);
        }

        public readonly long Finish()
        {
            long h = 17;
            h = unchecked(h * 31 + _count);
            h = unchecked(h * 31 + _xor);
            h = unchecked(h * 31 + _sum);
            return h;
        }

        private static long EntryHash(string key, long ticks, long length)
        {
            ulong h = 14695981039346656037UL;
            foreach (char c in key)
            {
                h ^= c;
                h *= 1099511628211UL;
            }
            h ^= (ulong)ticks;
            h *= 1099511628211UL;
            h ^= (ulong)length;
            h *= 1099511628211UL;

            // SplitMix64 finalizer so similar entries cannot cancel out under XOR/sum.
            h ^= h >> 30;
            h *= 0xbf58476d1ce4e5b9UL;
            h ^= h >> 27;
            h *= 0x94d049bb133111ebUL;
            h ^= h >> 31;
            return unchecked((long)h);
        }
    }
}
