using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// On-disk Piper voice catalog under <c>&lt;modelsRoot&gt;/piper/&lt;id&gt;/</c>, backed by
/// <see cref="StampCachedVoiceStore"/> with per-voice config and calibration caching.
/// </summary>
public sealed class PiperVoiceStore
{
    public const string FolderName = PiperVoiceInstaller.StoreFolderName;
    public const string CalibrationFileName = PiperVoiceInstaller.CalibrationFileName;

    private readonly string _root;
    private readonly StampCachedVoiceStore _store;
    private readonly object _gate = new();

    private long _cachedGen = -1;
    private readonly Dictionary<string, PiperVoiceConfig> _configs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Mtime, PiperRateCalibration? Curve)> _calibrations =
        new(StringComparer.OrdinalIgnoreCase);

    public PiperVoiceStore(string modelsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _root = Path.Combine(modelsRoot, FolderName);
        _store = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Piper);
    }

    public string Root => _root;

    public IReadOnlyList<string> Voices => SnapshotSynced().InstalledVoices;

    public string? ModelPath(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return null;
        return SnapshotSynced().VoicePaths.GetValueOrDefault(voiceId);
    }

    public string CalibrationPath(string voiceId)
    {
        if (!StorePath.IsSafeVoiceId(voiceId))
            throw new ArgumentException($"'{voiceId}' is not a safe voice id.", nameof(voiceId));
        string? path = StorePath.Under(_root, $"{voiceId.Trim()}/{CalibrationFileName}");
        if (path is null)
            throw new ArgumentException($"Calibration path for '{voiceId}' escapes the Piper store root.", nameof(voiceId));
        return path;
    }

    public PiperVoiceConfig? Config(string voiceId)
    {
        if (ModelPath(voiceId) is not { } model) return null;

        lock (_gate)
        {
            if (_configs.TryGetValue(voiceId, out var cached)) return cached;
        }

        PiperVoiceConfig? parsed;
        try { parsed = PiperVoiceConfig.Load(model + ".json"); }
        catch { return null; }

        lock (_gate)
        {
            _configs[voiceId] = parsed;
            return parsed;
        }
    }

    public PiperRateCalibration? Calibration(string voiceId)
    {
        if (!StorePath.IsSafeVoiceId(voiceId)) return null;
        string path = CalibrationPath(voiceId);
        long mtime;
        try { mtime = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : long.MinValue; }
        catch { mtime = long.MinValue; }

        lock (_gate)
        {
            if (_calibrations.TryGetValue(voiceId, out var cached) && cached.Mtime == mtime)
                return cached.Curve;
        }

        var curve = PiperRateCalibration.Load(path);
        lock (_gate) _calibrations[voiceId] = (mtime, curve);
        return curve;
    }

    public void Invalidate()
    {
        _store.Invalidate();
        lock (_gate)
        {
            _cachedGen = -1;
            _configs.Clear();
            _calibrations.Clear();
        }
    }

    private VoiceStoreSnapshot SnapshotSynced()
    {
        var snap = _store.Snapshot();
        lock (_gate)
        {
            if (snap.Generation != _cachedGen)
            {
                _cachedGen = snap.Generation;
                _configs.Clear();
            }
        }
        return snap;
    }
}
