using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Phonon;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// On-disk Phonon model and voice-prompt catalog under <c>&lt;modelsRoot&gt;/phonon/</c>,
/// backed by <see cref="StampCachedVoiceStore"/>.
/// </summary>
public sealed class PhononVoiceStore
{
    public const string FolderName = PhononAssets.FolderName;

    private readonly string _modelsRoot;
    private readonly string _root;
    private readonly string _voicesDir;
    private readonly bool _requireExternalData;
    private readonly StampCachedVoiceStore _store;
    private readonly object _gate = new();

    private long _cachedGen = -1;
    private bool _hasInt8;
    private bool _hasFp32;

    public PhononVoiceStore(string modelsRoot, bool requireExternalData = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        _root = PhononAssets.DirectoryFor(modelsRoot);
        _voicesDir = PhononAssets.VoicesDirectoryFor(modelsRoot);
        _requireExternalData = requireExternalData;
        _store = new StampCachedVoiceStore(
            modelsRoot,
            EngineCapabilities.Phonon,
            requireExternalData
                ? null
                : _ => PhononAssets.HasPrecisionAssets(modelsRoot, EngineCapabilities.PrecisionInt8, false)
                       || PhononAssets.HasPrecisionAssets(modelsRoot, EngineCapabilities.PrecisionFp32, false));
    }

    public string ModelsRoot => _modelsRoot;
    public string Root => _root;
    public string VoicesDir => _voicesDir;
    internal int ScanCount => _store.ScanCount;

    public bool HasInt8Model { get { SnapshotSynced(); lock (_gate) return _hasInt8; } }
    public bool HasFp32Model { get { SnapshotSynced(); lock (_gate) return _hasFp32; } }
    public bool HasAnyModel { get { var snap = SnapshotSynced(); lock (_gate) return _hasInt8 || _hasFp32 || snap.HasModel; } }

    public IReadOnlyList<string> Voices => SnapshotSynced().InstalledVoices;

    public bool HasVoice(string? voiceId) => VoicePath(voiceId) is not null;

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

            string preferred = EngineCapabilities.Phonon.ResolvePrecision(requestedPrecision);
            if (string.Equals(preferred, EngineCapabilities.PrecisionFp32, StringComparison.OrdinalIgnoreCase))
                return _hasFp32 ? EngineCapabilities.PrecisionFp32 : EngineCapabilities.PrecisionInt8;

            return _hasInt8 ? EngineCapabilities.PrecisionInt8 : EngineCapabilities.PrecisionFp32;
        }
    }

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
            try
            {
                if (Directory.Exists(_root))
                {
                    hasInt8 = PhononAssets.HasPrecisionAssets(_modelsRoot, EngineCapabilities.PrecisionInt8, _requireExternalData);
                    hasFp32 = PhononAssets.HasPrecisionAssets(_modelsRoot, EngineCapabilities.PrecisionFp32, _requireExternalData);
                }
            }
            catch
            {
                // Keep defaults on transient FS errors.
            }

            _hasInt8 = hasInt8;
            _hasFp32 = hasFp32;
            _cachedGen = snap.Generation;
        }
        return snap;
    }

    internal static long FoldFileNameHashes(IEnumerable<string> names)
    {
        long xorHash = 0;
        long sumHash = 0;
        int count = 0;
        foreach (string name in names)
        {
            count++;
            long h = StringComparer.Ordinal.GetHashCode(name);
            xorHash ^= h;
            sumHash = unchecked(sumHash + h);
        }
        return HashCode.Combine(count, xorHash, sumHash);
    }
}
