using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Engine.Settings;

/// <summary>
/// The engine's read-only view of <c>data\benchmark.json</c> — what this machine
/// measured about itself, applied when an ONNX session is built. Cached on file
/// mtime and keyed per <c>(MachineId, Engine, Precision, ModelSet)</c> via
/// <see cref="BenchmarkStore.SelectFor"/> and <see cref="WindowsMachineFacts"/>.
/// </summary>
internal static class BenchmarkProfileCache
{
    private static readonly object _gate = new();
    private static string? _cachedPath;
    private static DateTime _cachedMtimeUtc;
    private static BenchmarkProfile? _cached;

    public static (BenchmarkProfile? Profile, BenchmarkMachine MachineNow) ResolveFor(
        EngineDescriptor descriptor,
        string modelsRoot,
        string voiceId,
        int totalStep,
        string precision)
    {
        var now = WindowsMachineFacts.Current(
            modelsRoot: modelsRoot,
            totalStep: totalStep,
            voice: voiceId,
            language: "",
            engine: descriptor.Key,
            precision: precision);

        try
        {
            var root = Load();
            if (root is null) return (null, now);

            var selected = BenchmarkStore.SelectFor(root, now);
            if (selected is null) return (null, now);

            return selected.StalenessAgainst(now).Count == 0
                ? (selected, now)
                : (null, now);
        }
        catch
        {
            return (null, now);
        }
    }

    private static BenchmarkProfile? Load()
    {
        string path = DataPaths.BenchmarkFilePath;

        DateTime mtime;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            mtime = info.LastWriteTimeUtc;
        }
        catch { return null; }

        lock (_gate)
        {
            if (_cached is not null && _cachedPath == path && _cachedMtimeUtc == mtime)
                return _cached;

            var loaded = BenchmarkStore.Load(path);
            _cached = loaded;
            _cachedPath = path;
            _cachedMtimeUtc = mtime;
            return loaded;
        }
    }
}
