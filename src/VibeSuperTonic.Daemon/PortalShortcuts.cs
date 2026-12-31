using System.Diagnostics;
using System.Text;
using Tmds.DBus.Protocol;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;

namespace VibeSuperTonic.Daemon;

public enum ShortcutsBackend
{
    Off,
    Portal,
    Desktop,
    Unavailable,
}

/// <summary>
/// Global keyboard shortcut coordinator backed by
/// <c>org.freedesktop.portal.GlobalShortcuts</c> v1/v2 with mutual-exclusion
/// arbitration against desktop-level bindings (<c>keybindings.sh</c>) via
/// <c>ShortcutsMode</c> (<c>auto</c>/<c>portal</c>/<c>desktop</c>/<c>off</c>).
///
/// <para><b>Never writes raw <c>org.kde.kglobalaccel</c> D-Bus methods</b>:
/// malformed kglobalaccel write calls SIGABRT <c>kwin_wayland</c> on Plasma 6.
/// Live editing on Plasma 6 / GNOME 48+ goes strictly through
/// <c>GlobalShortcuts.ConfigureShortcuts</c> (v2), and unsandboxed Cinnamon
/// edits go through <c>keybindings.sh --set</c>.</para>
/// </summary>
internal sealed class PortalShortcuts : IDisposable
{
    public const string PortalService = "org.freedesktop.portal.Desktop";
    public const string PortalPath = "/org/freedesktop/portal/desktop";
    public const string GlobalShortcutsInterface = "org.freedesktop.portal.GlobalShortcuts";
    public const string HostRegistryInterface = "org.freedesktop.host.portal.Registry";
    public const string RequestInterface = "org.freedesktop.portal.Request";
    public const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    public const string AppId = "io.github.hananel_hazan.VibeSuperTonic";

    private readonly Func<Request, Response> _invoke;
    private readonly Func<string> _getMode;
    private readonly PortalBackground _background;
    private readonly Action<string> _log;
    private readonly Func<LinuxDataPaths.SandboxPick?> _sandbox;
    private readonly Func<string> _homeDir;
    private readonly Func<string?> _desktopEnv;
    private readonly string? _busAddressOverride;

    private readonly object _lock = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Dictionary<string, string> _activeTriggers = new(StringComparer.OrdinalIgnoreCase);

    private Connection? _connection;
    private IDisposable? _activatedSub;
    private IDisposable? _changedSub;
    private string? _sessionHandle;
    private int _portalVersion;
    private ShortcutsBackend _activeBackend = ShortcutsBackend.Desktop;
    private string _statusNote = "not started";
    private string? _lastSyncError;
    private int _sessionCounter;
    private bool _disposed;

    public PortalShortcuts(
        Func<Request, Response> invoke,
        Func<string> getMode,
        PortalBackground background,
        Action<string> log,
        Func<LinuxDataPaths.SandboxPick?>? sandbox = null,
        Func<string>? homeDir = null,
        Func<string?>? desktopEnv = null,
        string? busAddress = null)
    {
        _invoke = invoke;
        _getMode = getMode;
        _background = background;
        _log = log;
        _sandbox = sandbox ?? (() => LinuxDataPaths.Sandbox);
        _homeDir = homeDir ?? (() => LinuxDataPaths.RealHome);
        _desktopEnv = desktopEnv ?? (() => Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"));
        _busAddressOverride = busAddress;
    }

    public int PortalVersion { get { lock (_lock) return _portalVersion; } }
    public ShortcutsBackend ActiveBackend { get { lock (_lock) return _activeBackend; } }

    public static string NormalizeMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return "auto";
        string trimmed = mode.Trim().ToLowerInvariant();
        return SettingsSchema.ShortcutsModes.Contains(trimmed) ? trimmed : "auto";
    }

