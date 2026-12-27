using System.Text.Json;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// O(1) stamp-cached discovery of installed BlueTTS V3 core models, built-in and
/// local cloned voice styles (<c>models/bluetts/voices/*.json</c>), optional Hebrew
/// <c>RenikudPlus</c> G2P pack, and optional Stage 4B <c>reference_encoder.onnx</c>.
/// </summary>
public sealed class BlueTtsVoiceStore
{
    public const string FolderName = BlueTtsAssets.FolderName;

    private readonly string _modelsRoot;
    private readonly string _root;
    private readonly string _voicesDir;
    private readonly object _gate = new();

    private Dictionary<string, string> _voices = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _clonedVoices = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasInt8;
    private bool _hasFp32;
    private bool _hasHebrewPack;
    private bool _hasReferenceEncoder;
    private long _stamp = long.MinValue;
    private bool _everScanned;
    private int _scanCount;

    public BlueTtsVoiceStore(string modelsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        _root = BlueTtsAssets.DirectoryFor(modelsRoot);
        _voicesDir = BlueTtsAssets.VoicesDirectoryFor(modelsRoot);
    }

    public string ModelsRoot => _modelsRoot;
    public string Root => _root;
    public string VoicesDir => _voicesDir;
    internal int ScanCount => Volatile.Read(ref _scanCount);

    public bool HasInt8Model { get { Rescan(); lock (_gate) return _hasInt8; } }
    public bool HasFp32Model { get { Rescan(); lock (_gate) return _hasFp32; } }
    public bool HasAnyModel { get { Rescan(); lock (_gate) return _hasInt8 || _hasFp32; } }
    public bool HasHebrewPack { get { Rescan(); lock (_gate) return _hasHebrewPack; } }
    public bool HasReferenceEncoder { get { Rescan(); lock (_gate) return _hasReferenceEncoder; } }

    /// <summary>Ordered installed BlueTTS voice IDs (both built-in and local cloned).</summary>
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

    /// <summary>True when shared BlueTTS weights AND <paramref name="voiceId"/>'s style JSON are installed.</summary>
    public bool HasVoice(string? voiceId) => VoicePath(voiceId) is not null;

    /// <summary>True when <paramref name="voiceId"/> is a locally cloned Stage 4B voice.</summary>
    public bool IsClonedVoice(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        string bare = VoiceId.Parse(voiceId).Bare;
        Rescan();
        lock (_gate) return _clonedVoices.Contains(bare);
    }

    /// <summary>Full path to <paramref name="voiceId"/>'s <c>.json</c> file, or null if absent or core weights incomplete.</summary>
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

    public string? ResolveEffectivePrecision(string? requestedPrecision)
    {
        Rescan();
        lock (_gate)
        {
            if (!_hasInt8 && !_hasFp32) return null;
            string preferred = BlueTtsAssets.NormalizePrecision(requestedPrecision);
            if (string.Equals(preferred, BlueTtsAssets.PrecisionFp32, StringComparison.OrdinalIgnoreCase))
                return _hasFp32 ? BlueTtsAssets.PrecisionFp32 : BlueTtsAssets.PrecisionInt8;
            return _hasInt8 ? BlueTtsAssets.PrecisionInt8 : BlueTtsAssets.PrecisionFp32;
        }
    }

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
        try { stamp = ComputeStoreStamp(); }
        catch { return; }

