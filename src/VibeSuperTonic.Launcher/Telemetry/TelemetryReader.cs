using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Launcher.Telemetry;

/// <summary>
/// Enumerates the per-PID JSON files written by every engine instance.
/// Delegates snapshot serialization, staleness, and reset markers to <see cref="WindowsTelemetry"/>.
/// </summary>
internal static class TelemetryReader
{
    public static readonly TimeSpan StaleAfter = WindowsTelemetry.StaleAfter;

    public static string SessionsDir => DataPaths.SessionsDir;

    public static bool IsAvailable()
    {
        try { return ListLiveSessions().Count > 0; }
        catch { return false; }
    }

    public static List<SessionSnapshot> ListLiveSessions() =>
        WindowsTelemetry.ListLiveSessions(SessionsDir);

    public static void RequestReset(int pid) =>
        WindowsTelemetry.RequestReset(SessionsDir, pid);
}
