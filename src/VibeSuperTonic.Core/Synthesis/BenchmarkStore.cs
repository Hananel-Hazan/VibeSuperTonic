using System.Text.Json;
using System.Text.Json.Serialization;
using VibeSuperTonic.Core.IO;

namespace VibeSuperTonic.Core.Synthesis;

[JsonSourceGenerationOptions(
    // A file a person is meant to open and argue with. The whole reason the table
    // is kept is so the winning number can be checked rather than trusted, and a
    // single-line JSON blob is not something anyone checks.
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BenchmarkProfile))]
[JsonSerializable(typeof(Dictionary<string, BenchmarkProfile>))]
public partial class BenchmarkJsonContext : JsonSerializerContext { }

/// <summary>
/// <c>benchmark.json</c> — where a machine keeps what it measured about itself.
///
/// <para><b>Shared by both platforms as of 2026-08-19.</b> This was the Linux
/// daemon's, and the Windows port needed the identical file in the identical
/// format under the identical name. Two implementations of one file format is the
/// drift Core exists to prevent, and this one is pure JSON over a stream with no
/// platform in it — the only thing that was ever Linux-specific was the
/// <em>path</em>, which is why every method here takes a full one and none of them
/// knows what a data directory is (R-12).</para>
///
/// <para><b>A separate file from <c>settings.json</c>, deliberately.</b> That one
/// has exactly one writer by design — the UI or Control Panel writes, the engine
/// reads — and it is the file that crosses machines in a portable folder. This one
/// is the measuring process's own output: it is written by the only thing that can
/// measure, it means nothing on another machine, and putting a measurement inside
/// a user-edited file would put two writers on it for no gain.</para>
///
/// <para><b>Failing to save is not failing.</b> A read-only install still gets a
/// correct answer out of the sweep; it just cannot keep it. Phase 4b measured a
/// legitimate read-only data directory, so this is a real path rather than a
/// defensive one, and the caller reports it rather than throwing.</para>
/// </summary>
public static class BenchmarkStore
{
    /// <summary>The conventional filename, so the two platforms cannot disagree about it.</summary>
    public const string FileName = "benchmark.json";

    /// <summary>The stored profile, or null when absent, unreadable or malformed.</summary>
    public static BenchmarkProfile? Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // A DIRECTORY is a caller bug, never a missing profile, and it must not
        // read back as one. This signature took the data directory until
        // 2026-08-19; a caller that was not updated still compiles, because both
        // are strings, and gets null forever — which is indistinguishable from
        // "this machine has never been benchmarked" and is exactly how the Linux
        // daemon lost its GPU for a release.
        if (Directory.Exists(path))
            throw new ArgumentException(
                $"{path} is a directory. Load takes the path of the profile file — " +
                $"see BenchmarkStore.FileName.", nameof(path));

