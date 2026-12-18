using Tmds.DBus.Protocol;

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
    private const string PortalService = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private const string BackgroundInterface = "org.freedesktop.portal.Background";
    private const string RequestInterface = "org.freedesktop.portal.Request";
    public const string AutostartFileName = "vibesupertonic-daemon.desktop";

    private readonly Func<LinuxDataPaths.SandboxPick?> _sandbox;
    private readonly Func<string> _homeDir;
    private readonly Func<string> _execCommand;
    private readonly Action<string> _log;
    private readonly string? _busAddressOverride;
    private int _requestCounter;
    private bool _portalAutostartGranted;

    public PortalBackground(
        Action<string> log,
        Func<LinuxDataPaths.SandboxPick?>? sandbox = null,
        Func<string>? homeDir = null,
        Func<string>? execCommand = null,
        string? busAddress = null)
    {
        _log = log;
        _sandbox = sandbox ?? (() => LinuxDataPaths.Sandbox);
        _homeDir = homeDir ?? (() => LinuxDataPaths.RealHome);
        _execCommand = execCommand ?? DefaultExecCommand;
        _busAddressOverride = busAddress;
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
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, BuildDesktopEntry(execCommand) + "\n");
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

    private static string DefaultExecCommand()
    {
        if (LinuxDataPaths.AppImageFile is { Length: > 0 } img)
            return $"\"{img}\" --daemon --preload";

        string exe = Path.Combine(LinuxDataPaths.StableBaseDir, "vibesupertonicd");
        return $"\"{exe}\" --preload";
    }

    private async Task<(bool Ok, bool Enabled, string Message)> SetPortalAutostartAsync(bool enable, CancellationToken ct)
    {
        string? address = _busAddressOverride ?? Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (string.IsNullOrEmpty(address))
            return (false, _portalAutostartGranted, "no session bus is available for Background portal.");

        try
        {
            using var connection = new Connection(address);
            await connection.ConnectAsync().ConfigureAwait(false);
            string sender = connection.UniqueName![1..].Replace('.', '_');
            string token = $"vstbg{Environment.ProcessId}_{Interlocked.Increment(ref _requestCounter)}";
            string requestPath = $"/org/freedesktop/portal/desktop/request/{sender}/{token}";

            var tcs = new TaskCompletionSource<(uint Code, Dictionary<string, VariantValue> Results)>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using var sub = await connection.AddMatchAsync(
                new MatchRule { Type = MessageType.Signal, Interface = RequestInterface, Member = "Response", Path = requestPath },
                (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    uint code = r.ReadUInt32();
                    var results = r.ReadDictionaryOfStringToVariantValue();
                    return (code, results);
                },
                (Exception? ex, (uint Code, Dictionary<string, VariantValue> Results) e, object? _, object? _) =>
                {
                    if (ex is not null) tcs.TrySetException(ex);
                    else tcs.TrySetResult(e);
                },
                flags: ObserverFlags.None,
                emitOnCapturedContext: false).ConfigureAwait(false);

            await connection.CallMethodAsync(BuildRequestBackground(connection, token, enable)).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var (code, results) = await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);

            if (code == 1)
                return (false, _portalAutostartGranted, "autostart permission was cancelled by the user.");
            if (code != 0)
                return (false, _portalAutostartGranted, $"Background portal returned status {code}.");

            bool granted = results.TryGetValue("autostart", out var v) && v.Type == VariantValueType.Bool
                ? v.GetBool()
                : enable;
            _portalAutostartGranted = granted;
            string msg = granted ? "autostart enabled via desktop Background portal." : "autostart disabled via desktop Background portal.";
            _log($"autostart: {msg}");
            return (true, granted, msg);
        }
        catch (Exception ex)
        {
            _log($"autostart: Background portal failed: {ex.GetType().Name}: {ex.Message}");
            return (false, _portalAutostartGranted, $"Background portal failed: {ex.Message}");
        }
    }

    private static MessageBuffer BuildRequestBackground(Connection connection, string token, bool enable)
    {
        var options = new Dictionary<string, VariantValue>
        {
            ["handle_token"] = token,
            ["reason"] = "Keep VibeSuperTonic ready for instant global speech hotkeys",
            ["autostart"] = enable,
            ["commandline"] = new Array<string>(["vibesupertonicd", "--preload"]).AsVariantValue(),
        };

        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalService,
            path: PortalPath,
            @interface: BackgroundInterface,
            member: "RequestBackground",
            signature: "sa{sv}");
        writer.WriteString("");
        writer.WriteDictionary(options);
        return writer.CreateMessage();
    }
}
