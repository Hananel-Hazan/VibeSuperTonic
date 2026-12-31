using System.Text;
using Tmds.DBus.Protocol;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;

namespace VibeSuperTonic.Daemon.Tray;

/// <summary>
/// MPRIS2 (<c>org.mpris.MediaPlayer2</c>) media-player controller hosted by the
/// daemon on the session bus so headphone buttons, KDE Media Player widget, and
/// GNOME media controls can pause/resume, stop, skip sentences, and change speed.
///
/// <para><b>Active-only bus-name lifecycle.</b> The well-known name is NOT owned
/// while idle, so YouTube/Spotify/browser media controls are never hijacked when
/// VibeSuperTonic is not reading. The name is claimed on <c>Preparing</c>, held
/// across <c>Speaking</c>, <c>Paused</c>, and short (&lt;400 ms) <c>Seek</c>/
/// <c>StepRate</c> restarts, and released after a 400 ms debounced <c>Idle</c>
/// grace period.</para>
///
/// <para><b>Privacy-first metadata.</b> <c>xesam:title</c> defaults to
/// <c>"Reading aloud"</c>; spoken text snippets appear only when
/// <c>MprisShowTextSnippet</c> is explicitly enabled.</para>
/// </summary>
internal sealed class MprisController : IMethodHandler, IDisposable
{
    public const string ObjectPath = "/org/mpris/MediaPlayer2";
    public const string MediaPlayer2Interface = "org.mpris.MediaPlayer2";
    public const string PlayerInterface = "org.mpris.MediaPlayer2.Player";
    public const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    public const string DefaultBusName = "org.mpris.MediaPlayer2.vibesupertonic";
    public const string FlatpakBusName = "org.mpris.MediaPlayer2.io.github.hananel_hazan.VibeSuperTonic";
    public const string DesktopEntryId = "io.github.hananel_hazan.VibeSuperTonic";
    public const string DefaultTitle = "Reading aloud";

    public static readonly TimeSpan DefaultIdleReleaseDelay = TimeSpan.FromMilliseconds(400);

    private readonly Func<Request, Response> _invoke;
    private readonly Action _raiseWindow;
    private readonly Func<bool> _isEnabled;
    private readonly Func<bool> _showSnippet;
    private readonly Func<double> _getRate;
    private readonly Action<string> _log;
    private readonly string? _busAddressOverride;
    private readonly TimeSpan _idleReleaseDelay;
    private readonly DbusSessionHub _hub;
    private readonly bool _ownsHub;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _nameGate = new(1, 1);
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();

    private Connection? _connection;
    private CancellationTokenSource? _idleReleaseCts;
    private bool _disposed;
    private bool _desiredOwned;
    private bool _currentlyOwned;
    private string _playbackStatus = "Stopped";
    private string? _currentText;
    private long _trackSeq;

    public MprisController(
        Func<Request, Response> invoke,
        Action raiseWindow,
        Func<bool> isEnabled,
        Func<bool> showSnippet,
        Func<double> getRate,
        Action<string> log,
        string? busName = null,
        string? busAddress = null,
        TimeSpan? idleReleaseDelay = null,
        DbusSessionHub? dbusHub = null)
    {
        _invoke = invoke;
        _raiseWindow = raiseWindow;
        _isEnabled = isEnabled;
        _showSnippet = showSnippet;
        _getRate = getRate;
        _log = log;
        BusName = busName ?? BusNameFor(LinuxDataPaths.Sandbox);
        _busAddressOverride = busAddress;
        _idleReleaseDelay = idleReleaseDelay ?? DefaultIdleReleaseDelay;
        _ownsHub = dbusHub is null;
        _hub = dbusHub ?? new DbusSessionHub(log, busAddress);
        _hub.Disconnected += OnHubDisconnected;
        _hub.Reconnected += OnHubReconnected;
    }

    private void OnHubDisconnected(Exception? reason)
    {
        bool disposed;
        lock (_stateLock)
        {
            _currentlyOwned = false;
            _connection = null;
            disposed = _disposed;
        }
        if (!disposed)
            Status = "mpris lost the session bus";
    }