        try
        {
            if (!File.Exists(path)) return null;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var loaded = JsonSerializer.Deserialize(fs, BenchmarkJsonContext.Default.BenchmarkProfile);
            return loaded is { Machine: not null, Table: not null } ? loaded : null;
        }
        catch
        {
            // A corrupt profile is the same as no profile: fall back to whatever
            // the platform's guess is, which is a guess that has already shipped.
            // Throwing here would be a daemon that will not start — or a SAPI host
            // that cannot speak — because a cache file is damaged.
            return null;
        }
    }

    /// <summary>
    /// Write it, atomically. Returns false when the folder is read-only.
    ///
    /// <para>Temp-and-rename rather than a plain write, for the same reason both
    /// platforms use it on <c>settings.json</c>: a process killed mid-write would
    /// otherwise leave a truncated file that parses as "no profile" on the next
    /// start, silently discarding a measurement the user waited a minute for.</para>
    /// </summary>
    public static bool TrySave(string path, BenchmarkProfile profile, out string? error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(profile);

        try
        {
            AtomicFile.Write(path,
                fs => JsonSerializer.Serialize(fs, profile, BenchmarkJsonContext.Default.BenchmarkProfile));
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Composite key for multi-engine benchmark storage:
    /// <c>(MachineId, VoiceEngine, Precision, ModelFingerprint)</c>.
    /// </summary>
    public static string KeyFor(string machineId, VoiceEngine engine, string? precision, string modelFingerprint)
    {
        var desc = EngineCapabilities.ForOrNull(engine);
        string resolvedPrecision = desc is not null
            ? desc.ResolvePrecision(precision)
            : (string.IsNullOrWhiteSpace(precision)
                ? EngineCapabilities.PrecisionFp32
                : precision.Trim().ToLowerInvariant());
        string engineKey = desc?.Key ?? EngineCapabilities.Supertonic.Key;
        string mid = string.IsNullOrWhiteSpace(machineId) ? "unknown-machine" : machineId.Trim();
        string fp = string.IsNullOrWhiteSpace(modelFingerprint) ? "none" : modelFingerprint.Trim();
        return $"{mid}|{engineKey}|{resolvedPrecision}|{fp}";
    }

    /// <summary>Composite key derived from a <see cref="BenchmarkMachine"/> snapshot.</summary>
    public static string KeyFor(BenchmarkMachine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        VoiceEngine engine = EngineCapabilities.TryParseEngine(machine.Engine, out var parsed)
            ? parsed
            : VoiceEngine.Supertonic;
        return KeyFor(machine.MachineId, engine, machine.Precision, machine.ModelSet);
    }

    /// <summary>
    /// Load the stored profile matching <paramref name="current"/> by
    /// <c>(MachineId, VoiceEngine, Precision, ModelFingerprint)</c>, falling back
    /// to the top-level profile when <c>benchmark.json</c> holds a legacy single-engine
    /// measurement for the same engine.
    /// </summary>
    public static BenchmarkProfile? LoadFor(string path, BenchmarkMachine current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return SelectFor(Load(path), current);
    }

    /// <summary>
    /// Select the stored profile matching <paramref name="current"/> from an already
    /// loaded <paramref name="root"/> profile file without re-reading disk.
    /// </summary>
    public static BenchmarkProfile? SelectFor(BenchmarkProfile? root, BenchmarkMachine current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (root is null) return null;

        string key = KeyFor(current);
        if (root.Profiles is not null && root.Profiles.TryGetValue(key, out var keyed)
            && keyed is { Machine: not null, Table: not null })
        {
            return keyed;
        }

        // Fall back to a profile for the same engine in the map (so StalenessAgainst
        // can explain why a precision/model change made it stale) or the top-level root.
        string targetEngine = string.IsNullOrWhiteSpace(current.Engine)
            ? EngineCapabilities.Supertonic.Key
            : (EngineCapabilities.TryGet(current.Engine, out var desc)
                ? desc.Key
                : current.Engine.Trim().ToLowerInvariant());

        if (root.Profiles is not null)
        {
            foreach (var candidate in root.Profiles.Values)
            {
                if (candidate is not { Machine: not null, Table: not null }) continue;
                string candEngine = string.IsNullOrEmpty(candidate.Machine.Engine)
                    ? EngineCapabilities.Supertonic.Key
                    : candidate.Machine.Engine;
                if (string.Equals(candEngine, targetEngine, StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }
        }

        string rootEngine = string.IsNullOrEmpty(root.Machine.Engine)
            ? EngineCapabilities.Supertonic.Key
            : root.Machine.Engine;
        return string.Equals(rootEngine, targetEngine, StringComparison.OrdinalIgnoreCase)
            ? root
            : null;
    }

    /// <summary>
    /// Save <paramref name="profile"/> into <c>benchmark.json</c> under its
    /// <c>(MachineId, VoiceEngine, Precision, ModelFingerprint)</c> key while
    /// preserving profiles previously measured for other engines or precisions.
    /// </summary>
    public static bool TrySaveFor(string path, BenchmarkProfile profile, out string? error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(profile);

        var merged = new Dictionary<string, BenchmarkProfile>(StringComparer.Ordinal);
        var existing = Load(path);
        if (existing is not null)
        {
            if (existing.Profiles is not null)
            {
                foreach (var (k, v) in existing.Profiles)
                {
                    if (v is { Machine: not null, Table: not null })
                        merged[k] = v with { Profiles = null };
                }
            }

            if (existing.Machine is not null)
            {
                string existingKey = KeyFor(existing.Machine);
                merged.TryAdd(existingKey, existing with { Profiles = null });
            }
        }

        var leaf = profile with { Profiles = null };
        if (leaf.Machine is not null)
            merged[KeyFor(leaf.Machine)] = leaf;

        return TrySave(path, leaf with { Profiles = merged }, out error);
    }
}
