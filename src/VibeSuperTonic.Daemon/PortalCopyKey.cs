using Tmds.DBus.Protocol;
using VibeSuperTonic.Core.IO;

namespace VibeSuperTonic.Daemon;

/// <summary>What one attempt to press Ctrl+C for the user came to.</summary>
/// <param name="Sent">The key was sent. It says nothing about whether anything was copied.</param>
/// <param name="Why">When it was not sent: the sentence the user is shown.</param>
/// <param name="Pending">Not sent yet because a person has a dialog to answer. The
/// press says so and stops; reading the stale selection instead is the bug this
/// feature exists for.</param>
internal readonly record struct CopyKeyResult(bool Sent, string? Why = null, bool Pending = false);

/// <summary>
/// Presses Ctrl+C in whichever application has the keyboard focus.
///
/// <para>A seam, like <see cref="ISelectionSource"/>, because the real thing needs
/// a desktop session, a portal and a person to click a dialog.</para>
/// </summary>
internal interface ICopyKey
{
    CopyKeyResult Send();
}

/// <summary>
/// Ctrl+C through the XDG RemoteDesktop portal, which is the one way a background
/// process may press a key on a Wayland desktop.
///
/// <para><b>Why this exists.</b> Reported 2026-10-30: in PdfCraft and similar
/// egui applications highlighting text never publishes a selection, so the hotkey
/// reads whatever was selected last. The only thing that worked was Ctrl+C by
/// hand. Measured the same day on Plasma 6 / Wayland: a session created through
/// this portal with the keyboard device pressed Ctrl+C in PdfCraft and the text
/// arrived on the clipboard; a session started with a remembered
/// <c>restore_token</c> opened with no dialog (0.0 s against 2.9 s).</para>
///
/// <para><b>The first press asks the desktop's permission, and the dialog is a
/// person's to answer.</b> Setup therefore runs in the background and the press
/// that started it is told to try again, rather than holding the hotkey for the
/// length of a dialog. The grant is remembered in <c>remotedesktop.token</c>
/// beside <c>settings.json</c>, so a later daemon start does not ask again.</para>
///
/// <para>The session stays open for the daemon's life: closing it revokes the
/// grant. A call that fails drops it, and the next press sets up again.</para>
/// </summary>
internal sealed class PortalCopyKey : ICopyKey, IDisposable
{
    private const string RemoteDesktop = "org.freedesktop.portal.RemoteDesktop";

    private const uint KeyboardDevice = 1;
    /// <summary>"Persist until revoked" in the portal's vocabulary.</summary>
    private const uint PersistUntilRevoked = 2;
    private const int LeftCtrl = 29, KeyC = 46;                // evdev codes

    /// <summary>
    /// The hotkey is Ctrl+` and its modifier is usually still down when the press
    /// reaches the daemon. Sending the key at once would arrive as Ctrl pressed
    /// twice. Not measured against a real hotkey yet; see the setting's notes.
    /// </summary>
    internal const int ReleaseGraceMs = 250;

    /// <summary>
    /// Brief wait on the first press when a persisted <c>remotedesktop.token</c> is
    /// already on disk: a valid restore_token completes in ~50–60 ms with no dialog,
    /// letting the very first hotkey press succeed instead of returning a false
    /// "approve the dialog" error. If the token was revoked and a dialog appears,
    /// the wait expires quickly and returns <c>Pending: true</c>.
    /// </summary>
    internal const int SavedTokenWaitMs = 350;

    private static readonly TimeSpan DialogPatience = TimeSpan.FromMinutes(2);

    private readonly string _tokenFile;
    private readonly Action<string> _log;
    private readonly Func<Task>? _setUpOverride;
    private readonly DbusSessionHub _hub;
    private readonly bool _ownsHub;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task? _setup;
    private Connection? _connection;
    private string? _session;
    private string? _setupFailure;
    private bool _disposed;
    private int _sessionCounter;

    public PortalCopyKey(
        string dataDir,
        Action<string> log,
        Func<Task>? setUpOverride = null,
        DbusSessionHub? dbusHub = null)
    {
        _tokenFile = Path.Combine(dataDir, "remotedesktop.token");
        _log = log;
        _setUpOverride = setUpOverride;
        _ownsHub = dbusHub is null;
        _hub = dbusHub ?? new DbusSessionHub(log);
        _hub.Disconnected += OnHubDisconnected;
    }

    private void OnHubDisconnected(Exception? reason)
    {
        lock (_lock)
        {
            _session = null;
            _connection = null;
        }
    }

