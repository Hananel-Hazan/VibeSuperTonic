using System.Text;
using Tmds.DBus.Protocol;
using VibeSuperTonic.Core.IO;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Manages login autostart for <c>vibesupertonicd</c>.
///
/// <para>Inside Snap and Flatpak sandboxes, uses
/// <c>org.freedesktop.portal.Background.RequestBackground</c> over the session
/// bus (no home-directory access required). Outside a sandbox (Tarball /
/// AppImage), manages <c>~/.config/autostart/vibesupertonic-daemon.desktop</c>,
/// matching <c>install.sh --autostart</c>.</para>
/// </summary>
internal sealed class PortalBackground
{
    private const string BackgroundInterface = "org.freedesktop.portal.Background";
    public const string AutostartFileName = "vibesupertonic-daemon.desktop";
    private const string PortalStateFileName = "autostart.portal";

    private readonly Func<LinuxDataPaths.SandboxPick?> _sandbox;
    private readonly Func<string> _homeDir;
    private readonly Func<string> _execCommand;
    private readonly Action<string> _log;
    private readonly string? _busAddressOverride;
    private readonly string? _portalStatePath;
    private readonly DbusSessionHub? _dbusHub;
    private volatile bool _portalAutostartGranted;

    public PortalBackground(
        Action<string> log,
        Func<LinuxDataPaths.SandboxPick?>? sandbox = null,
        Func<string>? homeDir = null,
        Func<string>? execCommand = null,
        string? busAddress = null,
        string? dataDir = null,
        DbusSessionHub? dbusHub = null)
    {
        _log = log;
        _sandbox = sandbox ?? (() => LinuxDataPaths.Sandbox);
        _homeDir = homeDir ?? (() => LinuxDataPaths.RealHome);
        _execCommand = execCommand ?? DefaultExecCommand;
        _busAddressOverride = busAddress;
        _dbusHub = dbusHub;
        _portalStatePath = string.IsNullOrWhiteSpace(dataDir) ? null : Path.Combine(dataDir, PortalStateFileName);
        if (_portalStatePath is not null)
            _portalAutostartGranted = File.Exists(_portalStatePath);
    }

    public string BackendName => _sandbox() is not null ? "portal" : "xdg-desktop";

    public bool IsEnabled()
    {
        if (_sandbox() is not null)
            return _portalAutostartGranted;

        return File.Exists(AutostartPath(_homeDir()));
    }

    public async Task<(bool Ok, bool Enabled, string Message)> SetAutostartAsync(bool enable, CancellationToken ct = default)
    {
        if (_sandbox() is not null)
            return await SetPortalAutostartAsync(enable, ct).ConfigureAwait(false);

        return SetXdgAutostart(_homeDir(), _execCommand(), enable);
    }

    public static string AutostartPath(string homeDir) =>
        Path.Combine(homeDir, ".config", "autostart", AutostartFileName);

    public static string BuildDesktopEntry(string execCommand) =>
        $"""
        [Desktop Entry]
        Type=Application
        Name=VibeSuperTonic Engine
        Comment=Keep the VibeSuperTonic speech daemon warm for instant hotkey reading
        Exec={execCommand}
        Terminal=false
        X-GNOME-Autostart-enabled=true
        """;

