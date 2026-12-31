using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Phonon;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// O(1) mtime-cached discovery of installed Phonon 31M models and voice prompts
/// under <c>models/phonon/</c>.
///
/// <para>Layout:</para>
/// <code>
///     models/phonon/model_int8.onnx + model_int8.onnx_data   (default INT8)
///                  /model.onnx      + model.onnx_data        (optional FP32)
///                  /mimi_decoder.onnx + mimi_decoder.onnx_data
///                  /tokenizer.json
///                  /voices/&lt;voiceId&gt;.bin
/// </code>
///
/// <para>Follows <see cref="PiperVoiceStore"/>'s stamp-caching pattern: one fast
/// metadata stamp check per lookup, automatic invalidation when files land or vanish,
/// and explicit <see cref="Invalidate"/> on install/remove.</para>
/// </summary>
public sealed class PhononVoiceStore
{
    public const string FolderName = PhononAssets.FolderName;

    private readonly string _modelsRoot;
    private readonly string _root;
    private readonly string _voicesDir;
    private readonly bool _requireExternalData;
    private readonly object _gate = new();

    private Dictionary<string, string> _voices = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasInt8;
    private bool _hasFp32;
    private long _stamp = long.MinValue;
    private bool _everScanned;
    private int _scanCount;

    public PhononVoiceStore(string modelsRoot, bool requireExternalData = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        _root = PhononAssets.DirectoryFor(modelsRoot);
        _voicesDir = PhononAssets.VoicesDirectoryFor(modelsRoot);
        _requireExternalData = requireExternalData;
    }

    public string ModelsRoot => _modelsRoot;
    public string Root => _root;
    public string VoicesDir => _voicesDir;
    internal int ScanCount => Volatile.Read(ref _scanCount);

    public bool HasInt8Model
    {
        get { Rescan(); lock (_gate) return _hasInt8; }
    }

    public bool HasFp32Model
    {
        get { Rescan(); lock (_gate) return _hasFp32; }
    }

    public bool HasAnyModel
    {
        get { Rescan(); lock (_gate) return _hasInt8 || _hasFp32; }
    }

    /// <summary>Ordered installed Phonon voice IDs (empty if no complete shared model exists).</summary>
    public IReadOnlyList<string> Voices
    {
        get
        {
            Rescan();
            lock (_gate)
            {
                if (!_hasInt8 && !_hasFp32)
                    return Array.Empty<string>();
                return _voices.Keys.OrderBy(v => v, StringComparer.Ordinal).ToArray();
            }
        }
    }

    /// <summary>True when shared Phonon weights AND <paramref name="voiceId"/>'s prompt file are installed.</summary>
    public bool HasVoice(string? voiceId) => VoicePath(voiceId) is not null;

    /// <summary>Full path to <paramref name="voiceId"/>'s <c>.bin</c> file, or null if absent or shared model is incomplete.</summary>
    public string? VoicePath(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return null;
        string bare = VoiceId.Parse(voiceId).Bare;
        if (!StorePath.IsSafeVoiceId(bare)) return null;

        Rescan();
        lock (_gate)
        {
            if (!_hasInt8 && !_hasFp32) return null;
            return _voices.GetValueOrDefault(bare);
        }
    }

    /// <summary>
    /// Resolve the effective precision (<c>"int8"</c> or <c>"fp32"</c>) to load given a
    /// user preference and what is actually installed on disk.
    /// Defaults to <c>"int8"</c>; honours <c>"fp32"</c> when FP32 weights are installed,
    /// falling back gracefully to whichever precision is available so a global precision
    /// toggle never breaks a single-precision install.
    /// </summary>
    public string? ResolveEffectivePrecision(string? requestedPrecision)
    {
        Rescan();
        lock (_gate)
        {
            if (!_hasInt8 && !_hasFp32) return null;

            string preferred = EngineCapabilities.Phonon.ResolvePrecision(requestedPrecision);
            if (string.Equals(preferred, EngineCapabilities.PrecisionFp32, StringComparison.OrdinalIgnoreCase))
                return _hasFp32 ? EngineCapabilities.PrecisionFp32 : EngineCapabilities.PrecisionInt8;

            return _hasInt8 ? EngineCapabilities.PrecisionInt8 : EngineCapabilities.PrecisionFp32;
        }
    }