    internal void RecordSetupFailureForTest(string why)
    {
        lock (_lock) _setupFailure = why;
    }

    /// <summary>
    /// Eagerly restore an already-granted RemoteDesktop portal session in the background
    /// when a saved <c>remotedesktop.token</c> exists on disk, so the first hotkey press
    /// after daemon startup does not fail with a false "waiting for permission" refusal.
    /// Does nothing when no saved token exists (never pops a dialog before a press).
    /// </summary>
    public void TryWarmSavedSession()
    {
        if (ReadToken() is null) return;
        lock (_lock)
        {
            if (_disposed || _session is not null || (_setup is not null && !_setup.IsCompleted))
                return;
            _setup = Task.Run(_setUpOverride ?? SetUpAsync);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _connection = null;
            _session = null;
        }
        _hub.Disconnected -= OnHubDisconnected;
        try { _stopping.Cancel(); } catch (ObjectDisposedException) { }
        if (_ownsHub)
            _hub.Dispose();
    }

    public CopyKeyResult Send()
    {
        Connection? connection;
        string? session;
        Task? waitSetup = null;

        lock (_lock)
        {
            if (_disposed)
                return new CopyKeyResult(false, "the portal key helper is shutting down");

            connection = _connection;
            session = _session;
            if (session is null)
            {
                if (_setup is null || _setup.IsCompleted)
                {
                    // Surface the previous setup failure/denial first WITHOUT immediately
                    // popping the permission dialog back up (#132). Only the next press
                    // ("Press again to be asked once more") starts a fresh SetUpAsync.
                    if (_setupFailure is { } last)
                    {
                        _setupFailure = null;
                        return new CopyKeyResult(false, last, Pending: false);
                    }
                    _setup = Task.Run(_setUpOverride ?? SetUpAsync);
                }

                if (ReadToken() is not null)
                {
                    waitSetup = _setup;
                }
                else
                {
                    return new CopyKeyResult(false,
                        "waiting for your permission to press Ctrl+C for you. Approve the " +
                        "dialog the desktop is showing, then press the hotkey again.", Pending: true);
                }
            }
        }

        if (waitSetup is not null)
        {
            try { waitSetup.Wait(SavedTokenWaitMs, _stopping.Token); }
            catch { /* handled below via _session / _setupFailure */ }

            lock (_lock)
            {
                if (_disposed)
                    return new CopyKeyResult(false, "the portal key helper is shutting down");

                connection = _connection;
                session = _session;
                if (session is null)
                {
                    if (_setupFailure is { } last)
                    {
                        _setupFailure = null;
                        return new CopyKeyResult(false, last, Pending: false);
                    }
                    return new CopyKeyResult(false,
                        "waiting for your permission to press Ctrl+C for you. Approve the " +
                        "dialog the desktop is showing, then press the hotkey again.", Pending: true);
                }
            }
        }

        try
        {
            Thread.Sleep(ReleaseGraceMs);
            foreach (var (code, down) in new[] { (LeftCtrl, true), (KeyC, true), (KeyC, false), (LeftCtrl, false) })
                connection!.CallMethodAsync(BuildKey(connection!, session!, code, down)).GetAwaiter().GetResult();
            return new CopyKeyResult(true);
        }
        catch (Exception ex)
        {
            // The session is gone (the desktop revoked it, or restarted). Clear our
            // session state; only invalidate the shared connection if the transport died.
            _log($"auto-copy: sending Ctrl+C failed: {ex.GetType().Name}: {ex.Message}");
            lock (_lock)
            {
                if (ReferenceEquals(_connection, connection))
                {
                    _session = null;
                    _connection = null;
                }
            }
            if (ex is DisconnectedException or ObjectDisposedException)
                _hub.InvalidateConnection(connection);
            return new CopyKeyResult(false, "the desktop refused the Ctrl+C key press; press the hotkey again to set it up again.");
        }
    }