        lock (_gate)
        {
            if (_everScanned && stamp == _stamp)
                return;

            bool hasInt8 = false;
            bool hasFp32 = false;
            bool hasHe = false;
            bool hasRef = false;
            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var cloned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                if (Directory.Exists(_root))
                {
                    bool hasShared = BlueTtsAssets.SharedCoreFiles.All(f => File.Exists(Path.Combine(_root, f)));
                    hasInt8 = hasShared && File.Exists(Path.Combine(_root, BlueTtsAssets.VectorEstimatorInt8FileName));
                    hasFp32 = hasShared && File.Exists(Path.Combine(_root, BlueTtsAssets.VectorEstimatorFp32FileName));
                    hasHe = BlueTtsAssets.HasHebrewPack(_modelsRoot);
                    hasRef = BlueTtsAssets.HasReferenceEncoder(_modelsRoot);

                    if (Directory.Exists(_voicesDir))
                    {
                        foreach (string file in Directory.EnumerateFiles(_voicesDir, "*.json", SearchOption.TopDirectoryOnly))
                        {
                            string id = Path.GetFileNameWithoutExtension(file);
                            if (!StorePath.IsSafeVoiceId(id) || id.Length != id.Trim().Length) continue;
                            found[id] = file;
                            if (DetectClonedFlag(file))
                                cloned.Add(id);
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
            _hasHebrewPack = hasHe;
            _hasReferenceEncoder = hasRef;
            _voices = found;
            _clonedVoices = cloned;
            _stamp = stamp;
            _everScanned = true;
            Interlocked.Increment(ref _scanCount);
        }
    }

    private static bool DetectClonedFlag(string voiceJsonPath)
    {
        try
        {
            // Fast check without parsing multi-hundred-KB float arrays when possible:
            // BlueTtsVoiceCloner writes `"cloned":true` inside metadata at the tail.
            var fi = new FileInfo(voiceJsonPath);
            if (fi.Length == 0 || fi.Length > 4 * 1024 * 1024) return false;
            int tailLen = (int)Math.Min(512, fi.Length);
            using var fs = File.OpenRead(voiceJsonPath);
            fs.Seek(-tailLen, SeekOrigin.End);
            var buf = new byte[tailLen];
            int read = fs.Read(buf, 0, tailLen);
            string tail = System.Text.Encoding.UTF8.GetString(buf, 0, read);
            return tail.Contains("\"cloned\":true", StringComparison.Ordinal)
                   || tail.Contains("\"cloned\": true", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private long ComputeStoreStamp()
    {
        if (!Directory.Exists(_root))
            return long.MinValue;

        long h = 17;
        h = Mix(h, Directory.GetLastWriteTimeUtc(_root).Ticks);
        foreach (string f in BlueTtsAssets.SharedCoreFiles)
            h = MixFile(h, Path.Combine(_root, f));
        h = MixFile(h, Path.Combine(_root, BlueTtsAssets.VectorEstimatorInt8FileName));
        h = MixFile(h, Path.Combine(_root, BlueTtsAssets.VectorEstimatorFp32FileName));
        h = MixFile(h, BlueTtsAssets.RenikudModelPathFor(_modelsRoot));
        h = MixFile(h, BlueTtsAssets.ReferenceEncoderPathFor(_modelsRoot));

        if (Directory.Exists(_voicesDir))
        {
            h = Mix(h, 1);
            h = Mix(h, Directory.GetLastWriteTimeUtc(_voicesDir).Ticks);
            int count = 0;
            long xorHash = 0;
            long sumHash = 0;
            foreach (string file in Directory.EnumerateFiles(_voicesDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                count++;
                var fi = new FileInfo(file);
                long entry = Mix(StringComparer.Ordinal.GetHashCode(Path.GetFileName(file)), fi.Length);
                entry = Mix(entry, fi.LastWriteTimeUtc.Ticks);
                xorHash ^= entry;
                sumHash = unchecked(sumHash + entry);
            }
            h = Mix(h, count);
            h = Mix(h, xorHash);
            h = Mix(h, sumHash);
        }
        else
        {
            h = Mix(h, 0);
        }

        return h;
    }

    private static long MixFile(long hash, string path)
    {
        if (!File.Exists(path)) return Mix(hash, 0);
        var fi = new FileInfo(path);
        hash = Mix(hash, 1);
        hash = Mix(hash, fi.Length);
        return Mix(hash, fi.LastWriteTimeUtc.Ticks);
    }

    private static long Mix(long h, long value) => unchecked(h * 31 + value);
}