    /// <summary>
    /// Decide which shortcut backend is active so portal shortcuts and desktop
    /// (<c>keybindings.sh</c>) bindings never double-fire.
    /// </summary>
    public static ShortcutsBackend DecideBackend(
        string? rawMode,
        int portalVersion,
        bool hasDesktopBindings,
        bool sandboxed)
    {
        string mode = NormalizeMode(rawMode);
        return mode switch
        {
            "off" => ShortcutsBackend.Off,
            "portal" => portalVersion >= 1 ? ShortcutsBackend.Portal : ShortcutsBackend.Unavailable,
            "desktop" => ShortcutsBackend.Desktop,
            // auto: keep existing desktop bindings when present so upgrading users never double-fire;
            // otherwise prefer the GlobalShortcuts portal when available (v1/v2).
            _ => hasDesktopBindings && !sandboxed
                ? ShortcutsBackend.Desktop
                : portalVersion >= 1
                    ? ShortcutsBackend.Portal
                    : ShortcutsBackend.Desktop,
        };
    }

    /// <summary>Detect normalized desktop family from <c>$XDG_CURRENT_DESKTOP</c>.</summary>
    public static string DetectDesktop(string? xdgCurrentDesktop)
    {
        if (string.IsNullOrWhiteSpace(xdgCurrentDesktop)) return "unknown";
        string upper = xdgCurrentDesktop.ToUpperInvariant();
        if (upper.Contains("KDE") || upper.Contains("PLASMA")) return "kde";
        if (upper.Contains("CINNAMON") || upper.Contains("X-CINNAMON")) return "cinnamon";
        if (upper.Contains("GNOME")) return "gnome";
        if (upper.Contains("XFCE")) return "xfce";
        if (upper.Contains("HYPRLAND")) return "hyprland";
        if (upper.Contains("SWAY")) return "sway";
        return xdgCurrentDesktop.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Format an XDG GlobalShortcuts trigger (such as <c>CTRL+ALT+Page_Down</c>
    /// or <c>LOGO+SHIFT+grave</c>) into human-readable key text (<c>Ctrl+Alt+PgDn</c>).
    /// Already human-readable descriptions (e.g. from KDE Plasma's <c>trigger_description</c>)
    /// are preserved cleanly.
    /// </summary>
    public static string FormatTriggerForDisplay(string? trigger)
    {
        if (string.IsNullOrWhiteSpace(trigger)) return "Not set";
        string trimmed = trigger.Trim();
        if (!trimmed.Contains('+'))
            return MapKeyToken(trimmed);

        var parts = trimmed.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sb = new StringBuilder();
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append('+');
            sb.Append(MapKeyToken(parts[i]));
        }
        return sb.ToString();
    }

    private static string MapKeyToken(string token) => token.ToUpperInvariant() switch
    {
        "CTRL" or "CONTROL" => "Ctrl",
        "ALT" => "Alt",
        "SHIFT" => "Shift",
        "LOGO" or "SUPER" or "META" => "Super",
        "GRAVE" => "`",
        "ASCIITILDE" => "~",
        "EQUAL" => "=",
        "MINUS" => "-",
        "PAGE_DOWN" or "PGDOWN" or "NEXT" => "PgDn",
        "PAGE_UP" or "PGUP" or "PRIOR" => "PgUp",
        "SEMICOLON" => ";",
        "SPACE" => "Space",
        _ => token.Length == 1 ? token.ToUpperInvariant() : token,
    };

    /// <summary>
    /// Best-effort check for existing desktop bindings installed by
    /// <c>keybindings.sh</c> so <c>auto</c> mode never double-fires them alongside
    /// the GlobalShortcuts portal.
    /// </summary>
    public static bool HasDesktopBindings(string? homeDir)
    {
        if (string.IsNullOrWhiteSpace(homeDir)) return false;
        try
        {
            string kdeConfig = Path.Combine(homeDir, ".config", "kglobalshortcutsrc");
            if (File.Exists(kdeConfig))
            {
                string content = File.ReadAllText(kdeConfig);
                if (content.Contains("vibesupertonic", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            string desktopRead = Path.Combine(homeDir, ".local", "share", "applications", "vibesupertonic-read.desktop");
            if (File.Exists(desktopRead))
                return true;

            string desktopLegacy = Path.Combine(homeDir, ".local", "share", "applications", "vibesupertonic-toggle.desktop");
            if (File.Exists(desktopLegacy))
                return true;

            string desktopCombined = Path.Combine(homeDir, ".local", "share", "applications", "vibesupertonic.desktop");
            if (File.Exists(desktopCombined))
            {
                string content = File.ReadAllText(desktopCombined);
                if (content.Contains("[Desktop Action Read]", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sandboxed or unreadable home: assume none visible.
        }
        return false;
    }

    public async Task StartAsync(CancellationToken ct = default) => await SyncAsync(ct).ConfigureAwait(false);

    public void OnConfigChanged() => _ = SyncAsync();

    public async Task SyncAsync(CancellationToken ct = default)
    {
        CancellationTokenSource? syncCts;
        lock (_lock)
        {
            if (_disposed || ct.IsCancellationRequested) return;
            syncCts = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, ct);
        }

        using (syncCts)
        {
            CancellationToken token = syncCts.Token;
            try { await _syncGate.WaitAsync(token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }

            try
            {
                var sandbox = _sandbox();
                bool sandboxed = sandbox is not null;
                bool hasDesktop = !sandboxed && HasDesktopBindings(_homeDir());
                string mode = NormalizeMode(_getMode());

                // Only probe D-Bus when the portal could actually be chosen; when
                // mode is off/desktop (or auto with existing desktop bindings) skip
                // opening a throwaway bus connection. Also reuse the cached version
                // if a portal session is already live.
                bool mayUsePortal = mode == "portal" || (mode == "auto" && (sandboxed || !hasDesktop));
                int portalVer;
                if (!mayUsePortal)
                {
                    lock (_lock) portalVer = _portalVersion;
                }
                else
                {
                    bool hasLiveSession;
                    lock (_lock)
                    {
                        hasLiveSession = _connection is not null && _sessionHandle is not null && _portalVersion >= 1;
                        portalVer = _portalVersion;
                    }
                    if (!hasLiveSession)
                        portalVer = await ProbePortalVersionAsync(token).ConfigureAwait(false);
                }

                var decided = DecideBackend(mode, portalVer, hasDesktop, sandboxed);

                lock (_lock)
                {
                    if (_disposed || token.IsCancellationRequested) return;
                    _portalVersion = portalVer;
                    _activeBackend = decided;
                }

                if (decided != ShortcutsBackend.Portal)
                {
                    ClosePortalSession();
                    lock (_lock)
                    {
                        _lastSyncError = null;
                        _statusNote = decided switch
                        {
                            ShortcutsBackend.Off => "Global shortcuts in the daemon are off (ShortcutsMode=off).",
                            ShortcutsBackend.Unavailable => "ShortcutsMode=portal was requested, but org.freedesktop.portal.GlobalShortcuts is not available on this desktop.",
                            ShortcutsBackend.Desktop when hasDesktop => "Using existing desktop shortcuts (keybindings.sh); portal registration skipped to avoid double-firing.",
                            _ => "Using desktop shortcuts (keybindings.sh / sandbox-setup.sh).",
                        };
                    }
                    return;
                }

                await EnsurePortalSessionAsync(sandboxed, token).ConfigureAwait(false);
                lock (_lock) _lastSyncError = null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || _disposed)
            {
            }
            catch (Exception ex) when (!_disposed)
            {
                string errMsg = $"{ex.GetType().Name}: {ex.Message}";
                bool shouldLog;
                lock (_lock)
                {
                    shouldLog = !string.Equals(_lastSyncError, errMsg, StringComparison.Ordinal);
                    _lastSyncError = errMsg;
                    _statusNote = $"GlobalShortcuts portal setup failed: {ex.Message}";
                }
                if (shouldLog)
                    _log($"shortcuts: sync failed: {errMsg}");
            }
            finally
            {
                try { _syncGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public ShortcutsPayload Snapshot()
    {
        var sandbox = _sandbox();
        bool sandboxed = sandbox is not null;
        bool hasDesktop = !sandboxed && HasDesktopBindings(_homeDir());
        string mode = NormalizeMode(_getMode());
        string desktop = DetectDesktop(_desktopEnv());
        string? setupCmd = sandbox is not null
            ? LinuxDataPaths.SetupCommand(sandbox, "bind")
            : null;

        int portalVer;
        ShortcutsBackend backend;
        string note;
        Dictionary<string, string> triggers;
        lock (_lock)
        {
            portalVer = _portalVersion;
            backend = _activeBackend;
            note = _statusNote;
            triggers = new Dictionary<string, string>(_activeTriggers, StringComparer.OrdinalIgnoreCase);
        }

        var bindings = new List<ShortcutBindingEntry>(ShortcutActions.All.Count);
        foreach (var action in ShortcutActions.All)
        {
            string trigger = triggers.TryGetValue(action.Id, out string? active) && !string.IsNullOrWhiteSpace(active)
                ? FormatTriggerForDisplay(active)
                : action.DefaultDisplayShortcut;
            bindings.Add(new ShortcutBindingEntry(
                action.Id,
                action.Label,
                trigger,
                action.DefaultDisplayShortcut,
                action.CtlCommandArgs));
        }

        return new ShortcutsPayload(
            Mode: mode,
            ActiveBackend: backend.ToString().ToLowerInvariant(),
            PortalVersion: portalVer,
            Desktop: desktop,
            SandboxKind: sandbox?.Kind.ToString().ToLowerInvariant(),
            HasDesktopBindings: hasDesktop,
            AutostartEnabled: _background.IsEnabled(),
            AutostartBackend: _background.BackendName,
            SetupCommand: setupCmd,
            StatusNote: note,
            Bindings: bindings);
    }

    public async Task<Response> ConfigureAsync(string? command)
    {
        string cmd = (command ?? "").Trim();

        if (cmd.Equals("autostart:on", StringComparison.OrdinalIgnoreCase)
            || cmd.Equals("autostart:off", StringComparison.OrdinalIgnoreCase))
        {
            bool enable = cmd.EndsWith(":on", StringComparison.OrdinalIgnoreCase);
            var (ok, _, msg) = await _background.SetAutostartAsync(enable, _stopping.Token).ConfigureAwait(false);
            return new Response
            {
                Ok = ok,
                Notice = ok ? msg : null,
                Error = ok ? null : msg,
                Shortcuts = Snapshot(),
            };
        }

        if (cmd.StartsWith("set:", StringComparison.OrdinalIgnoreCase))
        {
            return RunDesktopSet(cmd[4..]);
        }

        if (cmd.Equals("reset", StringComparison.OrdinalIgnoreCase))
        {
            return RunDesktopReset();
        }

        // Default: trigger XDG GlobalShortcuts portal configuration (v2 ConfigureShortcuts or v1 BindShortcuts).
        await SyncAsync().ConfigureAwait(false);

        Connection? conn;
        string? session;
        int ver;
        lock (_lock)
        {
            conn = _connection;
            session = _sessionHandle;
            ver = _portalVersion;
        }

        if (conn is null || session is null || ver < 1)
        {
            return new Response
            {
                Ok = false,
                Error = "GlobalShortcuts portal session is not active (check ShortcutsMode and desktop portal support).",
                Shortcuts = Snapshot(),
            };
        }

        try
        {
            if (ver >= 2)
            {
                await conn.CallMethodAsync(BuildConfigureShortcuts(conn, session)).ConfigureAwait(false);
                await RefreshPortalListAsync(conn, session).ConfigureAwait(false);
                return new Response
                {
                    Ok = true,
                    Notice = "Opened desktop Global Shortcuts configuration.",
                    Shortcuts = Snapshot(),
                };
            }

            // Portal v1: re-invoke BindShortcuts.
            var bound = await PortalRequestAsync(
                conn, "BindShortcuts",
                token => BuildBindShortcuts(conn, session, token),
                TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            ApplyShortcutsVariant(bound);
            return new Response
            {
                Ok = true,
                Notice = "Updated Global Shortcuts via portal v1.",
                Shortcuts = Snapshot(),
            };
        }
        catch (Exception ex)
        {
            _log($"shortcuts: configure failed: {ex.GetType().Name}: {ex.Message}");
            return new Response
            {
                Ok = false,
                Error = $"Could not open desktop shortcut configuration: {ex.Message}",
                Shortcuts = Snapshot(),
            };
        }
    }

    private Response RunDesktopSet(string spec)
    {
        if (_sandbox() is not null)
        {
            return new Response
            {
                Ok = false,
                Error = "Cannot edit host desktop shortcuts from inside a sandbox. Run sandbox-setup.sh bind --set on the host.",
                Shortcuts = Snapshot(),
            };
        }

        int eq = spec.IndexOf('=');
        if (eq <= 0 || eq >= spec.Length - 1)
            return Response.Fail("Expected format set:<ActionId>=<Accelerator>.");

        string actionId = spec[..eq].Trim();
        string accel = spec[(eq + 1)..].Trim();
        if (ShortcutActions.FindById(actionId) is not { } action)
            return Response.Fail($"Unknown shortcut action '{actionId}'.");

        string? script = FindKeybindingsScript();
        if (script is null)
            return Response.Fail("keybindings.sh was not found beside this installation.");

        var (exitCode, output) = RunProcess("bash", [script, "bind", "--set", $"{action.Id}={accel}"]);
        if (exitCode != 0)
            return new Response { Ok = false, Error = $"keybindings.sh failed: {output}", Shortcuts = Snapshot() };

        lock (_lock) _activeTriggers[action.Id] = accel;
        return new Response
        {
            Ok = true,
            Notice = $"Updated {action.Label} to {FormatTriggerForDisplay(accel)}.",
            Shortcuts = Snapshot(),
        };
    }

    private Response RunDesktopReset()
    {
        if (_sandbox() is not null)
            return Response.Fail("Cannot reset host desktop shortcuts from inside a sandbox.");

        string? script = FindKeybindingsScript();
        if (script is null)
            return Response.Fail("keybindings.sh was not found beside this installation.");

        var (exitCode, output) = RunProcess("bash", [script, "bind", "--reset-bindings"]);
        if (exitCode != 0)
            return new Response { Ok = false, Error = $"keybindings.sh failed: {output}", Shortcuts = Snapshot() };

        lock (_lock) _activeTriggers.Clear();
        return new Response
        {
            Ok = true,
            Notice = "Reset desktop shortcuts to defaults.",
            Shortcuts = Snapshot(),
        };
    }

    private static string? FindKeybindingsScript()
    {
        string beside = Path.Combine(LinuxDataPaths.BaseDir, "keybindings.sh");
        if (File.Exists(beside)) return beside;
        string buildPath = Path.Combine(LinuxDataPaths.BaseDir, "build", "keybindings.sh");
        return File.Exists(buildPath) ? buildPath : null;
    }

    private static (int ExitCode, string Output) RunProcess(string file, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            if (proc is null) return (-1, "failed to launch process");
            // Drain both pipes concurrently BEFORE waiting so a child that
            // writes >64 KB to stderr while we wait on stdout cannot deadlock.
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(10_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(2_000); } catch { }
                return (-1, "timed out");
            }
            string stdout = stdoutTask.Wait(2_000) ? stdoutTask.Result : "";
            string stderr = stderrTask.Wait(2_000) ? stderrTask.Result : "";
            string combined = (stderr.Length > 0 ? stderr : stdout).Trim();
            return (proc.ExitCode, combined);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private async Task<int> ProbePortalVersionAsync(CancellationToken ct = default)
    {
        string? address = _busAddressOverride ?? Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (string.IsNullOrEmpty(address)) return 0;

        try
        {
            using var conn = new Connection(address);
            var connectTask = conn.ConnectAsync().AsTask();
            _ = connectTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            await connectTask.WaitAsync(ct).ConfigureAwait(false);

            MessageBuffer Build()
            {
                using var w = conn.GetMessageWriter();
                w.WriteMethodCallHeader(PortalService, PortalPath, PropertiesInterface, "Get", "ss");
                w.WriteString(GlobalShortcutsInterface);
                w.WriteString("version");
                return w.CreateMessage();
            }

            var callTask = conn.CallMethodAsync(Build(), (Message m, object? _) =>
            {
                var v = m.GetBodyReader().ReadVariantValue();
                return v.Type == VariantValueType.UInt32 ? v.GetUInt32() : 0u;
            });
            _ = callTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            uint version = await callTask.WaitAsync(ct).ConfigureAwait(false);
            return (int)version;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return 0;
        }
    }

    private async Task EnsurePortalSessionAsync(bool sandboxed, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_connection is not null && _sessionHandle is not null)
                return;
        }

        string? address = _busAddressOverride ?? Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (string.IsNullOrEmpty(address)) return;

        Connection? conn = null;
        IDisposable? activatedSub = null;
        IDisposable? changedSub = null;
        try
        {
            conn = new Connection(address);
            var connectTask = conn.ConnectAsync().AsTask();
            _ = connectTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            await connectTask.WaitAsync(ct).ConfigureAwait(false);

            // Unsandboxed apps on xdg-desktop-portal >= 1.20 must register their AppId first.
            if (!sandboxed)
            {
                try
                {
                    var regTask = conn.CallMethodAsync(BuildHostRegister(conn));
                    _ = regTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    await regTask.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (DBusException)
                {
                    // Expected on xdg-desktop-portal < 1.20 where host Registry does not exist.
                }
            }

            string sessionToken = $"vstgs_{Environment.ProcessId}_{Interlocked.Increment(ref _sessionCounter)}";
            var created = await PortalRequestAsync(
                conn, "CreateSession",
                token => BuildCreateSession(conn, token, sessionToken),
                TimeSpan.FromSeconds(10),
                ct).ConfigureAwait(false);

            if (!created.TryGetValue("session_handle", out var handleVal))
                throw new InvalidOperationException("CreateSession returned no session_handle.");
            string session = handleVal.GetString();

            var actTask = conn.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal,
                    Interface = GlobalShortcutsInterface,
                    Member = "Activated",
                    Path = PortalPath,
                },
                (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    string sess = r.ReadObjectPathAsString();
                    string shortcutId = r.ReadString();
                    return (sess, shortcutId);
                },
                (Exception? ex, (string Session, string ShortcutId) evt, object? _, object? _) =>
                {
                    if (ex is not null || evt.Session != session) return;
                    OnShortcutActivated(evt.ShortcutId);
                },
                flags: ObserverFlags.None,
                emitOnCapturedContext: false).AsTask();
            _ = actTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            activatedSub = await actTask.WaitAsync(ct).ConfigureAwait(false);

            var chgTask = conn.AddMatchAsync(
                new MatchRule
                {
                    Type = MessageType.Signal,
                    Interface = GlobalShortcutsInterface,
                    Member = "ShortcutsChanged",
                    Path = PortalPath,
                },
                (Message m, object? _) =>
                {
                    var r = m.GetBodyReader();
                    string sess = r.ReadObjectPathAsString();
                    var map = ReadShortcutList(ref r);
                    return (sess, map);
                },
                (Exception? ex, (string Session, Dictionary<string, string> Map) evt, object? _, object? _) =>
                {
                    if (ex is not null || evt.Session != session) return;
                    lock (_lock)
                    {
                        _activeTriggers.Clear();
                        foreach (var (k, v) in evt.Map)
                            if (k.Length > 0 && v.Length > 0) _activeTriggers[k] = v;
                    }
                },
                flags: ObserverFlags.None,
                emitOnCapturedContext: false).AsTask();
            _ = chgTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            changedSub = await chgTask.WaitAsync(ct).ConfigureAwait(false);

            await RefreshPortalListAsync(conn, session, ct).ConfigureAwait(false);

            bool needsBind;
            lock (_lock) needsBind = _activeTriggers.Count < ShortcutActions.All.Count;
            if (needsBind)
            {
                var bound = await PortalRequestAsync(
                    conn, "BindShortcuts",
                    token => BuildBindShortcuts(conn, session, token),
                    TimeSpan.FromSeconds(15),
                    ct).ConfigureAwait(false);
                ApplyShortcutsVariant(bound);
            }

            lock (_lock)
            {
                if (_disposed || ct.IsCancellationRequested) return;
                _connection = conn;
                _sessionHandle = session;
                _activatedSub = activatedSub;
                _changedSub = changedSub;
                _statusNote = $"Active via XDG GlobalShortcuts portal v{_portalVersion}.";
            }
            conn = null;
            activatedSub = null;
            changedSub = null;
            _log($"shortcuts: active via GlobalShortcuts portal v{_portalVersion}");
        }
        finally
        {
            try { activatedSub?.Dispose(); } catch { }
            try { changedSub?.Dispose(); } catch { }
            conn?.Dispose();
        }
    }

    private void OnShortcutActivated(string shortcutId)
    {
        if (ShortcutActions.FindById(shortcutId) is not { } action) return;
        _ = Task.Run(() =>
        {
            try
            {
                var reply = _invoke(action.BuildRequest());
                if (!reply.Ok) _log($"shortcuts: {action.Id} failed: {reply.Error}");
            }
            catch (Exception ex)
            {
                _log($"shortcuts: {action.Id} threw: {ex.Message}");
            }
        });
    }

    private async Task RefreshPortalListAsync(Connection conn, string session, CancellationToken ct = default)
    {
        var listed = await PortalRequestAsync(
            conn, "ListShortcuts",
            token => BuildListShortcuts(conn, session, token),
            TimeSpan.FromSeconds(10),
            ct).ConfigureAwait(false);
        ApplyShortcutsVariant(listed);
    }

    private void ApplyShortcutsVariant(Dictionary<string, VariantValue> results)
    {
        if (!results.TryGetValue("shortcuts", out var shortcutsVal)) return;
        if (shortcutsVal.Type != VariantValueType.Array) return;

        lock (_lock)
        {
            _activeTriggers.Clear();
            for (int i = 0; i < shortcutsVal.Count; i++)
            {
                var pair = shortcutsVal.GetItem(i);
                if (pair.Count < 2) continue;
                string id = pair.GetItem(0).GetString();
                var meta = pair.GetItem(1);
                string desc = ExtractTriggerDescription(meta);
                if (id.Length > 0 && desc.Length > 0)
                    _activeTriggers[id] = desc;
            }
        }
    }

    private static string ExtractTriggerDescription(VariantValue dict)
    {
        if (dict.Type != VariantValueType.Dictionary) return "";
        try
        {
            var map = dict.GetDictionary<string, VariantValue>();
            if (map.TryGetValue("trigger_description", out var td) && td.Type == VariantValueType.String)
                return td.GetString();
            if (map.TryGetValue("preferred_trigger", out var pt) && pt.Type == VariantValueType.String)
                return pt.GetString();
        }
        catch { /* ignore malformed metadata */ }
        return "";
    }

    private static Dictionary<string, string> ReadShortcutList(ref Reader reader)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ArrayEnd end = reader.ReadArrayStart(DBusType.Struct);
        while (reader.HasNext(end))
        {
            reader.AlignStruct();
            string id = reader.ReadString();
            var props = reader.ReadDictionaryOfStringToVariantValue();
            if (props.TryGetValue("trigger_description", out var td) && td.Type == VariantValueType.String)
                result[id] = td.GetString();
            else if (props.TryGetValue("preferred_trigger", out var pt) && pt.Type == VariantValueType.String)
                result[id] = pt.GetString();
        }
        return result;
    }

    private async Task<Dictionary<string, VariantValue>> PortalRequestAsync(
        Connection connection, string member,
        Func<string, MessageBuffer> build, TimeSpan patience,
        CancellationToken ct = default)
    {
        CancellationToken token = ct.CanBeCanceled ? ct : _stopping.Token;
        var (code, results) = await PortalDbus.RequestAsync(
            connection, "vstgs", member, build, patience, token).ConfigureAwait(false);
        if (code != 0)
            throw new InvalidOperationException($"{member}: portal returned code {code}");
        return results;
    }

    private static MessageBuffer BuildHostRegister(Connection conn)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(PortalService, PortalPath, HostRegistryInterface, "Register", "sa{sv}");
        w.WriteString(AppId);
        w.WriteDictionary(new Dictionary<string, VariantValue>());
        return w.CreateMessage();
    }

    private static MessageBuffer BuildCreateSession(Connection conn, string token, string sessionToken)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(PortalService, PortalPath, GlobalShortcutsInterface, "CreateSession", "a{sv}");
        w.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["handle_token"] = token,
            ["session_handle_token"] = sessionToken,
        });
        return w.CreateMessage();
    }

    private static MessageBuffer BuildListShortcuts(Connection conn, string session, string token)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(PortalService, PortalPath, GlobalShortcutsInterface, "ListShortcuts", "oa{sv}");
        w.WriteObjectPath(session);
        w.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = token });
        return w.CreateMessage();
    }

    private static MessageBuffer BuildBindShortcuts(Connection conn, string session, string token)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(PortalService, PortalPath, GlobalShortcutsInterface, "BindShortcuts", "oa(sa{sv})sa{sv}");
        w.WriteObjectPath(session);

        var arrStart = w.WriteArrayStart(DBusType.Struct);
        foreach (var action in ShortcutActions.All)
        {
            w.WriteStructureStart();
            w.WriteString(action.Id);
            w.WriteDictionary(new Dictionary<string, VariantValue>
            {
                ["description"] = action.FullName,
                ["preferred_trigger"] = action.DefaultPortalTrigger,
            });
        }
        w.WriteArrayEnd(arrStart);

        w.WriteString(""); // parent_window
        w.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = token });
        return w.CreateMessage();
    }

    private static MessageBuffer BuildConfigureShortcuts(Connection conn, string session)
    {
        using var w = conn.GetMessageWriter();
        w.WriteMethodCallHeader(PortalService, PortalPath, GlobalShortcutsInterface, "ConfigureShortcuts", "osa{sv}");
        w.WriteObjectPath(session);
        w.WriteString("");
        w.WriteDictionary(new Dictionary<string, VariantValue>());
        return w.CreateMessage();
    }

    private void ClosePortalSession()
    {
        Connection? conn;
        IDisposable? s1;
        IDisposable? s2;
        lock (_lock)
        {
            conn = _connection;
            s1 = _activatedSub;
            s2 = _changedSub;
            _connection = null;
            _activatedSub = null;
            _changedSub = null;
            _sessionHandle = null;
        }
        try { s1?.Dispose(); } catch { }
        try { s2?.Dispose(); } catch { }
        try { conn?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _stopping.Cancel(); } catch (ObjectDisposedException) { }
        ClosePortalSession();
        // Wait briefly for any in-flight SyncAsync to exit before releasing the
        // synchronization primitives so it never hits ObjectDisposedException on
        // _stopping.Token while mid-call.
        if (_syncGate.Wait(TimeSpan.FromMilliseconds(500)))
        {
            _stopping.Dispose();
            _syncGate.Dispose();
        }
    }
}
