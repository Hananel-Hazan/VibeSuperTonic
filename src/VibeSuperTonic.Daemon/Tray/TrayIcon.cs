using System.Diagnostics;
using Tmds.DBus.Protocol;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Updates;

namespace VibeSuperTonic.Daemon.Tray;

/// <summary>
/// The tray icon, owned by the daemon because it has to exist while the window
/// is closed.
///
/// <para><b>R-1 holds by construction here, not by discipline.</b> This class is
/// given a way to <em>subscribe</em> and a way to <em>invoke a verb</em>, and no
/// reference to <c>SpeechSession</c> at all — so the hazard the plan names, tray
/// code reading pipeline state directly because it happens to be in the same
/// process, is not available to it. Every menu row below calls a verb
/// <c>vst-ctl</c> also has.</para>
///
/// <para><b><c>DBUS_SESSION_BUS_ADDRESS</c> is the new <c>$DISPLAY</c>.</b> A
/// process's environment is fixed for its life, so a daemon started outside a
/// session — <c>systemd --user</c>, a bare shell, a script — will never find the
/// session bus, and re-checking returns the same answer forever. In the ordinary
/// path <c>vst-ctl</c> starts the daemon from inside the session and it inherits
/// the variable, so the common case works by construction. Two rules regardless,
/// both of them here: the daemon <b>must not refuse to start</b> without a
/// session bus, and the absence must be visible in <c>status</c> rather than
/// presenting as a tray that silently never appears.</para>
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const string WellKnownKde = "org.kde.StatusNotifierWatcher";
    private const string WellKnownX = "org.x.StatusNotifierWatcher";
    private const string WatcherInterface = "org.kde.StatusNotifierWatcher";
    private const string WatcherPath = "/StatusNotifierWatcher";
    private const string ItemInterface = "org.kde.StatusNotifierItem";

    private readonly Func<Request, Response> _invoke;
    /// <summary>
    /// Clicks still run one at a time, in the order made, as they did on the bus
    /// loop. Without it a second click made to cancel a slow capture ran beside
    /// the first, took the Speak path too, and with AutoCopy sent a second Ctrl+C
    /// (the batch 2 review of item 58).
    /// </summary>
    private readonly SemaphoreSlim _clicks = new(1, 1);
    private readonly Func<bool> _uiAttached;
    private readonly Action<string> _log;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _watcherGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly DbusSessionHub _hub;
    private readonly bool _ownsHub;
    private CancellationTokenSource? _watcherStopping;
    private bool _disposed;

    private Connection? _connection;
    private TrayMenu? _menu;
    private IDisposable? _kdeWatchSub;
    private IDisposable? _xWatchSub;
    private string? _watcher;
    private string? _busName;
    private string? _watcherOwner;
    private string _status = "not started";

    private TrayState _state = TrayState.Idle;
    private bool _paused;
    private string _notice = "";
    private int _sentences;

    /// <param name="raiseWindow">
    /// Ask the open window to come to the front. A separate action rather than
    /// another <see cref="Request"/> because there is no window on the other end
    /// of a socket to answer one: this reaches the UI through the event stream
    /// it is already subscribed to.
    /// </param>
    public TrayIcon(
        Func<Request, Response> invoke,
        Func<bool> uiAttached,
        Action<string> log,
        Action? raiseWindow = null,
        Func<IReadOnlyDictionary<string, string?>>? windowSession = null,
        Action? updateNow = null,
        Action? githubUpdateNow = null,
        DbusSessionHub? dbusHub = null)
    {
        _updateNow = updateNow ?? (() => { });
        _githubUpdateNow = githubUpdateNow ?? (() => { });
        _invoke = invoke;
        _uiAttached = uiAttached;
        _log = log;
        _raiseWindow = raiseWindow ?? (() => { });
        _windowSession = windowSession;
        _ownsHub = dbusHub is null;
        _hub = dbusHub ?? new DbusSessionHub(log);
        _hub.Disconnected += OnHubDisconnected;
        _hub.Reconnected += OnHubReconnected;
    }

    /// <summary>
    /// The current session's DISPLAY and XAUTHORITY as a client last reported
    /// them (ClientDisplay in Core), applied to the window over this process's
    /// own, which may be from a session that has since ended.
    /// </summary>
    private readonly Func<IReadOnlyDictionary<string, string?>>? _windowSession;

    private readonly Action _raiseWindow;

    /// <summary>The user chose to apply a waiting snap update. DaemonServer.ApplyUpdate.</summary>
    private readonly Action _updateNow;

    /// <summary>The user chose to apply a waiting GitHub AppImage update.</summary>
    private readonly Action _githubUpdateNow;

    /// <summary>
    /// What <c>status</c> reports. Never "fine" by default: until
    /// <see cref="StartAsync"/> has actually registered with a watcher, this says
    /// so, because "there is no tray icon and nothing said why" is precisely the
    /// failure this field exists to prevent.
    /// </summary>
    public string Status
    {
        get { lock (_stateLock) return _status; }
        private set { lock (_stateLock) _status = value; }
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_hub.BusAddress))
        {
            Status = "no tray icon: DBUS_SESSION_BUS_ADDRESS is not set, so this daemon "
                   + "was started outside the desktop session";
            _log(Status);
            return;
        }

        CancellationTokenSource? startCts;
        CancellationToken stopToken;
        lock (_stateLock)
        {
            if (_disposed || ct.IsCancellationRequested)
                return;
            stopToken = _stopping.Token;
            startCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken, ct);
        }

        try
        {
            using (startCts)
            {
                CancellationToken token = startCts.Token;
                Connection? connection = await _hub.GetConnectionAsync(token).ConfigureAwait(false);
                if (connection is null)
                {
                    bool stopped;
                    lock (_stateLock) stopped = _disposed || token.IsCancellationRequested;
                    if (!stopped)
                    {
                        Status = "no tray icon: DBUS_SESSION_BUS_ADDRESS is not set, so this daemon "
                               + "was started outside the desktop session";
                        _log(Status);
                    }
                    return;
                }

                await BindOnConnectionAsync(connection, isReconnect: false, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || stopToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // A tray that cannot be built is a cosmetic loss; a daemon that
            // cannot start is a hotkey that silently does nothing. This is the
            // whole reason the failure is caught rather than thrown.
            Status = $"no tray icon: {ex.GetType().Name}: {ex.Message}";
            _log(Status);
        }
    }

    private async Task BindOnConnectionAsync(Connection connection, bool isReconnect, CancellationToken token)
    {
        // A well-known name of the shape the specification suggests. Hosts
        // accept the unique name too, but some log a complaint about it, and
        // the pid in the name is the thing you want when two daemons are
        // somehow running.
        string busName = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-1";
        try
        {
            var reqTask = PortalDbus.RequestNameAsync(connection, busName);
            _ = reqTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            await reqTask.WaitAsync(token).ConfigureAwait(false);
        }
        catch (DBusException ex) when (connection.UniqueName is { Length: > 0 } unique)
        {
            // A Flatpak may not own names it was not granted, and its proxy
            // refuses with ServiceUnknown. The specification accepts the
            // unique name, and KDE's watcher takes any name on the bus.
            _log($"tray: cannot own {busName} ({ex.ErrorName}); registering as {unique}");
            busName = unique;
        }

        var menu = new TrayMenu(Rows(), _log);
        connection.AddMethodHandler(new StatusNotifierItem(
            view: SnapshotView,
            activate: () => _ = Task.Run(OpenWindow),
            secondaryActivate: () => Invoke(RequestVerb.Toggle),
            log: _log));
        connection.AddMethodHandler(menu);

        IDisposable? kdeSub = null;
        IDisposable? xSub = null;
        try
        {
            kdeSub = await AddWatcherMatchAsync(connection, WellKnownKde, token).ConfigureAwait(false);
            xSub = await AddWatcherMatchAsync(connection, WellKnownX, token).ConfigureAwait(false);

            string? watcher = await RegisterAsync(connection, busName, token: token).ConfigureAwait(false);
            string? owner = watcher is not null
                ? await OwnerOfAsync(connection, watcher, token).ConfigureAwait(false)
                : null;

            CancellationTokenSource watcherStopping;
            IDisposable? oldKde;
            IDisposable? oldX;
            CancellationTokenSource? oldStopping;
            lock (_stateLock)
            {
                if (_disposed || token.IsCancellationRequested)
                {
                    kdeSub.Dispose();
                    xSub.Dispose();
                    return;
                }
                oldKde = _kdeWatchSub;
                oldX = _xWatchSub;
                oldStopping = _watcherStopping;
                _kdeWatchSub = kdeSub;
                _xWatchSub = xSub;
                _connection = connection;
                _menu = menu;
                _busName = busName;
                _watcher = watcher;
                _watcherOwner = owner;
                watcherStopping = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                _watcherStopping = watcherStopping;
                _status = watcher is not null
                    ? $"registered with {watcher} as {busName}"
                    : $"no tray icon: nothing on the session bus implements {WellKnownKde} or {WellKnownX}";
            }
            kdeSub = null;
            xSub = null;
            try { oldStopping?.Cancel(); } catch (ObjectDisposedException) { }
            oldStopping?.Dispose();
            oldKde?.Dispose();
            oldX?.Dispose();

            _log(watcher is not null
                ? (isReconnect ? $"tray icon re-registered: {Status}" : $"tray icon {Status}")
                : Status);
        }
        finally
        {
            kdeSub?.Dispose();
            xSub?.Dispose();
        }
    }

    private static async Task<string?> OwnerOfAsync(Connection connection, string watcher, CancellationToken token)
    {
        var ownerTask = PortalDbus.OwnerOfAsync(connection, watcher);
        _ = ownerTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return await ownerTask.WaitAsync(token).ConfigureAwait(false);
    }

    private void OnHubDisconnected(Exception? reason)
    {
        IDisposable? kdeSub;
        IDisposable? xSub;
        CancellationTokenSource? watcherStopping;
        UpdatePrompt? prompt;
        bool disposed;
        lock (_stateLock)
        {
            disposed = _disposed;
            kdeSub = _kdeWatchSub;
            xSub = _xWatchSub;
            _kdeWatchSub = null;
            _xWatchSub = null;
            watcherStopping = _watcherStopping;
            _watcherStopping = null;
            prompt = _prompt;
            _prompt = null;
            _connection = null;
            _watcherOwner = null;
        }
        try { watcherStopping?.Cancel(); } catch (ObjectDisposedException) { }
        watcherStopping?.Dispose();
        try { kdeSub?.Dispose(); } catch { }
        try { xSub?.Dispose(); } catch { }
        try { prompt?.Dispose(); } catch { }

        if (!disposed)
        {
            string lost = $"tray icon lost the session bus: {reason?.Message ?? "disconnected"}";
            Status = lost;
            _log(lost);
        }
    }

    private void OnHubReconnected(Connection newConn)
    {
        CancellationToken stopToken;
        lock (_stateLock)
        {
            if (_disposed) return;
            stopToken = _stopping.Token;
        }
        _ = Task.Run(async () =>
        {
            try { await BindOnConnectionAsync(newConn, isReconnect: true, stopToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log($"tray: reconnect bind failed: {ex.GetType().Name}: {ex.Message}"); }
        });
    }

    private TrayView SnapshotView()
    {
        TrayState state;
        string tip;
        lock (_stateLock)
        {
            state = _state;
            tip = FormatToolTipLocked();
        }
        return new TrayView(state, _uiAttached(), tip);
    }

    // ------------------------------------------------------------- the stream

    /// <summary>
    /// The same <see cref="SessionEvent"/> channel every external client gets.
    /// Attached by the daemon so this class never sees the session itself.
    /// </summary>
    public void OnSessionEvent(SessionEvent evt)
    {
        bool changed;
        lock (_stateLock)
        {
            var before = (_state, _paused, _notice, _sentences);

            switch (evt.Kind)
            {
                case SessionEventKind.StateChanged when evt.State == SpeechState.Preparing:
                    _state = TrayState.Preparing;
                    _paused = false;

                    // Text and Notice ride on the Preparing transition and only
                    // there — which is exactly why the tooltip can say how much
                    // there is to read 28 ms after the press, rather than when the
                    // first audio arrives ~750 ms later.
                    _notice = evt.Notice ?? "";
                    _sentences = evt.Text is { } text ? CountSentences(text) : 0;
                    break;

                case SessionEventKind.StateChanged when evt.State is { } state:
                    _state = state switch
                    {
                        SpeechState.Speaking => TrayState.Speaking,
                        SpeechState.Preparing => TrayState.Preparing,
                        _ => TrayState.Idle,
                    };
                    // The notice is NOT cleared here. A Notice (item 42: nothing
                    // speakable) or an Error arrives just before the Idle that ends
                    // the utterance, so clearing it on Idle meant the hotkey user,
                    // who has only this tooltip, never saw either. It lasts until the
                    // next press, whose Preparing replaces it.
                    if (_state == TrayState.Idle)
                    {
                        _sentences = 0;
                        _paused = false;
                    }
                    break;

                case SessionEventKind.Paused:
                    _paused = true;
                    break;

                case SessionEventKind.Resumed:
                    _paused = false;
                    break;

                case SessionEventKind.Error:
                    _notice = evt.Message ?? "";
                    break;

                // Item 42. Like an Error, it stays until the next Preparing.
                case SessionEventKind.Notice:
                    _notice = evt.Notice ?? "";
                    break;
            }

            changed = before != (_state, _paused, _notice, _sentences);
        }

        if (changed) Refresh();
    }

    /// <summary>Called when a window attaches or detaches: the icon carries that too.</summary>
    public void OnUiAttachedChanged() => Refresh();

    private void Refresh()
    {
        Connection? connection;
        TrayMenu? menu;
        lock (_stateLock)
        {
            connection = _connection;
            menu = _menu;
        }
        if (connection is null || menu is null) return;

        EmitSignal(connection, StatusNotifierItem.ItemPath, ItemInterface, "NewIcon");
        EmitSignal(connection, StatusNotifierItem.ItemPath, ItemInterface, "NewToolTip");

        // Two of the four rows change with state, and a host that has already
        // read the layout will not read it again unless told.
        EmitLayoutUpdated(connection, menu.NextRevision());
    }

    internal string ToolTip()
    {
        lock (_stateLock) return FormatToolTipLocked();
    }

    private string FormatToolTipLocked()
    {
        string head = _state switch
        {
            TrayState.Speaking or TrayState.Preparing when _paused && _sentences > 1 => $"paused ({_sentences} sentences)",
            TrayState.Speaking or TrayState.Preparing when _paused => "paused",
            TrayState.Speaking or TrayState.Preparing when _sentences > 1 => $"speaking {_sentences} sentences",
            TrayState.Speaking => "speaking",
            TrayState.Preparing => "preparing…",
            _ => "idle — press the hotkey to read the selection",
        };

        return _notice.Length == 0 ? head : $"{head}\n{_notice}";
    }

    /// <summary>
    /// How much there is to read, for the tooltip. A scan of the text rather
    /// than the chunker's plan: the tooltip answers "how long is this", not
    /// "where will the boundaries fall", and running the real chunker over
    /// 100 KB to phrase a tooltip would put the planner on the press path for a
    /// number nobody acts on.
    /// </summary>
    private static int CountSentences(string text)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('.' or '!' or '?' or '…')) continue;
            if (i + 1 >= text.Length || char.IsWhiteSpace(text[i + 1])) count++;
        }
        return Math.Max(count, 1);
    }

    // --------------------------------------------------------------- the menu

    internal IReadOnlyList<MenuRow> Rows() =>
    [
        // The toggle verb, labelled for what the next click does. The daemon
        // decides what a toggle means — the tray is as stateless about it as
        // vst-ctl is, which is what keeps the hotkey and this menu item
        // behaving identically.
        new MenuRow(1,
            () => { lock (_stateLock) return _state == TrayState.Idle ? "Read the selection" : "Stop reading"; },
            () => Invoke(RequestVerb.Toggle)),

        // Item 92 + Batch 0 Paused/Resumed events: show exact next action.
        new MenuRow(6,
            () => { lock (_stateLock) return _paused ? "Resume reading" : "Pause reading"; },
            () => Invoke(RequestVerb.PauseToggle))
        { Visible = () => { lock (_stateLock) return _state != TrayState.Idle; } },

        new MenuRow(2, () => "Open the window", () => _ = Task.Run(OpenWindow)),

        new MenuRow(3, () => "", () => { }, IsSeparator: true),

        // NOT Quit, and deliberately not labelled as it. R-5 brings the daemon
        // straight back on the next press, so what this does is stop holding
        // ~830 MB until it is wanted again. The product has no off switch and
        // the menu should not pretend otherwise.
        new MenuRow(4,
            () => "Stop the engine (the next press starts it again)",
            () => Invoke(RequestVerb.Shutdown)),

        // Only while snapd holds an update back because we are running. Never
        // applied without this click or the notification's; see SnapUpdateWatch.
        new MenuRow(5,
            () => $"Update now (revision {Volatile.Read(ref _pendingUpdate)} is ready)",
            () => _ = Task.Run(_updateNow))
        { Visible = () => Volatile.Read(ref _pendingUpdate) != 0 },

        // Only when the GitHub release checker finds a newer version.
        new MenuRow(7,
            () =>
            {
                string? ver;
                bool canSelf;
                lock (_stateLock) { ver = _pendingGitHubVersion; canSelf = _pendingGitHubCanSelfUpdate; }
                return canSelf
                    ? $"Update now (v{ver} available)"
                    : $"Update available (v{ver} — open window)";
            },
            () =>
            {
                bool canSelf;
                lock (_stateLock) canSelf = _pendingGitHubCanSelfUpdate;
                _ = Task.Run(canSelf ? _githubUpdateNow : OpenWindow);
            })
        { Visible = () => { lock (_stateLock) return !string.IsNullOrEmpty(_pendingGitHubVersion); } },
    ];

    private int _pendingUpdate;
    private string? _pendingGitHubVersion;
    private bool _pendingGitHubCanSelfUpdate;
    private UpdatePrompt? _prompt;

    /// <summary>
    /// snapd is holding revision <paramref name="revision"/> back. Show the menu
    /// row and ask once, through a notification.
    /// </summary>
    public void OnUpdatePending(int revision)
    {
        Volatile.Write(ref _pendingUpdate, revision);
        Refresh();
        UpdatePrompt? prompt = null;
        lock (_stateLock)
        {
            if (!_disposed && _connection is { } connection)
                prompt = _prompt ??= new UpdatePrompt(connection, _updateNow, _log, _githubUpdateNow, OpenWindow);
        }
        if (prompt is not null)
            _ = prompt.ShowAsync(revision);
    }

    /// <summary>
    /// GitHub Releases has a newer non-skipped version. Show the tray menu row
    /// and notify the user once.
    /// </summary>
    public void OnGitHubUpdateAvailable(UpdateCheckResult result)
    {
        if (string.IsNullOrWhiteSpace(result.LatestVersion)) return;
        lock (_stateLock)
        {
            _pendingGitHubVersion = result.LatestVersion;
            _pendingGitHubCanSelfUpdate = result.CanSelfUpdate;
        }
        Refresh();
        UpdatePrompt? prompt = null;
        lock (_stateLock)
        {
            if (!_disposed && _connection is { } connection)
                prompt = _prompt ??= new UpdatePrompt(connection, _updateNow, _log, _githubUpdateNow, OpenWindow);
        }
        if (prompt is not null)
            _ = prompt.ShowGitHubAsync(result.LatestVersion, result.CanSelfUpdate);
    }

    /// <summary>
    /// A tray click's verb, run off the bus.
    ///
    /// <para><b>On the thread pool, not on the D-Bus receive loop</b> (review item
    /// 58). The menu's and the icon's handlers run synchronously on the
    /// connection's reader, and Toggle captures the selection, which waits up to
    /// two seconds on a busy owner and, with AutoCopy, another second on the
    /// clipboard. Every other call on the connection, the panel's property reads
    /// included, waited behind it. The click is answered at once; the returned
    /// task is for the tests.</para>
    ///
    /// <para><b>No <c>$DISPLAY</c></b> (review item 22). This process's own one is
    /// from the session the daemon started in, which may have ended; the daemon
    /// gives a request without one the display the latest client reported, which
    /// is the current session's.</para>
    /// </summary>
    internal Task Invoke(RequestVerb verb) => Task.Run(async () =>
    {
        try
        {
            await _clicks.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        try
        {
            var response = _invoke(new Request { Verb = verb });
            if (!response.Ok) _log($"tray {verb}: {response.Error}");
        }
        catch (Exception ex)
        {
            // Off the bus now, so nothing would ever observe it.
            _log($"tray {verb} failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { _clicks.Release(); } catch (ObjectDisposedException) { }
        }
    });

    /// <summary>
    /// The one menu row that is not a verb, because opening a window is not
    /// something a daemon can be asked to do over a socket — it is a process
    /// launch, and the binary sits beside this one for the same reason
    /// <c>vst-ctl</c>'s auto-start assumes it does.
    /// </summary>
    private readonly WindowLaunchGate _launchGate = new();

    internal void OpenWindow()
    {
        // Raising an already-open window would need the UI to be listening for
        // it. Launching a second one instead would be worse than doing nothing,
        // so this says what happened rather than guessing — and it also refuses
        // while a launch is still in flight, because "is a window open" cannot
        // answer yes until the UI has started and subscribed. See
        // WindowLaunchGate: two activations inside that gap opened two windows.
        if (_launchGate.Refuse(_uiAttached(), DateTime.UtcNow) is { } why)
        {
            // A window that is already open is RAISED, not ignored. The user
            // clicked the tray because they could not see it — under three other
            // windows, or on another desktop — and an icon that answers a click
            // with nothing is one they stop trusting.
            if (_uiAttached()) _raiseWindow();
            _log($"tray: {why}");
            return;
        }

        if (WindowStartInfo(out string? cannot, _windowSession?.Invoke()) is not { } start)
        {
            _launchGate.Failed();
            _log($"tray: {cannot}");
            return;
        }

        try
        {
            using var _ = Process.Start(start);
        }
        catch (Exception ex)
        {
            // Let the next click try again rather than sitting behind a grace
            // period for a launch that never happened.
            _launchGate.Failed();
            _log($"tray: could not open the window: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// How to start the window: <c>VST_UI</c> if set; in a snap, the window
    /// app's own command chain (<see cref="SnapWindow"/>), because run directly
    /// from a daemon the hotkey client started it has no GNOME runtime and
    /// aborts on its first library; otherwise the file beside this one.
    ///
    /// <para>Its output is NOT redirected. It used to go to two pipes nothing
    /// read, which is why revision 3's window could abort on every tray click
    /// with its exception lost; and a pipe that fills blocks the writer. Now it
    /// goes wherever this daemon's own output goes.</para>
    /// </summary>
    internal static ProcessStartInfo? WindowStartInfo(
        out string? why, IReadOnlyDictionary<string, string?>? session = null)
    {
        var start = Command(out why);
        if (start is null || session is not { Count: > 0 }) return start;

        foreach (var (key, value) in session)
        {
            if (value is null) start.Environment.Remove(key);
            else start.Environment[key] = value;
        }
        return start;
    }

    private static ProcessStartInfo? Command(out string? why)
    {
        if (Environment.GetEnvironmentVariable("VST_UI") is { Length: > 0 } ui)
            return Plain(ui, out why);

        if (SnapPeer.Current is not null && Environment.GetEnvironmentVariable("SNAP") is { } snap)
        {
            if (SnapWindow.Resolve(snap, Environment.GetEnvironmentVariable, out why) is not { } window)
                return null;
            var start = new ProcessStartInfo(window.Argv[0]) { UseShellExecute = false };
            foreach (string arg in window.Argv.Skip(1)) start.ArgumentList.Add(arg);
            foreach (var (key, value) in window.Environment) start.Environment[key] = value;
            return start;
        }

        // Inside an AppImage, launch the window through `<AppImage> ui` so it gets
        // its own squashfs mount and does not SIGBUS if the daemon exits while the
        // window is still open.
        if (LinuxDataPaths.AppImageFile is { } appImage && File.Exists(appImage))
        {
            why = null;
            var start = new ProcessStartInfo(appImage) { UseShellExecute = false };
            start.ArgumentList.Add("ui");
            return start;
        }

        return Plain(System.IO.Path.Combine(AppContext.BaseDirectory, "vibesupertonic-ui"), out why);

        static ProcessStartInfo? Plain(string exe, out string? why)
        {
            why = File.Exists(exe) ? null : $"{exe} not found (set VST_UI to override)";
            return why is null ? new ProcessStartInfo(exe) { UseShellExecute = false } : null;
        }
    }

    /// <summary>
    /// Subscribe to D-Bus <c>NameOwnerChanged</c> for both
    /// <c>org.kde.StatusNotifierWatcher</c> and <c>org.x.StatusNotifierWatcher</c>
    /// so panel restarts or late-starting watchers re-register immediately with zero
    /// periodic polling.
    /// </summary>
    private async Task<IDisposable> AddWatcherMatchAsync(
        Connection connection,
        string watcherWellKnownName,
        CancellationToken token)
    {
        var matchTask = connection.AddMatchAsync(
            new MatchRule
            {
                Type = MessageType.Signal,
                Sender = "org.freedesktop.DBus",
                Path = "/org/freedesktop/DBus",
                Interface = "org.freedesktop.DBus",
                Member = "NameOwnerChanged",
                Arg0 = watcherWellKnownName,
            },
            (Message m, object? _) =>
            {
                var r = m.GetBodyReader();
                string name = r.ReadString();
                string oldOwner = r.ReadString();
                string newOwner = r.ReadString();
                return (name, oldOwner, newOwner);
            },
            (Exception? ex, (string Name, string OldOwner, string NewOwner) evt, object? _, object? _) =>
            {
                if (ex is not null || _disposed) return;
                _ = Task.Run(() => ProcessWatcherSignalAsync(connection, evt.Name, evt.NewOwner));
            },
            flags: ObserverFlags.None,
            emitOnCapturedContext: false).AsTask();
        _ = matchTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return await matchTask.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task ProcessWatcherSignalAsync(Connection connection, string watcherName, string? newOwner)
    {
        CancellationToken token;
        lock (_stateLock)
        {
            if (_disposed || !ReferenceEquals(_connection, connection) || _watcherStopping is null)
                return;
            token = _watcherStopping.Token;
        }

        try
        {
            await _watcherGate.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        try
        {
            string? busName;
            lock (_stateLock)
            {
                if (_disposed || !ReferenceEquals(_connection, connection))
                    return;
                busName = _busName;
            }
            if (busName is null) return;

            await HandleWatcherNameOwnerChangedAsync(
                watcherName,
                newOwner,
                preferred => RegisterAsync(connection, busName, preferred, token),
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                _log($"tray: could not follow the watcher: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { _watcherGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    internal async Task HandleWatcherNameOwnerChangedAsync(
        string watcherName,
        string? newOwner,
        Func<string, Task<string?>> register,
        CancellationToken token = default)
    {
        if (token.IsCancellationRequested) return;
        string? owner = string.IsNullOrEmpty(newOwner) ? null : newOwner;

        string? currentOwner;
        string? currentWatcher;
        string? currentBusName;
        lock (_stateLock)
        {
            currentOwner = _watcherOwner;
            currentWatcher = _watcher;
            currentBusName = _busName;
        }
        if (currentBusName is null || token.IsCancellationRequested) return;

        if (owner is null)
        {
            if (currentOwner is not null
                && (currentWatcher is null || string.Equals(watcherName, currentWatcher, StringComparison.Ordinal)))
            {
                string msg = $"no tray icon: the status watcher {currentWatcher ?? watcherName} left the session bus; "
                           + "registering again when it returns";
                lock (_stateLock)
                {
                    _watcherOwner = null;
                    _status = msg;
                }
                _log(msg);
            }
            return;
        }

        if (string.Equals(watcherName, currentWatcher, StringComparison.Ordinal)
            && string.Equals(owner, currentOwner, StringComparison.Ordinal))
        {
            return;
        }

        string? registeredWatcher = await register(watcherName).ConfigureAwait(false);
        if (registeredWatcher is null)
        {
            string msg = $"no tray icon: the status watcher returned and refused {currentBusName}; trying again";
            lock (_stateLock)
            {
                _watcherOwner = null;
                _status = msg;
            }
            _log(msg);
            return;
        }

        bool hadPrevious = currentWatcher is not null;
        Registered(registeredWatcher, currentBusName, owner);
        _log(hadPrevious
            ? "tray icon re-registered: the status watcher restarted"
            : $"tray icon registered with {registeredWatcher} as {currentBusName}");
    }

    /// <summary>A registration that the watcher accepted, and what status reports for it.</summary>
    internal void Registered(string watcher, string busName, string? watcherOwner)
    {
        lock (_stateLock)
        {
            _watcher = watcher;
            _busName = busName;
            _watcherOwner = watcherOwner;
            _status = $"registered with {watcher} as {busName}";
        }
    }

    internal async Task FollowOnceAsync(Func<Task<string?>> ownerOf, Func<Task<string?>> register, CancellationToken token = default)
    {
        if (token.IsCancellationRequested) return;
        string? owner = await ownerOf().ConfigureAwait(false);
        string? currentOwner;
        string? currentWatcher;
        string? currentBusName;
        lock (_stateLock)
        {
            currentOwner = _watcherOwner;
            currentWatcher = _watcher;
            currentBusName = _busName;
        }
        if (token.IsCancellationRequested || owner == currentOwner) return;

        if (owner is null)
        {
            string msg = $"no tray icon: the status watcher {currentWatcher} left the session bus; "
                       + "registering again when it returns";
            lock (_stateLock)
            {
                _watcherOwner = null;
                _status = msg;
            }
            _log(msg);
            return;
        }

        string? watcher = await register().ConfigureAwait(false);
        if (watcher is null)
        {
            string msg = $"no tray icon: the status watcher returned and refused {currentBusName}; trying again";
            lock (_stateLock)
            {
                _watcherOwner = null;                          // so the next look tries again
                _status = msg;
            }
            _log(msg);
            return;
        }

        Registered(watcher, currentBusName!, owner);
        _log("tray icon re-registered: the status watcher restarted");
    }

    /// <summary>
    /// What status says once the bus connection has ended. Reads the task without
    /// <c>Result</c>: on a faulted task that throws inside the continuation, and
    /// the status kept saying "registered" (review item 60).
    /// </summary>
    internal static string LostBusStatus(Task<Exception?> disconnected)
    {
        string why = disconnected.Status switch
        {
            TaskStatus.RanToCompletion => disconnected.Result?.Message ?? "disconnected",
            TaskStatus.Faulted => disconnected.Exception!.GetBaseException().Message,
            _ => "disconnected",
        };
        return $"tray icon lost the session bus: {why}";
    }

    // ---------------------------------------------------------------- the bus

    /// <summary>
    /// Register with whichever watcher is there. Both names are live on Mint —
    /// <c>xapp-sn-watcher</c> owns them together — but the KDE name is the one
    /// every other desktop publishes, so it is tried first and the XApp name is
    /// the fallback rather than the assumption.
    /// </summary>
    private async Task<string?> RegisterAsync(
        Connection connection,
        string busName,
        string? preferredWatcher = null,
        CancellationToken token = default)
    {
        string[] watchers = string.Equals(preferredWatcher, WellKnownX, StringComparison.Ordinal)
            ? [WellKnownX, WellKnownKde]
            : [WellKnownKde, WellKnownX];

        foreach (string watcher in watchers)
        {
            token.ThrowIfCancellationRequested();
            MessageBuffer Build()
            {
                using var writer = connection.GetMessageWriter();
                writer.WriteMethodCallHeader(
                    destination: watcher,
                    path: WatcherPath,
                    @interface: WatcherInterface,
                    member: "RegisterStatusNotifierItem",
                    signature: "s");
                writer.WriteString(busName);
                return writer.CreateMessage();
            }

            try
            {
                var callTask = connection.CallMethodAsync(Build());
                _ = callTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                await callTask.WaitAsync(token).ConfigureAwait(false);
                return watcher;
            }
            catch (DBusException)
            {
                // Not there, or refused. Try the next one; if neither answers
                // the caller reports it rather than retrying forever.
            }
        }

        return null;
    }

    /// <summary>A signal with no arguments — NewIcon, NewToolTip.</summary>
    private static void EmitSignal(Connection connection, string path, string @interface, string member)
    {
        try
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(
                destination: null,
                path: path,
                @interface: @interface,
                member: member,
                signature: "");

            connection.TrySendMessage(writer.CreateMessage());
        }
        catch (ObjectDisposedException)
        {
            // Disposing concurrently with a late session event.
        }
    }

    /// <summary>
    /// <c>LayoutUpdated(u revision, i parent)</c>, written inline rather than
    /// through a body callback.
    /// </summary>
    private static void EmitLayoutUpdated(Connection connection, uint revision)
    {
        try
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(
                destination: null,
                path: TrayMenu.MenuPath,
                @interface: "com.canonical.dbusmenu",
                member: "LayoutUpdated",
                signature: "ui");

            writer.WriteUInt32(revision);
            writer.WriteInt32(0);

            connection.TrySendMessage(writer.CreateMessage());
        }
        catch (ObjectDisposedException)
        {
            // Disposing concurrently with a late session event.
        }
    }

    public void Dispose()
    {
        Connection? conn;
        UpdatePrompt? prompt;
        CancellationTokenSource? watcherStopping;
        IDisposable? kdeSub;
        IDisposable? xSub;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            conn = _connection;
            _connection = null;
            prompt = _prompt;
            _prompt = null;
            watcherStopping = _watcherStopping;
            _watcherStopping = null;
            kdeSub = _kdeWatchSub;
            xSub = _xWatchSub;
            _kdeWatchSub = null;
            _xWatchSub = null;
        }
        _hub.Disconnected -= OnHubDisconnected;
        _hub.Reconnected -= OnHubReconnected;
        try { watcherStopping?.Cancel(); } catch (ObjectDisposedException) { }
        try { _stopping.Cancel(); } catch (ObjectDisposedException) { }
        try { kdeSub?.Dispose(); } catch { }
        try { xSub?.Dispose(); } catch { }
        prompt?.Dispose();
        if (!_ownsHub && conn is not null)
        {
            try { conn.RemoveMethodHandler(StatusNotifierItem.ItemPath); } catch { }
            try { conn.RemoveMethodHandler(TrayMenu.MenuPath); } catch { }
        }
        if (_ownsHub)
            _hub.Dispose();
        watcherStopping?.Dispose();
        _stopping.Dispose();
        _clicks.Dispose();
        if (_watcherGate.Wait(TimeSpan.FromMilliseconds(250)))
            _watcherGate.Dispose();
    }
}
