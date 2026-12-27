using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// O(1) directory-mtime-cached discovery of installed Kokoro 82M ONNX models
/// (<c>models/kokoro/model.onnx</c>, <c>models/kokoro/model_quantized.onnx</c>) and
/// per-voice style packs (<c>models/kokoro/voices/&lt;voiceId&gt;.bin</c>).
///
/// <para>Follows <see cref="PiperVoiceStore"/>'s exact caching discipline: one fast
/// metadata stamp per lookup, automatic refresh when files land on disk, and
/// explicit <see cref="Invalidate"/> on install/remove.</para>
/// </summary>
public sealed class KokoroVoiceStore
{
    public const string FolderName = KokoroAssets.StoreFolderName;

    private readonly string _modelsRoot;
    private readonly string _root;
    private readonly string _voicesRoot;
    private readonly string _lexiconsRoot;
    private readonly object _gate = new();

    private Dictionary<string, string> _voices = new(StringComparer.OrdinalIgnoreCase);
    private string? _fp32ModelPath;
    private string? _int8ModelPath;
    private long _stamp = long.MinValue;
    private bool _everScanned;

    public KokoroVoiceStore(string modelsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        _root = KokoroAssets.DirectoryFor(modelsRoot);
        _voicesRoot = KokoroAssets.VoicesDirectoryFor(modelsRoot);
        _lexiconsRoot = KokoroAssets.LexiconsDirectoryFor(modelsRoot);
    }

    public string ModelsRoot => _modelsRoot;
    public string Root => _root;
    public string VoicesRoot => _voicesRoot;
    public string LexiconsRoot => _lexiconsRoot;

    /// <summary>Installed Kokoro bare voice ids (sorted). Empty when no Kokoro ONNX model is present.</summary>
    public IReadOnlyList<string> Voices
    {
        get
        {
            Rescan();
            lock (_gate)
            {
                if (_fp32ModelPath is null && _int8ModelPath is null)
                    return Array.Empty<string>();
                return _voices.Keys.OrderBy(v => v, StringComparer.Ordinal).ToArray();
            }
        }
    }

    /// <summary>True when at least one Kokoro ONNX model (<c>fp32</c> or <c>int8</c>) is present on disk.</summary>
    public bool HasAnyModel
    {
        get
        {
            Rescan();
            lock (_gate) return _fp32ModelPath is not null || _int8ModelPath is not null;
        }
    }

    /// <summary>True when the FP32 Kokoro model (<c>model.onnx</c>) is installed.</summary>
    public bool HasFp32Model
    {
        get
        {
            Rescan();
            lock (_gate) return _fp32ModelPath is not null;
        }
    }

    /// <summary>True when the INT8 Kokoro model (<c>model_quantized.onnx</c>) is installed.</summary>
    public bool HasInt8Model
    {
        get
        {
            Rescan();
            lock (_gate) return _int8ModelPath is not null;
        }
    }

    /// <summary>
    /// Full path to <c>models/kokoro/voices/&lt;voiceId&gt;.bin</c> when both that voice
    /// pack AND at least one Kokoro ONNX model exist on disk; otherwise <c>null</c>.
    /// </summary>
    public string? VoicePath(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return null;
        string bare = VoiceId.Parse(voiceId).Bare;
        if (!StorePath.IsSafeVoiceId(bare)) return null;

        Rescan();
        lock (_gate)
        {
            if (_fp32ModelPath is null && _int8ModelPath is null)
                return null;
            return _voices.GetValueOrDefault(bare);
        }
    }

    /// <summary>
    /// Resolve the concrete precision (<c>"fp32"</c> or <c>"int8"</c>) that will be loaded
    /// for <paramref name="requestedPrecision"/>, falling back to the alternate installed
    /// precision when only one model file is present on disk.
    /// </summary>
    public string ResolvePrecision(string? requestedPrecision = null)
    {
        string want = EngineCapabilities.Kokoro.ResolvePrecision(requestedPrecision);
        Rescan();
        lock (_gate)
        {
            if (string.Equals(want, EngineCapabilities.PrecisionInt8, StringComparison.OrdinalIgnoreCase))
            {
                if (_int8ModelPath is not null) return EngineCapabilities.PrecisionInt8;
                if (_fp32ModelPath is not null) return EngineCapabilities.PrecisionFp32;
                return EngineCapabilities.PrecisionInt8;
            }

            if (_fp32ModelPath is not null) return EngineCapabilities.PrecisionFp32;
            if (_int8ModelPath is not null) return EngineCapabilities.PrecisionInt8;
            return EngineCapabilities.PrecisionFp32;
        }
    }

