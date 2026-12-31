using System.Text.Json;
using VibeSuperTonic.Core.IO;
using VibeSuperTonic.Core.Telemetry;

namespace VibeSuperTonic.Windows.Common;

/// <summary>
/// Shared Windows session telemetry snapshot serialization &amp; discovery
/// used by <c>VibeSuperTonic.Engine</c> (<c>TelemetryWriter</c>) and
/// <c>VibeSuperTonic.Launcher</c> (<c>TelemetryReader</c>).
/// </summary>
public static class WindowsTelemetry
{
    public const int SchemaVersion = 3;
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(5);

    public static void WriteSnapshot(string filePath, SessionSnapshot snapshot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(snapshot);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, SnapshotJsonContext.Default.SessionSnapshot);
        AtomicFile.WriteAllBytes(filePath, bytes);
    }

    public static SessionSnapshot? ReadSnapshot(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(fs, SnapshotJsonContext.Default.SessionSnapshot);
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static List<SessionSnapshot> ListLiveSessions(string sessionsDir)
    {
        var live = new List<SessionSnapshot>();
        if (string.IsNullOrWhiteSpace(sessionsDir) || !Directory.Exists(sessionsDir))
            return live;

        DateTime cutoff = DateTime.UtcNow - StaleAfter;
        foreach (string path in EnumerateSessionFiles(sessionsDir))
        {
            SessionSnapshot? snap;
            DateTime mtime;
            try
            {
                mtime = File.GetLastWriteTimeUtc(path);
                if (mtime < cutoff) continue;
                snap = ReadSnapshot(path);
            }
            catch { continue; }
            if (snap is null) continue;
            snap.FileMtimeUtc = mtime;
            live.Add(snap);
        }

        live.Sort((a, b) =>
        {
            int byActive = (b.IsActive ? 1 : 0) - (a.IsActive ? 1 : 0);
            if (byActive != 0) return byActive;
            return b.SampleTimeUtc.CompareTo(a.SampleTimeUtc);
        });
        return live;
    }

    public static void RequestReset(string sessionsDir, int pid)
    {
        try
        {
            Directory.CreateDirectory(sessionsDir);
            string marker = Path.Combine(sessionsDir, $"{pid}.reset");
            File.WriteAllText(marker, DateTime.UtcNow.ToString("O"));
        }
        catch { /* best-effort; if it fails the user can retry */ }
    }

    private static IEnumerable<string> EnumerateSessionFiles(string dir)
    {
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir, "*.json"); }
        catch { yield break; }
        foreach (string path in files)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (int.TryParse(name, out _)) yield return path;
        }
    }
}
