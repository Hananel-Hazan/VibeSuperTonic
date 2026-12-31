using System.Text;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// On-disk BlueTTS V3 model, shared auxiliary pack, and voice-style catalog under
/// <c>&lt;modelsRoot&gt;/bluetts/</c>, backed by <see cref="StampCachedVoiceStore"/>.
/// </summary>
public sealed class BlueTtsVoiceStore
{
    public const string FolderName = BlueTtsAssets.FolderName;

    private readonly string _modelsRoot;
    private readonly string _root;
    private readonly string _voicesDir;
    private readonly StampCachedVoiceStore _store;
    private readonly object _gate = new();

    private long _cachedGen = -1;
    private bool _hasInt8;
    private bool _hasFp32;
    private bool _hasHebrewPack;
    private bool _hasReferenceEncoder;
    private HashSet<string> _clonedVoices = new(StringComparer.OrdinalIgnoreCase);

    public BlueTtsVoiceStore(string modelsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        _root = BlueTtsAssets.DirectoryFor(modelsRoot);
        _voicesDir = BlueTtsAssets.VoicesDirectoryFor(modelsRoot);
        _store = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.BlueTts);
    }

    public string ModelsRoot => _modelsRoot;
    public string Root => _root;
    public string VoicesDir => _voicesDir;
    internal int ScanCount => _store.ScanCount;

    public bool HasInt8Model { get { SnapshotSynced(); lock (_gate) return _hasInt8; } }
    public bool HasFp32Model { get { SnapshotSynced(); lock (_gate) return _hasFp32; } }
    public bool HasAnyModel { get { var snap = SnapshotSynced(); lock (_gate) return _hasInt8 || _hasFp32 || snap.HasModel; } }
    public bool HasHebrewPack { get { SnapshotSynced(); lock (_gate) return _hasHebrewPack; } }
    public bool HasReferenceEncoder { get { SnapshotSynced(); lock (_gate) return _hasReferenceEncoder; } }

    public IReadOnlyList<string> Voices => SnapshotSynced().InstalledVoices;

    public bool HasVoice(string? voiceId) => VoicePath(voiceId) is not null;

    public bool IsClonedVoice(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        string bare = VoiceId.Parse(voiceId).Bare;
        SnapshotSynced();
        lock (_gate) return _clonedVoices.Contains(bare);
    }

    public string? VoicePath(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return null;
        string bare = VoiceId.Parse(voiceId).Bare;
        if (!StorePath.IsSafeVoiceId(bare)) return null;

        var snap = SnapshotSynced();
        if (!snap.HasModel) return null;
        return snap.VoicePaths.GetValueOrDefault(bare);
    }

    public string? ResolveEffectivePrecision(string? requestedPrecision)
    {
        SnapshotSynced();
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
        _store.Invalidate();
        lock (_gate) _cachedGen = -1;
    }

    private VoiceStoreSnapshot SnapshotSynced()
    {
        var snap = _store.Snapshot();
        lock (_gate)
        {
            if (snap.Generation == _cachedGen)
                return snap;

            bool hasInt8 = false;
            bool hasFp32 = false;
            bool hasHe = false;
            bool hasRef = false;
            var cloned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                if (Directory.Exists(_root))
                {
                    hasInt8 = BlueTtsAssets.IsCoreInstalled(_modelsRoot, BlueTtsAssets.PrecisionInt8)
                              && File.Exists(Path.Combine(_root, BlueTtsAssets.VectorEstimatorInt8FileName));
                    hasFp32 = BlueTtsAssets.IsCoreInstalled(_modelsRoot, BlueTtsAssets.PrecisionFp32)
                              && File.Exists(Path.Combine(_root, BlueTtsAssets.VectorEstimatorFp32FileName));
                    hasHe = BlueTtsAssets.HasHebrewPack(_modelsRoot);
                    hasRef = BlueTtsAssets.HasReferenceEncoder(_modelsRoot);

                    foreach (var (id, path) in snap.VoicePaths)
                    {
                        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && DetectClonedFlag(path))
                            cloned.Add(id);
                    }
                }
            }
            catch
            {
                // Keep defaults on transient FS errors.
            }

            _hasInt8 = hasInt8;
            _hasFp32 = hasFp32;
            _hasHebrewPack = hasHe;
            _hasReferenceEncoder = hasRef;
            _clonedVoices = cloned;
            _cachedGen = snap.Generation;
        }
        return snap;
    }

    private static bool DetectClonedFlag(string voiceJsonPath)
    {
        try
        {
            var fi = new FileInfo(voiceJsonPath);
            if (fi.Length == 0 || fi.Length > 4 * 1024 * 1024) return false;
            int tailLen = (int)Math.Min(512, fi.Length);
            using var fs = File.OpenRead(voiceJsonPath);
            fs.Seek(-tailLen, SeekOrigin.End);
            var buf = new byte[tailLen];
            int read = fs.Read(buf, 0, tailLen);
            string tail = Encoding.UTF8.GetString(buf, 0, read);
            return tail.Contains("\"cloned\":true", StringComparison.Ordinal)
                   || tail.Contains("\"cloned\": true", StringComparison.Ordinal);
        }
        catch { return false; }
    }
}