    private async Task SetUpAsync()
    {
        string? saved = null;
        try
        {
            Connection? connection = await _hub.GetConnectionAsync(_stopping.Token).ConfigureAwait(false);
            if (connection is null)
            {
                if (_disposed) return;
                throw new InvalidOperationException("no session bus, so the daemon was started outside the desktop session");
            }
            string sessionToken = $"vst_{Environment.ProcessId}_{Interlocked.Increment(ref _sessionCounter)}";

            var created = await RequestAsync(connection, "CreateSession",
                token => BuildCreateSession(connection, token, sessionToken), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            string session = created["session_handle"].GetString();

            saved = ReadToken();
            await RequestAsync(connection, "SelectDevices",
                token => BuildSelectDevices(connection, session, token, saved), TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            var started = await RequestAsync(connection, "Start",
                token => BuildStart(connection, session, token), DialogPatience).ConfigureAwait(false);

            if (started.TryGetValue("restore_token", out var fresh))
                WriteToken(fresh.GetString());

            lock (_lock)
            {
                if (_disposed)
                    return;

                _connection = connection;
                _session = session;
            }
            _log("auto-copy: the desktop granted keyboard access");
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            if (ex is PortalDeniedException && saved is not null)
                DeleteToken();
            string why = ex is PortalDeniedException
                ? "the desktop did not allow the key press, so the hotkey will keep reading the selection only. Press again to be asked once more."
                : $"could not set up the key press ({ex.Message})";
            _log($"auto-copy: {why} [{ex.GetType().Name}]");
            lock (_lock) _setupFailure = why;
        }
    }

    private sealed class PortalDeniedException() : Exception("denied");

    /// <summary>
    /// One portal call that answers later, on a <c>Request</c> object.
    /// </summary>
    private async Task<Dictionary<string, VariantValue>> RequestAsync(
        Connection connection, string member,
        Func<string, MessageBuffer> build, TimeSpan patience)
    {
        var (code, results) = await PortalDbus.RequestAsync(
            connection, "vstreq", member, build, patience, _stopping.Token).ConfigureAwait(false);
        // 0 success, 1 the user cancelled, 2 anything else.
        if (code == 1) throw new PortalDeniedException();
        if (code != 0) throw new InvalidOperationException($"{member}: the portal answered {code}");
        return results;
    }

    // MessageWriter is built and used in one method and never handed to a callback:
    // passing it on copies it, and the copy's writes are lost, which the bus answers
    // by closing the connection ("Connection closed by peer", found 2026-10-30).
    private static MessageBuffer BuildCreateSession(Connection connection, string token, string sessionToken)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalDbus.PortalService, path: PortalDbus.PortalPath, @interface: RemoteDesktop,
            member: "CreateSession", signature: "a{sv}");
        writer.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["handle_token"] = token,
            ["session_handle_token"] = sessionToken,
        });
        return writer.CreateMessage();
    }

    private static MessageBuffer BuildSelectDevices(Connection connection, string session, string token, string? restore)
    {
        var options = new Dictionary<string, VariantValue>
        {
            ["handle_token"] = token,
            ["types"] = KeyboardDevice,
            ["persist_mode"] = PersistUntilRevoked,
        };
        if (restore is not null) options["restore_token"] = restore;

        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalDbus.PortalService, path: PortalDbus.PortalPath, @interface: RemoteDesktop,
            member: "SelectDevices", signature: "oa{sv}");
        writer.WriteObjectPath(session);
        writer.WriteDictionary(options);
        return writer.CreateMessage();
    }

    private static MessageBuffer BuildStart(Connection connection, string session, string token)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalDbus.PortalService, path: PortalDbus.PortalPath, @interface: RemoteDesktop,
            member: "Start", signature: "osa{sv}");
        writer.WriteObjectPath(session);
        writer.WriteString("");                                   // parent window
        writer.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = token });
        return writer.CreateMessage();
    }

    private static MessageBuffer BuildKey(Connection connection, string session, int code, bool down)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalDbus.PortalService, path: PortalDbus.PortalPath, @interface: RemoteDesktop,
            member: "NotifyKeyboardKeycode", signature: "oa{sv}iu");
        writer.WriteObjectPath(session);
        writer.WriteDictionary(new Dictionary<string, VariantValue>());
        writer.WriteInt32(code);
        writer.WriteUInt32(down ? 1u : 0u);
        return writer.CreateMessage();
    }

    private string? ReadToken()
    {
        try { return File.Exists(_tokenFile) ? File.ReadAllText(_tokenFile).Trim() is { Length: > 0 } t ? t : null : null; }
        catch (IOException) { return null; }
    }

    private void WriteToken(string token)
    {
        try { AtomicFile.WriteAllText(_tokenFile, token, privatePermissions: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"auto-copy: could not remember the permission ({ex.Message}); the desktop will ask again next start");
        }
    }

    private void DeleteToken()
    {
        try { if (File.Exists(_tokenFile)) File.Delete(_tokenFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