    /// <summary>
    /// Resolve the on-disk ONNX model path and effective precision for
    /// <paramref name="requestedPrecision"/>, or <c>null</c> if no Kokoro model is installed.
    /// </summary>
    public (string ModelPath, string Precision)? ResolveModel(string? requestedPrecision = null)
    {
        string want = EngineCapabilities.Kokoro.ResolvePrecision(requestedPrecision);
        Rescan();
        lock (_gate)
        {
            if (string.Equals(want, EngineCapabilities.PrecisionInt8, StringComparison.OrdinalIgnoreCase))
            {
                if (_int8ModelPath is not null) return (_int8ModelPath, EngineCapabilities.PrecisionInt8);
                if (_fp32ModelPath is not null) return (_fp32ModelPath, EngineCapabilities.PrecisionFp32);
                return null;
            }

            if (_fp32ModelPath is not null) return (_fp32ModelPath, EngineCapabilities.PrecisionFp32);
            if (_int8ModelPath is not null) return (_int8ModelPath, EngineCapabilities.PrecisionInt8);
            return null;
        }
    }

    /// <summary>Force a full rescan on the next query (called after install or remove).</summary>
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
            stamp = ComputeStamp();
        }
        catch
        {
            return;
        }

        lock (_gate)
        {
            if (_everScanned && stamp == _stamp) return;

            string? fp32 = null;
            string? int8 = null;
            var foundVoices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                if (Directory.Exists(_root))
                {
                    string fp32Candidate = Path.Combine(_root, KokoroAssets.Fp32ModelFileName);
                    if (File.Exists(fp32Candidate)) fp32 = fp32Candidate;

                    string int8Candidate = Path.Combine(_root, KokoroAssets.Int8ModelFileName);
                    if (File.Exists(int8Candidate)) int8 = int8Candidate;

                    if (Directory.Exists(_voicesRoot))
                    {
                        foreach (string file in Directory.EnumerateFiles(_voicesRoot, "*.bin", SearchOption.TopDirectoryOnly))
                        {
                            string id = Path.GetFileNameWithoutExtension(file);
                            if (!StorePath.IsSafeVoiceId(id) || id.Length != id.Trim().Length) continue;
                            foundVoices[id] = file;
                        }
                    }
                }
            }
            catch
            {
                _everScanned = false;
                return;
            }

            _fp32ModelPath = fp32;
            _int8ModelPath = int8;
            _voices = foundVoices;
            _stamp = stamp;
            _everScanned = true;
        }
    }

    private long ComputeStamp()
    {
        if (!Directory.Exists(_root)) return long.MinValue;

        long stamp = 17;
        stamp = Mix(stamp, Directory.GetLastWriteTimeUtc(_root).Ticks);

        string fp32 = Path.Combine(_root, KokoroAssets.Fp32ModelFileName);
        stamp = MixFile(stamp, fp32);

        string int8 = Path.Combine(_root, KokoroAssets.Int8ModelFileName);
        stamp = MixFile(stamp, int8);

        if (Directory.Exists(_voicesRoot))
        {
            stamp = Mix(stamp, 1);
            stamp = Mix(stamp, Directory.GetLastWriteTimeUtc(_voicesRoot).Ticks);
            // Fold *.bin filename hash + count (order-independent, no per-file stat) so coarse-mtime
            // filesystems never miss adds/removes inside the same timestamp tick.
            int count = 0;
            long nameXor = 0;
            long nameSum = 0;
            foreach (string file in Directory.EnumerateFiles(_voicesRoot, "*.bin", SearchOption.TopDirectoryOnly))
            {
                count++;
                long fh = StringComparer.Ordinal.GetHashCode(Path.GetFileName(file));
                nameXor ^= fh;
                nameSum = unchecked(nameSum + fh);
            }
            stamp = Mix(stamp, count);
            stamp = Mix(stamp, nameXor);
            stamp = Mix(stamp, nameSum);
        }
        else
            stamp = Mix(stamp, -1);

        if (Directory.Exists(_lexiconsRoot))
            stamp = Mix(stamp, Directory.GetLastWriteTimeUtc(_lexiconsRoot).Ticks);
        else
            stamp = Mix(stamp, -2);

        return stamp;
    }

    private static long MixFile(long stamp, string path)
    {
        if (!File.Exists(path)) return Mix(stamp, 0);
        var fi = new FileInfo(path);
        stamp = Mix(stamp, fi.LastWriteTimeUtc.Ticks);
        return Mix(stamp, fi.Length);
    }

    private static long Mix(long acc, long value) => unchecked(acc * 31 + value);
}