    private void OnHubReconnected(Connection newConn)
    {
        bool desired;
        lock (_stateLock)
        {
            if (_disposed) return;
            newConn.AddMethodHandler(this);
            _connection = newConn;
            _currentlyOwned = false;
            desired = _desiredOwned;
            Status = $"ready (idle, bus name {BusName})";
        }
        if (desired)
            _ = SyncNameAsync();
    }

    public string Path => ObjectPath;
    public string BusName { get; }
    public string Status { get; private set; } = "not started";

    public bool IsOwned
    {
        get { lock (_stateLock) return _currentlyOwned; }
    }

    public static string BusNameFor(LinuxDataPaths.SandboxPick? sandbox) =>
        sandbox is { Kind: LinuxDataPaths.SandboxKind.Flatpak } ? FlatpakBusName : DefaultBusName;

    public static string BuildTitle(string? text, bool showSnippet)
    {
        if (!showSnippet || string.IsNullOrWhiteSpace(text))
            return DefaultTitle;

        var sb = new StringBuilder(64);
        bool inSpace = false;
        foreach (char ch in text.AsSpan().Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    inSpace = true;
                }
                continue;
            }
            inSpace = false;
            if (sb.Length >= 59)
            {
                if (sb.Length > 0 && char.IsHighSurrogate(sb[^1]))
                    sb.Length--;
                sb.Append('…');
                break;
            }
            sb.Append(ch);
        }

        string cleaned = sb.ToString().Trim();
        return cleaned.Length > 0 ? cleaned : DefaultTitle;
    }

    public static int RateToSteps(double rate)
    {
        if (double.IsNaN(rate) || double.IsInfinity(rate) || rate <= 0)
            return 0;
        double clamped = Math.Clamp(rate, 0.5, 2.0);
        int steps = (int)Math.Round(Math.Log(clamped) / Math.Log(Protocol.RateStepFactor), MidpointRounding.AwayFromZero);
        return Math.Clamp(steps, -Protocol.MaxRateSteps, Protocol.MaxRateSteps);
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_hub.BusAddress))
        {
            Status = "mpris disabled: DBUS_SESSION_BUS_ADDRESS is not set";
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
                        Status = "mpris disabled: DBUS_SESSION_BUS_ADDRESS is not set";
                    return;
                }

                lock (_stateLock)
                {
                    if (_disposed || token.IsCancellationRequested)
                        return;
                    connection.AddMethodHandler(this);
                    _connection = connection;
                    Status = $"ready (idle, bus name {BusName})";
                }

                _log($"mpris: {Status}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || stopToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Status = $"mpris unavailable: {ex.GetType().Name}: {ex.Message}";
            _log(Status);
        }
    }

    public void OnSessionEvent(SessionEvent evt)
    {
        bool syncNeeded = false;
        bool emitPlayback = false;
        bool emitMetadata = false;
        CancellationTokenSource? timerToSchedule = null;

        lock (_stateLock)
        {
            if (_disposed) return;

            switch (evt.Kind)
            {
                case SessionEventKind.StateChanged when evt.State == SpeechState.Preparing:
                    CancelIdleTimerLocked();
                    _trackSeq++;
                    if (evt.Text is not null) _currentText = evt.Text;
                    _playbackStatus = "Playing";
                    _desiredOwned = _isEnabled();
                    syncNeeded = true;
                    emitPlayback = true;
                    emitMetadata = true;
                    break;

                case SessionEventKind.StateChanged when evt.State == SpeechState.Speaking:
                    CancelIdleTimerLocked();
                    if (_playbackStatus != "Playing")
                    {
                        _playbackStatus = "Playing";
                        emitPlayback = true;
                    }
                    if (!_desiredOwned && _isEnabled())
                    {
                        _desiredOwned = true;
                        syncNeeded = true;
                    }
                    break;

                case SessionEventKind.Paused:
                    CancelIdleTimerLocked();
                    if (_playbackStatus != "Paused")
                    {
                        _playbackStatus = "Paused";
                        emitPlayback = true;
                    }
                    break;

                case SessionEventKind.Resumed:
                    CancelIdleTimerLocked();
                    if (_playbackStatus != "Playing")
                    {
                        _playbackStatus = "Playing";
                        emitPlayback = true;
                    }
                    break;

                case SessionEventKind.StateChanged when evt.State == SpeechState.Idle:
                    _playbackStatus = "Stopped";
                    emitPlayback = _currentlyOwned;
                    CancelIdleTimerLocked();
                    if (_desiredOwned || _currentlyOwned)
                    {
                        try
                        {
                            timerToSchedule = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                            _idleReleaseCts = timerToSchedule;
                        }
                        catch (ObjectDisposedException)
                        {
                            // Shutting down concurrently.
                        }
                    }
                    break;
            }
        }

        if (syncNeeded)
            _ = SyncNameAndEmitAsync(emitPlayback, emitMetadata);
        else if (emitPlayback || emitMetadata)
            EmitPlayerPropertiesChanged(emitPlayback, emitMetadata, emitRate: false);

        if (timerToSchedule is not null)
            _ = ReleaseAfterIdleGraceAsync(timerToSchedule);
    }

    /// <summary>Re-evaluate <c>MprisEnabled</c> and <c>MprisShowTextSnippet</c> after settings reload.</summary>
    public void OnConfigChanged()
    {
        bool enabled = _isEnabled();
        bool active;
        lock (_stateLock)
        {
            if (_disposed) return;
            active = _playbackStatus is "Playing" or "Paused";
            if (!enabled)
            {
                CancelIdleTimerLocked();
                _desiredOwned = false;
            }
            else if (active)
            {
                CancelIdleTimerLocked();
                _desiredOwned = true;
            }
        }

        _ = SyncNameAndEmitAsync(emitPlayback: active && enabled, emitMetadata: active && enabled);
    }

    private void CancelIdleTimerLocked()
    {
        // Only cancel and detach here; ReleaseAfterIdleGraceAsync owns Dispose()
        // so it can never touch a disposed CTS before or during Task.Delay.
        if (_idleReleaseCts is { } existing)
        {
            _idleReleaseCts = null;
            try { existing.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task ReleaseAfterIdleGraceAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(_idleReleaseDelay, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            cts.Dispose();
            return;
        }

        bool shouldSync = false;
        try
        {
            lock (_stateLock)
            {
                if (!ReferenceEquals(_idleReleaseCts, cts))
                    return;
                _idleReleaseCts = null;
                if (_disposed || _playbackStatus != "Stopped")
                    return;
                _desiredOwned = false;
                shouldSync = true;
            }
        }
        finally
        {
            cts.Dispose();
        }

        if (shouldSync)
            await SyncNameAsync().ConfigureAwait(false);
    }

    private async Task SyncNameAndEmitAsync(bool emitPlayback, bool emitMetadata)
    {
        try
        {
            await SyncNameAsync().ConfigureAwait(false);
            if (emitPlayback || emitMetadata)
                EmitPlayerPropertiesChanged(emitPlayback, emitMetadata, emitRate: false);
        }
        catch (Exception ex) when (!_disposed)
        {
            _log($"mpris: sync failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal async Task SyncNameAsync()
    {
        var conn = _connection;
        if (conn is null || _disposed) return;

        try
        {
            await _nameGate.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        try
        {
            bool want;
            bool owned;
            lock (_stateLock)
            {
                want = _desiredOwned && !_disposed;
                owned = _currentlyOwned;
            }

            if (want && !owned)
            {
                uint reply = await PortalDbus.RequestNameAsync(conn, BusName, flags: 4u).ConfigureAwait(false);
                // 1 = PRIMARY_OWNER, 4 = ALREADY_OWNER
                if (reply is 1u or 4u)
                {
                    lock (_stateLock) _currentlyOwned = true;
                    Status = $"active ({BusName})";
                }
                else
                {
                    _log($"mpris: RequestName({BusName}) returned {reply}");
                }
            }
            else if (!want && owned)
            {
                await PortalDbus.ReleaseNameAsync(conn, BusName).ConfigureAwait(false);
                lock (_stateLock) _currentlyOwned = false;
                Status = $"ready (idle, bus name {BusName})";
            }
        }
        catch (Exception ex) when (!_disposed)
        {
            _log($"mpris: bus name sync failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { _nameGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    // ------------------------------------------------------------- IMethodHandler

    public bool RunMethodHandlerSynchronously(Message message) => true;

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        try { return Dispatch(context); }
        catch (Exception ex)
        {
            _log($"mpris: {context.Request.InterfaceAsString}.{context.Request.MemberAsString} failed: {ex}");
            DbusReply.Error(context, "org.freedesktop.DBus.Error.Failed", ex.Message);
            return ValueTask.CompletedTask;
        }
    }

    private ValueTask Dispatch(MethodContext context)
    {
        var request = context.Request;

        if (context.IsDBusIntrospectRequest)
        {
            DbusReply.IntrospectXml(context, [IntrospectXml]);
            return ValueTask.CompletedTask;
        }

        switch (request.InterfaceAsString, request.MemberAsString)
        {
            case (PropertiesInterface, "GetAll"):
            {
                string iface = request.GetBodyReader().ReadString();
                ReplyGetAll(context, iface);
                break;
            }

            case (PropertiesInterface, "Get"):
            {
                var reader = request.GetBodyReader();
                string iface = reader.ReadString();
                string prop = reader.ReadString();
                ReplyGet(context, iface, prop);
                break;
            }

            case (PropertiesInterface, "Set"):
            {
                var reader = request.GetBodyReader();
                string iface = reader.ReadString();
                string prop = reader.ReadString();
                var value = reader.ReadVariantValue();
                HandleSet(context, iface, prop, value);
                break;
            }

            case (MediaPlayer2Interface, "Raise"):
                DispatchCommand(() => _raiseWindow());
                ReplyEmpty(context);
                break;

            case (MediaPlayer2Interface, "Quit"):
                ReplyEmpty(context);
                break;

            case (PlayerInterface, "PlayPause"):
                DispatchVerb(new Request { Verb = RequestVerb.PauseToggle });
                ReplyEmpty(context);
                break;

            case (PlayerInterface, "Play"):
                DispatchVerb(new Request { Verb = RequestVerb.Resume });
                ReplyEmpty(context);
                break;

            case (PlayerInterface, "Pause"):
                DispatchVerb(new Request { Verb = RequestVerb.Pause });
                ReplyEmpty(context);
                break;

            case (PlayerInterface, "Stop"):
                DispatchVerb(new Request { Verb = RequestVerb.Stop });
                ReplyEmpty(context);
                break;

            case (PlayerInterface, "Next"):
                DispatchVerb(new Request { Verb = RequestVerb.Seek, Sentences = +1 });
                ReplyEmpty(context);
                break;

            case (PlayerInterface, "Previous"):
                DispatchVerb(new Request { Verb = RequestVerb.Seek, Sentences = -1 });
                ReplyEmpty(context);
                break;

            case (PlayerInterface, "Seek") or (PlayerInterface, "SetPosition") or (PlayerInterface, "OpenUri"):
                ReplyEmpty(context);
                break;

            default:
                DbusReply.Error(context, "org.freedesktop.DBus.Error.UnknownMethod",
                    $"{request.InterfaceAsString}.{request.MemberAsString}");
                break;
        }

        return ValueTask.CompletedTask;
    }

    private static void ReplyEmpty(MethodContext context) => DbusReply.Empty(context);

    private void ReplyGetAll(MethodContext context, string iface)
    {
        if (!DbusReply.ShouldReply(context)) return;

        Dictionary<string, VariantValue> props;
        switch (iface)
        {
            case MediaPlayer2Interface:
                props = MediaPlayer2Properties();
                break;
            case PlayerInterface:
                props = PlayerProperties();
                break;
            default:
                DbusReply.Error(context, "org.freedesktop.DBus.Error.UnknownInterface", iface);
                return;
        }

        using var writer = context.CreateReplyWriter("a{sv}");
        writer.WriteDictionary(props);
        context.Reply(writer.CreateMessage());
    }

    private void ReplyGet(MethodContext context, string iface, string prop)
    {
        if (!DbusReply.ShouldReply(context)) return;

        Dictionary<string, VariantValue> props;
        switch (iface)
        {
            case MediaPlayer2Interface:
                props = MediaPlayer2Properties();
                break;
            case PlayerInterface:
                props = PlayerProperties();
                break;
            default:
                DbusReply.Error(context, "org.freedesktop.DBus.Error.UnknownInterface", iface);
                return;
        }

        if (!props.TryGetValue(prop, out var value))
        {
            DbusReply.Error(context, "org.freedesktop.DBus.Error.UnknownProperty", $"{iface}.{prop}");
            return;
        }

        using var writer = context.CreateReplyWriter("v");
        writer.WriteVariant(value);
        context.Reply(writer.CreateMessage());
    }

    private void HandleSet(MethodContext context, string iface, string prop, VariantValue value)
    {
        if (iface == PlayerInterface && prop == "Rate")
        {
            double requestedRate = value.Type == VariantValueType.Double ? value.GetDouble() : 1.0;
            int steps = RateToSteps(requestedRate);
            DispatchCommand(() =>
            {
                var response = _invoke(new Request
                {
                    Verb = RequestVerb.Rate,
                    RateSteps = steps,
                    RateAbsolute = true,
                });
                if (!response.Ok) _log($"mpris Rate: {response.Error}");
                EmitPlayerPropertiesChanged(emitPlayback: false, emitMetadata: false, emitRate: true);
            });
            ReplyEmpty(context);
            return;
        }

        if (iface == PlayerInterface && prop == "Volume")
        {
            ReplyEmpty(context);
            return;
        }

        DbusReply.Error(context, "org.freedesktop.DBus.Error.PropertyReadOnly", $"{iface}.{prop}");
    }

    private Dictionary<string, VariantValue> MediaPlayer2Properties() => new()
    {
        ["CanQuit"] = false,
        ["CanRaise"] = true,
        ["HasTrackList"] = false,
        ["Identity"] = "VibeSuperTonic",
        ["DesktopEntry"] = DesktopEntryId,
        ["SupportedUriSchemes"] = new Array<string>().AsVariantValue(),
        ["SupportedMimeTypes"] = new Array<string>().AsVariantValue(),
    };

    private Dictionary<string, VariantValue> PlayerProperties()
    {
        string status;
        string? text;
        long seq;
        lock (_stateLock)
        {
            status = _playbackStatus;
            text = _currentText;
            seq = _trackSeq;
        }

        double rate = Math.Clamp(_getRate(), 0.5, 2.0);
        return new Dictionary<string, VariantValue>
        {
            ["PlaybackStatus"] = status,
            ["Rate"] = rate,
            ["MinimumRate"] = 0.5,
            ["MaximumRate"] = 2.0,
            ["Volume"] = 1.0,
            ["Position"] = 0L,
            ["Metadata"] = BuildMetadata(text, seq),
            ["CanGoNext"] = true,
            ["CanGoPrevious"] = true,
            ["CanPlay"] = true,
            ["CanPause"] = true,
            ["CanSeek"] = false,
            ["CanControl"] = true,
        };
    }

    private VariantValue BuildMetadata(string? text, long seq)
    {
        var dict = new Dict<string, VariantValue>
        {
            ["mpris:trackid"] = new ObjectPath($"/org/mpris/MediaPlayer2/vibesupertonic/utterance/{Math.Max(seq, 1)}"),
            ["xesam:title"] = BuildTitle(text, _showSnippet()),
            ["xesam:artist"] = new Array<string>(["VibeSuperTonic"]).AsVariantValue(),
        };
        return dict.AsVariantValue();
    }

    private void EmitPlayerPropertiesChanged(bool emitPlayback, bool emitMetadata, bool emitRate)
    {
        var conn = _connection;
        if (conn is null || _disposed) return;

        string status;
        string? text;
        long seq;
        bool owned;
        lock (_stateLock)
        {
            status = _playbackStatus;
            text = _currentText;
            seq = _trackSeq;
            owned = _currentlyOwned;
        }
        if (!owned) return;

        var changed = new Dictionary<string, VariantValue>();
        if (emitPlayback) changed["PlaybackStatus"] = status;
        if (emitMetadata) changed["Metadata"] = BuildMetadata(text, seq);
        if (emitRate) changed["Rate"] = Math.Clamp(_getRate(), 0.5, 2.0);
        if (changed.Count == 0) return;

        try
        {
            using var writer = conn.GetMessageWriter();
            writer.WriteSignalHeader(
                destination: null,
                path: ObjectPath,
                @interface: PropertiesInterface,
                member: "PropertiesChanged",
                signature: "sa{sv}as");
            writer.WriteString(PlayerInterface);
            writer.WriteDictionary(changed);
            writer.WriteArray(Array.Empty<string>());
            conn.TrySendMessage(writer.CreateMessage());
        }
        catch (ObjectDisposedException)
        {
            // Disposing concurrently with a late session event.
        }
    }

    private void DispatchVerb(Request req) =>
        DispatchCommand(() =>
        {
            var response = _invoke(req);
            if (!response.Ok) _log($"mpris {req.Verb}: {response.Error}");
        });

    private void DispatchCommand(Action action) => _ = Task.Run(async () =>
    {
        try
        {
            await _commands.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _log($"mpris command failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { _commands.Release(); } catch (ObjectDisposedException) { }
        }
    });

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            CancelIdleTimerLocked();
            _desiredOwned = false;
        }
        _hub.Disconnected -= OnHubDisconnected;
        _hub.Reconnected -= OnHubReconnected;
        try { _stopping.Cancel(); } catch (ObjectDisposedException) { }
        var conn = Interlocked.Exchange(ref _connection, null);
        if (conn is not null)
        {
            bool wasOwned;
            lock (_stateLock) { wasOwned = _currentlyOwned; _currentlyOwned = false; }
            if (wasOwned)
            {
                try
                {
                    var releaseTask = PortalDbus.ReleaseNameAsync(conn, BusName);
                    _ = releaseTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    releaseTask.Wait(TimeSpan.FromMilliseconds(250));
                }
                catch { /* best effort */ }
            }
            if (!_ownsHub)
            {
                try { conn.RemoveMethodHandler(ObjectPath); } catch { }
            }
        }
        if (_ownsHub)
            _hub.Dispose();
        _stopping.Dispose();
        _nameGate.Dispose();
        _commands.Dispose();
    }

    private static readonly ReadOnlyMemory<byte> IntrospectXml = Encoding.UTF8.GetBytes(
        """
          <interface name="org.mpris.MediaPlayer2">
            <method name="Raise"/>
            <method name="Quit"/>
            <property name="CanQuit" type="b" access="read"/>
            <property name="CanRaise" type="b" access="read"/>
            <property name="HasTrackList" type="b" access="read"/>
            <property name="Identity" type="s" access="read"/>
            <property name="DesktopEntry" type="s" access="read"/>
            <property name="SupportedUriSchemes" type="as" access="read"/>
            <property name="SupportedMimeTypes" type="as" access="read"/>
          </interface>
          <interface name="org.mpris.MediaPlayer2.Player">
            <method name="Next"/>
            <method name="Previous"/>
            <method name="Pause"/>
            <method name="PlayPause"/>
            <method name="Stop"/>
            <method name="Play"/>
            <method name="Seek">
              <arg direction="in" name="Offset" type="x"/>
            </method>
            <method name="SetPosition">
              <arg direction="in" name="TrackId" type="o"/>
              <arg direction="in" name="Position" type="x"/>
            </method>
            <method name="OpenUri">
              <arg direction="in" name="Uri" type="s"/>
            </method>
            <property name="PlaybackStatus" type="s" access="read"/>
            <property name="Rate" type="d" access="readwrite"/>
            <property name="Metadata" type="a{sv}" access="read"/>
            <property name="Volume" type="d" access="readwrite"/>
            <property name="Position" type="x" access="read"/>
            <property name="MinimumRate" type="d" access="read"/>
            <property name="MaximumRate" type="d" access="read"/>
            <property name="CanGoNext" type="b" access="read"/>
            <property name="CanGoPrevious" type="b" access="read"/>
            <property name="CanPlay" type="b" access="read"/>
            <property name="CanPause" type="b" access="read"/>
            <property name="CanSeek" type="b" access="read"/>
            <property name="CanControl" type="b" access="read"/>
          </interface>
        """);
}