    /// <summary>Build <see cref="PhononModelPaths"/> for the resolved installed precision, or null when not installed.</summary>
    public PhononModelPaths? ResolveModelPaths(string? requestedPrecision)
    {
        string? effective = ResolveEffectivePrecision(requestedPrecision);
        if (effective is null) return null;

        bool fp32 = string.Equals(effective, EngineCapabilities.PrecisionFp32, StringComparison.OrdinalIgnoreCase);
        string lmPath = fp32
            ? PhononAssets.Fp32ModelPathFor(_modelsRoot)
            : PhononAssets.Int8ModelPathFor(_modelsRoot);

        return new PhononModelPaths(
            LmModelPath: lmPath,
            MimiDecoderPath: PhononAssets.MimiDecoderPathFor(_modelsRoot),
            TokenizerPath: PhononAssets.TokenizerPathFor(_modelsRoot),
            VoicesDirectory: _voicesDir,
            Precision: effective,
            OptCacheDir: OptCacheManager.CacheDirectoryFor(_modelsRoot));
    }

    /// <summary>Force a full rescan on the next query (called after install/remove).</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _everScanned = false;
            _stamp = long.MinValue;
        }
    }

    private void Rescan()
    {
        long stamp;
        try
        {
            stamp = ComputeStoreStamp();
        }
        catch
        {
            return;
        }

        lock (_gate)
        {
            if (_everScanned && stamp == _stamp)
                return;

            bool hasInt8 = false;
            bool hasFp32 = false;
            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                if (Directory.Exists(_root))
                {
                    hasInt8 = PhononAssets.HasPrecisionAssets(_modelsRoot, EngineCapabilities.PrecisionInt8, _requireExternalData);
                    hasFp32 = PhononAssets.HasPrecisionAssets(_modelsRoot, EngineCapabilities.PrecisionFp32, _requireExternalData);

                    if (Directory.Exists(_voicesDir))
                    {
                        foreach (string file in Directory.EnumerateFiles(_voicesDir, "*.bin", SearchOption.TopDirectoryOnly))
                        {
                            string id = Path.GetFileNameWithoutExtension(file);
                            if (!StorePath.IsSafeVoiceId(id) || id.Length != id.Trim().Length) continue;
                            found[id] = file;
                        }
                    }
                }
            }
            catch
            {
                _everScanned = false;
                return;
            }

            _hasInt8 = hasInt8;
            _hasFp32 = hasFp32;
            _voices = found;
            _stamp = stamp;
            _everScanned = true;
            Interlocked.Increment(ref _scanCount);
        }
    }

    private long ComputeStoreStamp()
    {
        if (!Directory.Exists(_root))
            return long.MinValue;

        long h = 17;
        h = Mix(h, Directory.GetLastWriteTimeUtc(_root).Ticks);

        // Fold required model asset existence/size/mtime so adding or removing FP32/INT8
        // or external .onnx_data files invalidates immediately even on coarse filesystems.
        h = MixFile(h, PhononAssets.Int8ModelPathFor(_modelsRoot));
        h = MixFile(h, PhononAssets.Int8ModelDataPathFor(_modelsRoot));
        h = MixFile(h, PhononAssets.Fp32ModelPathFor(_modelsRoot));
        h = MixFile(h, PhononAssets.Fp32ModelDataPathFor(_modelsRoot));
        h = MixFile(h, PhononAssets.MimiDecoderPathFor(_modelsRoot));
        h = MixFile(h, PhononAssets.MimiDecoderDataPathFor(_modelsRoot));
        h = MixFile(h, PhononAssets.TokenizerPathFor(_modelsRoot));

        if (Directory.Exists(_voicesDir))
        {
            h = Mix(h, 1);
            h = Mix(h, Directory.GetLastWriteTimeUtc(_voicesDir).Ticks);
            // Fast O(1)-stat check: fold directory mtime + order-independent filename hashes (no per-file stat syscalls).
            h = Mix(h, FoldFileNameHashes(
                Directory.EnumerateFiles(_voicesDir, "*.bin", SearchOption.TopDirectoryOnly)
                    .Select(static file => Path.GetFileName(file))));
        }
        else
        {
            h = Mix(h, 0);
        }

        return h;
    }

    internal static long FoldFileNameHashes(IEnumerable<string> names)
    {
        long xor = 0, sum = 0;
        int count = 0;
        foreach (string name in names)
        {
            count++;
            long fh = StringComparer.Ordinal.GetHashCode(name);
            xor ^= fh;
            sum = unchecked(sum + fh);
        }
        long h = 17;
        h = Mix(h, count);
        h = Mix(h, xor);
        return Mix(h, sum);
    }

    private static long MixFile(long hash, string path)
    {
        if (!File.Exists(path))
            return Mix(hash, 0);
        var fi = new FileInfo(path);
        hash = Mix(hash, 1);
        hash = Mix(hash, fi.Length);
        return Mix(hash, fi.LastWriteTimeUtc.Ticks);
    }

    private static long Mix(long h, long value) => unchecked(h * 31 + value);
}