    public static (bool Ok, bool Enabled, string Message) SetXdgAutostart(string homeDir, string execCommand, bool enable)
    {
        if (string.IsNullOrWhiteSpace(homeDir))
            return (false, false, "cannot determine home directory for XDG autostart.");

        string path = AutostartPath(homeDir);
        try
        {
            if (enable)
            {
                AtomicFile.WriteAllText(path, BuildDesktopEntry(execCommand) + "\n");
                return (true, true, $"autostart enabled ({path}).");
            }

            if (File.Exists(path)) File.Delete(path);
            return (true, false, "autostart disabled.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, File.Exists(path), $"could not update autostart entry: {ex.Message}");
        }
    }

    /// <summary>
    /// Escapes a single argument for a desktop entry <c>Exec=</c> line per the
    /// XDG Desktop Entry Specification (field codes, quoted-arg specials, and
    /// string-level backslash escaping), matching <c>build/check-autostart.sh</c>.
    /// </summary>
    internal static string EscapeDesktopExecArg(string raw)
    {
        var sb = new StringBuilder(raw.Length + 8);
        sb.Append('"');
        foreach (char c in raw)
        {
            switch (c)
            {
                case '%': sb.Append("%%"); break;
                case '\\': sb.Append(@"\\\\"); break;
                case '"': sb.Append(@"\\"""); break;
                case '`': sb.Append(@"\\`"); break;
                case '$': sb.Append(@"\\$"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\r': sb.Append(@"\r"); break;
                case '\t': sb.Append(@"\t"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    internal static string BuildExecCommand(string? appImageFile, string stableBaseDir)
    {
        if (appImageFile is { Length: > 0 } img)
            return $"{EscapeDesktopExecArg(img)} daemon --preload";

        string exe = Path.Combine(stableBaseDir, "vibesupertonicd");
        return $"{EscapeDesktopExecArg(exe)} --preload";
    }

    private static string DefaultExecCommand() =>
        BuildExecCommand(LinuxDataPaths.AppImageFile, LinuxDataPaths.StableBaseDir);

    internal static string[] PortalCommandLineFor(LinuxDataPaths.SandboxPick? sandbox) =>
        sandbox is { Kind: LinuxDataPaths.SandboxKind.Flatpak }
            ? ["/app/lib/vibesupertonic/vibesupertonicd", "--preload"]
            : ["vibesupertonicd", "--preload"];

    private async Task<(bool Ok, bool Enabled, string Message)> SetPortalAutostartAsync(bool enable, CancellationToken ct)
    {
        Connection? ownedConnection = null;
        try
        {
            Connection? connection;
            if (_dbusHub is not null)
            {
                connection = await _dbusHub.GetConnectionAsync(ct).ConfigureAwait(false);
                if (connection is null)
                    return (false, _portalAutostartGranted, "no session bus is available for Background portal.");
            }
            else
            {
                string? address = _busAddressOverride ?? Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
                if (string.IsNullOrEmpty(address))
                    return (false, _portalAutostartGranted, "no session bus is available for Background portal.");

                ownedConnection = new Connection(address);
                await ownedConnection.ConnectAsync().ConfigureAwait(false);
                connection = ownedConnection;
            }

            var sandbox = _sandbox();

            var (code, results) = await PortalDbus.RequestAsync(
                connection,
                "vstbg",
                "RequestBackground",
                token => BuildRequestBackground(connection, token, enable, PortalCommandLineFor(sandbox)),
                TimeSpan.FromSeconds(30),
                ct).ConfigureAwait(false);

            if (code == 1)
                return (false, _portalAutostartGranted, "autostart permission was cancelled by the user.");
            if (code != 0)
                return (false, _portalAutostartGranted, $"Background portal returned status {code}.");

            bool granted = results.TryGetValue("autostart", out var v) && v.Type == VariantValueType.Bool
                ? v.GetBool()
                : enable;
            _portalAutostartGranted = granted;
            PersistPortalState(granted);
            string msg = granted ? "autostart enabled via desktop Background portal." : "autostart disabled via desktop Background portal.";
            _log($"autostart: {msg}");
            return (true, granted, msg);
        }
        catch (Exception ex)
        {
            _log($"autostart: Background portal failed: {ex.GetType().Name}: {ex.Message}");
            return (false, _portalAutostartGranted, $"Background portal failed: {ex.Message}");
        }
        finally
        {
            ownedConnection?.Dispose();
        }
    }

    private void PersistPortalState(bool granted)
    {
        if (_portalStatePath is null) return;
        try
        {
            if (granted) AtomicFile.WriteAllText(_portalStatePath, "1\n");
            else if (File.Exists(_portalStatePath)) File.Delete(_portalStatePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-fatal: the desktop portal itself still holds the grant.
        }
    }

    private static MessageBuffer BuildRequestBackground(
        Connection connection, string token, bool enable, string[] commandLine)
    {
        var options = new Dictionary<string, VariantValue>
        {
            ["handle_token"] = token,
            ["reason"] = "Keep VibeSuperTonic ready for instant global speech hotkeys",
            ["autostart"] = enable,
            ["commandline"] = new Array<string>(commandLine).AsVariantValue(),
        };

        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalDbus.PortalService,
            path: PortalDbus.PortalPath,
            @interface: BackgroundInterface,
            member: "RequestBackground",
            signature: "sa{sv}");
        writer.WriteString("");
        writer.WriteDictionary(options);
        return writer.CreateMessage();
    }
}
