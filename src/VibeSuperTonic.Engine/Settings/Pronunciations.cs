using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Engine.Settings;

// PronunciationRule and PronunciationsConfig now live in VibeSuperTonic.Core.Text.
// They are pure text logic with no Windows or ONNX dependency, and the launcher
// needs the identical implementation for its Test pane — a rule that behaves one
// way in the preview and another way in the engine is worse than no preview.
// What stays here is the part that genuinely belongs to the host: locating the
// file through DataPaths (registry-backed on Windows) and caching it by mtime.

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PronunciationsConfig))]
internal partial class PronunciationsJsonContext : JsonSerializerContext { }

/// <summary>
/// Mtime-cached reader for <c>pronunciations.json</c>. Mirrors
/// <see cref="EngineSettingsCache"/> — one stat per call, reparse only when the
/// timestamp moves. Compiled regexes are cached alongside the config so each
/// Speak pays the regex setup cost zero times.
/// </summary>
internal static class PronunciationsCache
{
    private sealed record CachedState(
        string Path,
        long MtimeTicks,
        bool LoadedFromFile,
        PronunciationsConfig Config,
        Regex?[] Compiled);

    private static readonly object _gate = new();
    private static CachedState? _state;

    public static (PronunciationsConfig config, Regex?[] compiled) Resolve()
    {
        string path = PronunciationsPath;
        long mtimeTicks;
        try { mtimeTicks = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : DateTime.MinValue.Ticks; }
        catch { mtimeTicks = DateTime.MinValue.Ticks; }

        var snap = Volatile.Read(ref _state);
        if (snap is not null
            && snap.MtimeTicks == mtimeTicks
            && string.Equals(snap.Path, path, StringComparison.OrdinalIgnoreCase))
            return (snap.Config, snap.Compiled);

        lock (_gate)
        {
            snap = _state;
            if (snap is not null
                && snap.MtimeTicks == mtimeTicks
                && string.Equals(snap.Path, path, StringComparison.OrdinalIgnoreCase))
                return (snap.Config, snap.Compiled);

            var loaded = TryLoadFromFile(path, out bool transientIoError);
            bool loadedFromFile;
            if (loaded is null)
            {
                if (transientIoError)
                {
                    // Transient I/O error: keep last-known-good rules and do not
                    // advance mtime so the next Speak retries (#144).
                    return snap is not null
                        ? (snap.Config, snap.Compiled)
                        : (new PronunciationsConfig(), Array.Empty<Regex?>());
                }
                if (snap is { LoadedFromFile: true }
                    && string.Equals(snap.Path, path, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(path))
                {
                    // File exists but failed to parse: keep last-known-good rules
                    // until the file is edited again (#144).
                    var kept = snap with { MtimeTicks = mtimeTicks };
                    Volatile.Write(ref _state, kept);
                    return (kept.Config, kept.Compiled);
                }
                loaded = new PronunciationsConfig();
                loadedFromFile = false;
            }
            else
            {
                loadedFromFile = true;
            }

            var compiled = new Regex?[loaded.Rules.Count];
            for (int i = 0; i < loaded.Rules.Count; i++)
                compiled[i] = PronunciationsConfig.Compile(loaded.Rules[i]);

            var next = new CachedState(path, mtimeTicks, loadedFromFile, loaded, compiled);
            Volatile.Write(ref _state, next);
            return (next.Config, next.Compiled);
        }
    }

    public static string PronunciationsPath =>
        Path.Combine(DataPaths.DataDir, "pronunciations.json");

    private static PronunciationsConfig? TryLoadFromFile(string path, out bool transientIoError)
    {
        transientIoError = false;
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(fs, PronunciationsJsonContext.Default.PronunciationsConfig);
        }
        catch (IOException) { transientIoError = true; return null; }
        catch (UnauthorizedAccessException) { transientIoError = true; return null; }
        catch { return null; }
    }
}
