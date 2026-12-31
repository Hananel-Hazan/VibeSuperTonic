using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// On-disk Kokoro model and voice-pack catalog under <c>&lt;modelsRoot&gt;/kokoro/</c>,
/// backed by <see cref="StampCachedVoiceStore"/>.
/// </summary>
public sealed class KokoroVoiceStore
{
    public const string FolderName = KokoroAssets.StoreFolderName;

    private readonly string _modelsRoot;
    private readonly string _root;
    private readonly string _voicesRoot;
    private readonly string _lexiconsRoot;
    private readonly StampCachedVoiceStore _store;
    private readonly object _gate = new();

    private long _cachedGen = -1;
    private string? _fp32ModelPath;
    private string? _int8ModelPath;

    public KokoroVoiceStore(string modelsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        _root = Path.Combine(modelsRoot, FolderName);
        _voicesRoot = Path.Combine(_root, KokoroAssets.VoicesFolderName);
        _lexiconsRoot = Path.Combine(_root, KokoroAssets.LexiconsFolderName);
        _store = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Kokoro);
    }

    public string ModelsRoot => _modelsRoot;
    public string Root => _root;
    public string VoicesRoot => _voicesRoot;
    public string LexiconsRoot => _lexiconsRoot;

    public IReadOnlyList<string> Voices => SnapshotSynced().InstalledVoices;

    public bool HasAnyModel
    {
        get
        {
            var snap = SnapshotSynced();
            lock (_gate) return _fp32ModelPath is not null || _int8ModelPath is not null || snap.HasModel;
        }
    }

    public bool HasFp32Model
    {
        get { SnapshotSynced(); lock (_gate) return _fp32ModelPath is not null; }
    }

    public bool HasInt8Model
    {
        get { SnapshotSynced(); lock (_gate) return _int8ModelPath is not null; }
    }

    public string? VoicePath(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return null;
        string bare = VoiceId.Parse(voiceId).Bare;
        if (!StorePath.IsSafeVoiceId(bare)) return null;

        var snap = SnapshotSynced();
        if (!HasAnyModel) return null;
        return snap.VoicePaths.GetValueOrDefault(bare);
    }

    public string ResolvePrecision(string? requestedPrecision = null)
    {
        string want = EngineCapabilities.Kokoro.ResolvePrecision(requestedPrecision);
        SnapshotSynced();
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

    public (string ModelPath, string Precision)? ResolveModel(string? requestedPrecision = null)
    {
        string want = EngineCapabilities.Kokoro.ResolvePrecision(requestedPrecision);
        SnapshotSynced();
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

            string? fp32 = null;
            string? int8 = null;
            try
            {
                if (Directory.Exists(_root))
                {
                    string fp32Candidate = Path.Combine(_root, KokoroAssets.Fp32ModelFileName);
                    if (File.Exists(fp32Candidate)) fp32 = fp32Candidate;

                    string int8Candidate = Path.Combine(_root, KokoroAssets.Int8ModelFileName);
                    if (File.Exists(int8Candidate)) int8 = int8Candidate;
                }
            }
            catch
            {
                // Leave previous values on transient FS error.
            }

            _fp32ModelPath = fp32;
            _int8ModelPath = int8;
            _cachedGen = snap.Generation;
        }
        return snap;
    }
}
