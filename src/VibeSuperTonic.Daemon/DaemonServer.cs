using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Core.Updates;
using VibeSuperTonic.Daemon.Interop;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// The control socket, the state machine, and the one place a request from the
/// hotkey, the tray or D-Bus is turned into an action.
///
/// <para><b>The state machine lives here, not in the client.</b> The client
/// connects, writes one line and exits — it has nothing to remember, which is
/// what lets it be a process that starts in a millisecond, and what makes the
/// behaviour identical no matter which surface the request came from.</para>
///
/// <para><b>Events go out over <c>subscribe</c> and nowhere else</b> [R-1]. The
/// tray and window will live in this process in Phase 6, which makes it trivial
/// for them to read session state directly — and then splitting them out, or
/// adding any external subscriber, becomes a rewrite. Building the stream first,
/// with a client that only prints it, is the enforcement.</para>
/// </summary>
public sealed partial class DaemonServer : IDisposable
{
    private readonly DaemonOptions _options;
    private readonly HostConfig _config;
    private readonly ISelectionSource _selection;
    private readonly ISynthesizer _synth;
    private readonly SpeechSession _session;
    private readonly LazyAudioSink? _sink;
    private readonly ToggleGate _gate = new();
    private readonly object _gateLock = new();

    /// <summary>
    /// Serializes utterance planning, provider re-evaluation, engine selection,
    /// sink retuning, and <see cref="SpeechSession.Speak"/>/<see cref="SpeechSession.Restart"/>
    /// against <c>RenderAsync</c> and startup selection.
    /// Strict lock order: <c>_utteranceGate</c> before <c>_gateLock</c>, never reverse.
    /// </summary>
    private readonly object _utteranceGate = new();

    /// <summary>
    /// Pure leaf lock guarding all mutable <see cref="HostConfig"/> reads and
    /// <see cref="HostConfig.Reload"/> calls on this server.
    /// Never acquire <c>_utteranceGate</c>, <c>_gateLock</c>, <c>Subscriber.Lock</c>,
    /// <c>_session</c>, <c>_engines</c>, <c>_switch</c>, or perform socket/log I/O inside it.
    /// Lock order: <c>_utteranceGate</c> -> <c>_configGate</c>, and
    /// <c>Subscriber.Lock</c> -> <c>_configGate</c>.
    /// </summary>
    private readonly object _configGate = new();
    private bool _utteranceStarted;
    private long _utteranceEpoch;
    private long _loadingEpoch;
    private string? _loadingSlot;
    private string? _loadingText;
    private string? _activeVoice;
    private string? _activeLanguage;
    private string? _pendingVoice;
    private string? _pendingLanguage;

    internal long UtteranceEpoch => Volatile.Read(ref _utteranceEpoch);

    /// <summary>
    /// The hotkey speed step (<see cref="RequestVerb.Rate"/>, review item 92),
    /// under <see cref="_gateLock"/>. In memory on purpose: it is a listening
    /// adjustment, not a setting, and settings.json has one writer.
    /// </summary>
    private int _rateSteps;

    private readonly ConcurrentDictionary<Guid, Subscriber> _subscribers = new();
    private volatile bool _modelLoaded;

    private readonly EngineRegistry? _engines;
    private readonly Func<VoiceEngine, IReadOnlyList<string>>? _sweepableGpuProviders;

    /// <summary>
    /// What the startup check concluded about this install, computed once in
    /// <c>Program</c> before the socket existed and reported by <c>config</c>.
    ///
    /// <para>Held rather than recomputed per request, because it is a statement
    /// about a comparison that happened at startup: the fingerprint is rewritten
    /// as soon as it is read, so asking again would compare now against now and
    /// answer "nothing moved" no matter what.</para>
    /// </summary>
    private readonly VibeSuperTonic.Core.Install.InstallCheck? _installCheck;
    private readonly Func<int>? _auxiliaryCpuThreads;

    /// <summary>
    /// What this daemon has measured about its own speech, for
    /// <see cref="RequestVerb.Diagnostics"/>. Fed from the session's events here
    /// and from the render path by <see cref="DiagnosticSynthesizer"/>; never null,
    /// so a test that builds a server without one still gets an honest, empty
    /// answer rather than a NullReferenceException.
    /// </summary>
    private readonly DiagnosticsTracker _diagnostics;
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    private ExecutionDecision Execution =>
        _engines?.ResolveExecutionFor(_config.ResolveEngine(EffectiveVoice), _config.PrecisionFor(EffectiveVoice)).Decision
        ?? new ExecutionDecision(CpuBudget.Auto, "cpu", "not recorded", FromProfile: false);

    private (ExecutionDecision? Decision, int InterOpThreads) ExecutionAndInterOpFor(
        string? engineKey, string? precision)
    {
        if (_engines is null || !EngineCapabilities.TryParseEngine(engineKey, out var engine))
            return (null, 0);

        var (engDecision, engInterOp) = _engines.ResolveExecutionFor(engine, precision);
        if (engDecision is not null)
        {
            int interOp = engInterOp > 0
                ? engInterOp
                : CpuBudget.InterOpThreads(_config.Settings.OnnxInterOpThreads);
            return (engDecision, interOp);
        }

        return (null, 0);
    }

    private ExecutionDecision? ExecutionFor(string? engineKey, string? precision) =>
        ExecutionAndInterOpFor(engineKey, precision).Decision;

    // 0 idle, 1 sweeping. A second benchmark would measure the first one.
    private int _benchmarking;
    // 0 pre-sweep (calibration drain / Load Guard), 1 active sweep (TryMarkInProgress..finally).
    private int _benchmarkSweepActive;
    private string? _activeBenchmarkVoice;

    /// <summary>
    /// Linked to the token <see cref="RunAsync"/> was given, so the daemon can
    /// stop itself without <c>Program</c> having to hand its lifetime source into
    /// the server. Cancelling it ends the accept loop exactly as a signal does,
    /// which means <c>shutdown</c> and SIGTERM leave by the same door — and that
    /// door is the one already known to stop speech and release the audio device
    /// cleanly.
    /// </summary>
    private CancellationTokenSource? _stopping;

    /// <summary>Bound by <see cref="Bind"/>, served by <see cref="RunAsync"/>, closed by Dispose.</summary>
    private Socket? _listener;
    private string? _boundPath;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>True when the socket is an abstract name (a snap's) rather than a file.</summary>
    private bool _abstractSocket;

    /// <summary>
    /// Raised, with the waiting revision, when snapd is holding an update back
    /// because this snap is running. The tray asks the user. See
    /// <see cref="SnapUpdateWatch"/>.
    /// </summary>
    public event Action<int>? UpdatePending;

    /// <summary>The revision last reported through <see cref="UpdatePending"/>, or 0.</summary>
    private int _pendingRevision;
    public DaemonServer(DaemonOptions options, HostConfig config, ISynthesizer synth,
        SpeechSession session, ISelectionSource? selection = null, LazyAudioSink? sink = null,
        EngineRegistry? engines = null,
        VibeSuperTonic.Core.Install.InstallCheck? installCheck = null,
        DiagnosticsTracker? diagnostics = null,
        Func<int>? auxiliaryCpuThreads = null,
        Func<VoiceEngine, IReadOnlyList<string>>? sweepableGpuProviders = null)
    {
        _diagnostics = diagnostics ?? new DiagnosticsTracker();
        _options = options;
        _config = config;
        _synth = synth;
        _session = session;
        _selection = selection ?? new NullSelectionSource();
        _sink = sink;
        _engines = engines;
        _installCheck = installCheck;
        _auxiliaryCpuThreads = auxiliaryCpuThreads;
        _sweepableGpuProviders = sweepableGpuProviders;

        _session.Emitted += OnSessionEvent;
    }

    private sealed class Subscriber
    {
        /// <summary>
        /// How many lines a subscriber may fall behind before it is dropped. At
        /// three or four word boundaries a second that is minutes of slack, far
        /// more than a GC pause or a busy window needs, and small enough that a
        /// subscriber which has stopped reading costs a few hundred KB at most.
        /// </summary>
        public const int QueueLines = 1024;

        public required StreamWriter Writer { get; init; }

        /// <summary>
        /// Lines waiting for <see cref="PumpAsync"/>. Events are raised on the
        /// audio thread, so they are queued here and never written to the socket
        /// from there: a subscriber that stops reading fills its socket buffer,
        /// and a blocking write would freeze speech mid-word.
        /// </summary>
        public Channel<string> Queue { get; } = Channel.CreateBounded<string>(
            new BoundedChannelOptions(QueueLines) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        /// <summary>Ends this connection: the pump, and the read that parks it.</summary>
        public required CancellationTokenSource Abort { get; init; }

        /// <summary>What connected, from the subscribe request's hello. Null for
        /// an anonymous subscriber, which is what `vst-ctl subscribe` is.</summary>
        public string? Kind { get; init; }
        public int? Pid { get; init; }
        public volatile bool UiFocused;

        public object Lock { get; } = new();
    }

    /// <summary>
    /// Is a window attached? The tray icon's answer — it shows a different state
    /// when the Reader is open, and the daemon owns the icon while the UI comes
    /// and goes.
    /// </summary>
    public bool UiAttached =>
        _subscribers.Values.Any(s => s.Kind == Request.ClientKindUi);

    /// <summary>
    /// Whether <paramref name="pid"/> belongs to an attached UI subscriber.
    /// <c>vibesupertonic-ui</c> owns its X11 windows in its own process, so
    /// <see cref="X11SelectionSource"/> asks this alongside <c>Environment.ProcessId</c>.
    /// </summary>
    public bool IsOwnUiPid(int pid) =>
        pid > 0 && _subscribers.Values.Any(s => s.Kind == Request.ClientKindUi && s.Pid == pid);

    /// <summary>
    /// True while an attached <see cref="Request.ClientKindUi"/> subscriber reports
    /// that our own window holds keyboard focus (#44/#110).
    /// </summary>
    public bool UiFocused =>
        _subscribers.Values.Any(s => s.Kind == Request.ClientKindUi && s.UiFocused);

    internal const int DefaultMaxRequestChars = 16 * 1024 * 1024;
    internal const int MaxSubscriberLineChars = 4096;
    internal int MaxRequestChars { get; set; } = DefaultMaxRequestChars;

    internal void RunStartupSelection()
    {
        try
        {
            if (Volatile.Read(ref _utteranceStarted) || _session.State != SpeechState.Idle) return;
            if (_engines is { } engines)
            {
                string startupVoice;
                lock (_configGate)
                    startupVoice = EngineRegistry.StartupVoice(NonBlank(_options.VoiceOverride), _config);
                if (Volatile.Read(ref _utteranceStarted) || _session.State != SpeechState.Idle) return;
                if (engines.SelectAtStartup(
                        startupVoice,
                        () => Volatile.Read(ref _utteranceStarted) || _session.State != SpeechState.Idle) is { Error: { } engineError })
                    Log($"engine: {engineError}");
            }
        }
        catch (Exception ex)
        {
            Log($"engine: startup selection failed, the first press selects instead: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Raised when that answer changes, so the tray icon can redraw.</summary>
    public event Action? UiAttachedChanged;

    /// <summary>Raised after <c>settings.json</c> or <c>pronunciations.json</c> is reloaded.</summary>
    public event Action? ConfigReloaded;

    /// <summary>Raised when the background GitHub checker discovers a newer non-skipped release.</summary>
    public event Action<UpdateCheckResult>? GitHubUpdateAvailable;

    /// <summary>GitHub update checker, AppImage updater, and post-update store hygiene service.</summary>
    internal AppUpdateService? UpdateService { get; set; }

    /// <summary>Set right before shutdown when an AppImage self-update wants to relaunch the new daemon.</summary>
    public string? PendingRestartAppImage { get; private set; }

    /// <summary>True when the daemon is speaking, loading a cold slot, installing a voice, or benchmarking.</summary>
    public bool IsBusyForUpdate
    {
        get
        {
            if (_session.State != SpeechState.Idle
                || Volatile.Read(ref _installing) != 0
                || Volatile.Read(ref _benchmarking) != 0)
                return true;
            lock (_gateLock) return _loadingSlot is not null;
        }
    }

    /// <summary>Current in-memory hotkey speed factor (1.0 when at step 0).</summary>
    internal double CurrentRateScale
    {
        get { lock (_gateLock) return Protocol.RateScale(_rateSteps); }
    }

    /// <summary>
    /// What the tray is doing, for <c>status</c>. A function rather than a value
    /// because the tray is built after this server — it needs a way to invoke
    /// verbs — and because the honest answer changes while the daemon runs.
    ///
    /// <para>It is reported at all because the alternative is the failure mode
    /// the plan names: a daemon with no session bus presents as a tray that
    /// silently never appears, with nothing anywhere saying why.</para>
    /// </summary>
    public Func<string>? TrayStatus { get; set; }

    /// <summary>Snapshot of GlobalShortcuts portal / desktop bindings and autostart state.</summary>
    public Func<ShortcutsPayload>? ShortcutsStatus { get; set; }

    /// <summary>Async handler for <see cref="RequestVerb.ShortcutsConfigure"/>.</summary>
    public Func<string?, Task<Response>>? ShortcutsConfigureHandler { get; set; }

    /// <summary>Optional audio earcon player invoked when <c>EarconsEnabled</c> is true (#42).</summary>
    public Action<EarconKind>? EarconPlayer { get; set; }

    private void PlayEarcon(EarconKind kind)
    {
        bool enabled;
        lock (_configGate) enabled = _config.Settings.EarconsEnabled;
        if (!enabled) return;
        try { EarconPlayer?.Invoke(kind); }
        catch { /* best effort cue */ }
    }

    /// <summary>
    /// Run a verb as though it had arrived on the socket. The tray's only way in
    /// — it is a client that happens to share a process, and parity says its
    /// menu rows call the same verbs <c>vst-ctl</c> does rather than reaching
    /// past them into the session.
    /// </summary>
    public Response Invoke(Request request) => Handle(request);

    /// <summary>
    /// The session the socket's clients last reported, for the tray's window.
    /// Fed only from the socket: <see cref="Invoke"/> is the tray, which is this
    /// process, and carries the very environment this replaces.
    /// </summary>
    public ClientDisplay ClientDisplay { get; } = new();

    // --------------------------------------------------------------- listening

    /// <summary>
    /// Bind and serve until <paramref name="token"/> fires.
    /// </summary>
    /// <exception cref="IOException">Another daemon holds the socket.</exception>
    /// <summary>
    /// Claim the control socket, and nothing else.
    ///
    /// <para><b>Separate from <see cref="RunAsync"/> so it can happen FIRST.</b>
    /// Binding used to be the first thing the accept loop did, which put it
    /// after the tray icon and after <c>--preload</c>. Both are wrong in the
    /// same direction: a daemon that loses the race for the socket registers a
    /// tray icon and then exits, so for a moment the user has two — and a
    /// preloading daemon spends seconds loading the model set before it listens,
    /// while <c>vst-ctl</c>'s autostart waits five seconds for an answer and then
    /// reports that it started a daemon which never accepted a connection. The
    /// second one is [R-5](LINUX-PORT-ARCHIVE.md#r-5) arriving through the door
    /// R-5 opened.</para>
    ///
    /// <para>Idempotent: <see cref="RunAsync"/> calls it when nothing else has.</para>
    /// </summary>
    public void Bind()
    {
        if (_listener is not null) return;

        string path = Protocol.SocketPath();

        // An abstract name — a snap's, see SnapPeer — is not a file: there is no
        // directory to make, no mode to set and no stale file to clear, and a
        // second daemon is refused by bind() itself. What replaces the file
        // mode is the peer check in RunAsync.
        _abstractSocket = Protocol.IsAbstract(path);
        if (!_abstractSocket)
        {
            string dir = Path.GetDirectoryName(path)!;

            try
            {
                Directory.CreateDirectory(dir);
                // Explicit rather than inherited. Under $XDG_RUNTIME_DIR the parent is
                // already 0700, but the /tmp fallback is world-writable and the socket
                // is a remote-control interface for the user's speakers.
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (UnauthorizedAccessException ex)
            {
                // The /tmp fallback (no $XDG_RUNTIME_DIR) is shared, so the
                // directory can already exist and belong to another user, or sit
                // under a parent this user cannot write. Both throw
                // UnauthorizedAccessException, which is not an IOException, so it
                // left Main unhandled: exit 134, a core file, nothing in the log.
                // Reported as every other reason this cannot bind is.
                throw new IOException(
                    $"cannot use {dir} for the control socket: {ex.Message} " +
                    "It may belong to another user; set $XDG_RUNTIME_DIR, or remove the directory.", ex);
            }

            ClearStaleSocket(path);
        }

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            try
            {
                listener.Bind(Protocol.EndPoint(path));
            }
            catch (SocketException ex)
            {
                // Two daemons started at once and the other won the race between
                // ClearStaleSocket and Bind.
                throw new IOException($"could not bind {path}: {ex.Message}", ex);
            }
            catch (ArgumentException ex)
            {
                throw new IOException(
                    $"cannot use {path} as a control socket: {ex.Message} " +
                    "Set $XDG_RUNTIME_DIR to a shorter directory.", ex);
            }

            if (!_abstractSocket)
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            listener.Listen(512);
            _listener = listener;
            _boundPath = path;
        }
        catch
        {
            listener.Dispose();
            throw;
        }

        Log($"listening on {path}");
    }

    /// <summary>
    /// How the accept loop takes its next connection. A seam for the tests, which
    /// cannot make the kernel fail accept() on demand; nothing else sets it.
    /// </summary>
    internal Func<Socket, CancellationToken, ValueTask<Socket>> Accept { get; set; } =
        static (listener, token) => listener.AcceptAsync(token);

    /// <summary>
    /// The pause after a failed accept: long enough that EMFILE does not spin a
    /// core, short enough that the press after it is not noticeably late.
    /// </summary>
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(200);

    public async Task RunAsync(CancellationToken token)
    {
        Bind();
        var listener = _listener!;

        // Everything below runs on the linked token rather than the caller's, so
        // that the `shutdown` verb can end the loop from inside a connection.
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        _stopping = stopping;
        var serving = stopping.Token;
        _ = WatchForUpdateAsync(serving);
        _ = WatchForGitHubUpdateAsync(serving);

        var activeClients = new ConcurrentDictionary<Task, byte>();
        int acceptFailures = 0;
        try
        {
            while (!serving.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await Accept(listener, serving);
                    acceptFailures = 0;
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException ex) when (!serving.IsCancellationRequested
                                                  && ex.SocketErrorCode != SocketError.OperationAborted
                                                  && ReferenceEquals(_listener, listener))
                {
                    // EMFILE when the process is out of descriptors, ECONNABORTED
                    // when a client gave up in the queue. Neither is an
                    // IOException, so this used to end the daemon with nothing in
                    // its log: exit 134, the socket file deleted by the finally,
                    // and the press lost. One bad accept costs one connection, not
                    // the daemon. Logged on the first failure of a run and every
                    // 100th after, so a descriptor leak does not fill the log at
                    // the pause's rate.
                    if (acceptFailures++ % 100 == 0)
                        Log($"accept failed ({ex.SocketErrorCode}: {ex.Message}); still listening" +
                            (acceptFailures > 1 ? $", {acceptFailures} failures in a row" : ""));
                    try { await Task.Delay(AcceptRetryDelay, serving); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                // An abstract socket has no file mode, so anyone on the machine
                // can connect to it. Only this user may drive these speakers.
                if (_abstractSocket && !PeerCredentials.IsSameUser(client))
                {
                    Log($"refused a connection from uid {PeerCredentials.PeerUid(client)?.ToString() ?? "unknown"}: " +
                        "only this daemon's own user may control it");
                    client.Dispose();
                    continue;
                }

                // Track active handlers without stalling accept so shutdown cancels
                // and drains in-flight Render/Benchmark/VoiceClone work before disposal.
                var serveDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                activeClients.TryAdd(serveDone.Task, 0);
                _ = Task.Run(async () =>
                {
                    try { await ServeAsync(client, serving).ConfigureAwait(false); }
                    finally
                    {
                        activeClients.TryRemove(serveDone.Task, out _);
                        serveDone.TrySetResult();
                    }
                }, CancellationToken.None);
            }
        }
        finally
        {
            try { stopping.Cancel(); } catch (ObjectDisposedException) { }
            _stopping = null;
            listener.Close();
            _listener = null;
            string? boundPath = _boundPath;
            _boundPath = null;
            // The socket file, not the listener: delete the exact path we bound
            // so env changes during shutdown/tests cannot touch another socket.
            if (!_abstractSocket && boundPath is not null)
                try { File.Delete(boundPath); } catch { /* going away anyway */ }

            // Drain active connection handlers (especially in-flight RenderAsync holding
            // EngineLeases on native ONNX/CUDA sessions) before returning to Program teardown.
            var remaining = activeClients.Keys.ToArray();
            if (remaining.Length > 0)
            {
                try { await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch { /* bounded shutdown drain */ }
            }
        }
    }

    /// <summary>
    /// End the accept loop, as if a signal had arrived. Safe to call more than
    /// once and safe to call before <see cref="RunAsync"/> has started, which is
    /// what the null check is for — a client cannot reach this before the socket
    /// exists, but a test can.
    /// </summary>
    private void RequestShutdown()
    {
        Interlocked.Increment(ref _utteranceEpoch);
        lock (_gateLock) ClearLoadingLocked();
        try { _stopping?.Cancel(); }
        catch (ObjectDisposedException) { /* already on the way out */ }
    }

    /// <summary>
    /// Remove a socket file left behind by a daemon that died without cleaning
    /// up — a crash, or a kill -9. Probing by connecting is the only reliable
    /// test: the file's existence says nothing about whether anyone is
    /// listening, and deleting a live daemon's socket would leave it running but
    /// unreachable, which is far worse than refusing to start.
    /// </summary>
    private static void ClearStaleSocket(string path)
    {
        if (!File.Exists(path)) return;

        try
        {
            using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            probe.Connect(new UnixDomainSocketEndPoint(path));
            throw new IOException($"another vibesupertonicd is already listening on {path}");
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            // Nobody is listening: the file outlived its daemon. This is the
            // only error that proves that, and therefore the only one that
            // justifies deleting the file.
            File.Delete(path);
        }
        catch (SocketException ex)
        {
            // Anything else — EAGAIN from a saturated accept queue being the
            // realistic one — means the daemon may well be alive and merely
            // busy. The old code deleted the socket for any SocketException at
            // all, so a burst of load could make a second daemon unlink a live
            // daemon's socket and bind its own: two processes, one holding the
            // audio device and now unreachable by any client. This method's own
            // comment already said that is far worse than refusing to start,
            // and it is exactly what the code did.
            throw new IOException(
                $"could not determine whether a daemon is listening on {path} " +
                $"({ex.SocketErrorCode}). Refusing to start rather than risk " +
                "unlinking a live daemon's socket.", ex);
        }
    }

    // ------------------------------------------------------------- connections

    private async Task ServeAsync(Socket client, CancellationToken token)
    {
        Guid id = Guid.NewGuid();
        try
        {
            using var _ = client;
            await using var stream = new NetworkStream(client, ownsSocket: false);
            // detectEncodingFromByteOrderMarks: false is load-bearing, not
            // tidiness. It defaults to true, and the protocol is bytes from an
            // arbitrary local client — so a request beginning 0xFF 0xFE is read
            // as a UTF-16LE byte-order mark, silently switches this connection's
            // decoder, and every subsequent byte is decoded as UTF-16. The
            // newline that frames the protocol then never appears and the
            // connection hangs until the client times out. Found by fuzzing:
            // "raw binary" was the one malformed input that produced no reply
            // at all rather than "unparseable request".
            using var reader = new StreamReader(
                stream, Utf8NoBom, detectEncodingFromByteOrderMarks: false);
            var bounded = new BoundedLineReader(reader);
            using var writer = new StreamWriter(stream, Utf8NoBom, leaveOpen: true) { AutoFlush = true };

            while (!token.IsCancellationRequested)
            {
                var (line, eof, tooLong) = await bounded.ReadLineAsync(MaxRequestChars, token);
                if (eof) break;                       // client hung up
                if (tooLong)
                {
                    await WriteAsync(writer, Response.Fail($"request too large (limit {MaxRequestChars:N0} characters)"));
                    continue;
                }

                var request = Protocol.TryDecode<Request>(line!);
                if (request is null)
                {
                    await WriteAsync(writer, Response.Fail("unparseable request"));
                    continue;
                }
                ClientDisplay.Observe(request);

                if (request.Verb == RequestVerb.Subscribe)
                {
                    // The snapshot rides on the subscribe reply rather than being
                    // fetched separately, and that is the whole point: a client
                    // that called status and then subscribed would miss every
                    // event in between, which at 3-4 word boundaries a second is
                    // a highlight that starts out wrong.
                    //
                    // Registering and snapshotting under the subscriber's own
                    // lock is what closes the gap. Writing the reply first and
                    // registering after — which is what this did — guaranteed
                    // the snapshot was never NEWER than the first streamed
                    // event, but left a window where an event fired between the
                    // two reached nobody at all: the subscriber did not exist
                    // yet, and the snapshot it had just been sent predated the
                    // event. Phase 6's highlight would sit one word stale until
                    // the next boundary arrived. Holding the lock makes any
                    // concurrent event queue behind the snapshot instead, so the
                    // stream is both ordered and gapless.
                    using var abort = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var subscriber = new Subscriber
                    {
                        Writer = writer,
                        Kind = request.ClientKind,
                        Pid = request.ClientPid,
                        UiFocused = request.ClientKind == Request.ClientKindUi && request.UiFocused == true,
                        Abort = abort,
                    };

                    // The snapshot goes through the queue like every event after
                    // it, so the ordering argument above still holds: anything
                    // raised concurrently queues behind it.
                    lock (subscriber.Lock)
                    {
                        _subscribers[id] = subscriber;
                        subscriber.Queue.Writer.TryWrite(Protocol.Encode(
                            new Response { Ok = true, Status = Snapshot() }));
                    }

                    // Only identified clients are logged. An anonymous subscriber
                    // is someone running `vst-ctl subscribe | jq`, and a line per
                    // debugging session is noise in the file that exists to make
                    // a silent press explainable.
                    if (subscriber.Kind is { } kind)
                    {
                        Log($"{kind} attached (pid {subscriber.Pid?.ToString() ?? "unknown"})");
                        if (kind == Request.ClientKindUi) UiAttachedChanged?.Invoke();
                    }

                    // The connection now belongs to the event stream. Park here
                    // until the client goes away, or until it is dropped for
                    // falling behind. Bounded per-line reads (#59) discard any
                    // anonymous chatter while allowing an attached UI subscriber
                    // to report window focus changes (#44/#110).
                    var pump = PumpAsync(subscriber);
                    try
                    {
                        while (!abort.Token.IsCancellationRequested)
                        {
                            var (subLine, subEof, subTooLong) = await bounded.ReadLineAsync(MaxSubscriberLineChars, abort.Token);
                            if (subEof) break;
                            if (!subTooLong && subscriber.Kind == Request.ClientKindUi && subLine is { Length: > 0 }
                                && Protocol.TryDecode<Request>(subLine) is { UiFocused: bool focused })
                            {
                                subscriber.UiFocused = focused;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    finally
                    {
                        RemoveSubscriber(id, subscriber);
                        abort.Cancel();
                        await pump;
                    }
                    break;
                }

                if (request.Verb == RequestVerb.Benchmark)
                {
                    // The only verb that answers more than once. It writes a row
                    // per configuration and then a terminal reply, so it owns the
                    // writer for the duration rather than returning a Response.
                    if (writer.BaseStream is NetworkStream)
                    {
                        using var disconnectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        using var stopMonitorCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        var monitorTask = MonitorClientDisconnectAsync(client, disconnectCts, stopMonitorCts.Token);
                        bool clientDisconnected;
                        try
                        {
                            await BenchmarkAsync(writer, request, disconnectCts.Token);
                            clientDisconnected = disconnectCts.IsCancellationRequested || IsSocketDisconnected(client);
                        }
                        finally
                        {
                            try { stopMonitorCts.Cancel(); } catch (ObjectDisposedException) { }
                            try { await monitorTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
                        }
                        if (clientDisconnected)
                            break;
                    }
                    else
                    {
                        await BenchmarkAsync(writer, request, token);
                    }
                    continue;
                }

                if (request.Verb == RequestVerb.Render)
                {
                    // The third multi-reply verb. Same contract: replies until
                    // one carries Audio.Final (or binaryAudio frames end with FinalJson),
                    // and the writer/stream belongs to it for the duration.
                    //
                    // A render comes from the Speech Dispatcher module, so the screen
                    // reader is on this voice again: the note saying otherwise goes.
                    if (SteppedAsidePath() is { } note && File.Exists(note))
                    {
                        try { File.Delete(note); Log("update: the screen reader is speaking through VibeSuperTonic again"); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                    if (request.BinaryAudio == true)
                        await writer.FlushAsync(token);
                    await RenderAsync(writer, stream, request, token);
                    if (request.BinaryAudio == true)
                        break;
                    continue;
                }

                if (request.Verb == RequestVerb.VoiceInstall)
                {
                    // The second multi-reply verb, and it follows the first's
                    // contract exactly: progress lines, then one reply without
                    // a progress field. It owns the writer for the duration.
                    await VoiceInstallAsync(writer, request, token);
                    continue;
                }

                if (request.Verb == RequestVerb.VoiceClone)
                {
                    // Stage 4B offline BlueTTS voice cloning: streams download progress
                    // when fetching reference_encoder.onnx on demand, then writes the
                    // final cloned voice reply.
                    await VoiceCloneAsync(writer, request, token);
                    continue;
                }

                if (request.Verb == RequestVerb.Shutdown)
                {
                    // Answer BEFORE tearing anything down. Cancelling first would
                    // race the listener's close against this write, and the client
                    // would see "the daemon closed the connection without
                    // replying" — a success that reads as a failure, on the one
                    // verb whose whole job is to end the process.
                    await WriteAsync(writer, Response.Success());
                    Log("shutdown requested");
                    RequestShutdown();
                    break;
                }

                if (request.Verb == RequestVerb.ShortcutsConfigure)
                {
                    var reply = ShortcutsConfigureHandler is { } handler
                        ? await handler(request.Text)
                        : Response.Fail("global shortcuts integration is not active on this daemon");
                    await WriteAsync(writer, reply);
                    continue;
                }

                if (request.Verb == RequestVerb.UpdateCheck)
                {
                    var reply = await UpdateCheckAsync(request, token);
                    await WriteAsync(writer, reply);
                    continue;
                }

                if (request.Verb == RequestVerb.UpdateApply)
                {
                    await UpdateApplyAsync(writer, request, token);
                    continue;
                }

                await WriteAsync(writer, Handle(request));
            }
        }
        catch (IOException) { /* client vanished mid-write */ }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex) { Log($"connection error: {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            RemoveSubscriber(id);
        }
    }

    private bool RemoveSubscriber(Guid id, Subscriber? expected = null, string? droppedReason = null)
    {
        Subscriber? gone;
        if (expected is not null)
        {
            if (!_subscribers.TryRemove(new KeyValuePair<Guid, Subscriber>(id, expected)))
                return false;
            gone = expected;
        }
        else if (!_subscribers.TryRemove(id, out gone))
        {
            return false;
        }

        if (gone.Kind is { } kind)
        {
            Log(droppedReason is null
                ? $"{kind} detached (pid {gone.Pid?.ToString() ?? "unknown"})"
                : $"{kind} dropped: {droppedReason}");
            if (kind == Request.ClientKindUi) UiAttachedChanged?.Invoke();
        }

        return true;
    }

    /// <summary>
    /// Capture the selection in the session the latest client reported, not the
    /// one this daemon started in. A press's own <c>$DISPLAY</c> wins; the tray's
    /// requests carry none (TrayIcon.Invoke, review item 22) and take the latest
    /// report. On X11 the cookie file
    /// follows too; see <see cref="NativeXAuthority"/>.
    /// </summary>
    private SelectionResult CaptureSelection(Request request)
    {
        var session = ClientDisplay.ForWindow(File.Exists);
        string? display = !string.IsNullOrWhiteSpace(request.Display)
            ? request.Display
            : session.GetValueOrDefault("DISPLAY");
        if (_selection is X11SelectionSource && NativeXAuthority.Apply(session) is { } changed) Log(changed);

        // `read --clipboard` (review item 95): the clipboard, asked for by name,
        // never PRIMARY and never AutoCopy's Ctrl+C. A source that cannot read
        // it says so rather than reading the selection instead, which would be
        // the wrong text spoken with no word about it.
        if (request.Clipboard == true)
            return _selection is IClipboardCapture clipboard
                ? clipboard.CaptureClipboard(display)
                : SelectionResult.None("this desktop's selection reader cannot read the clipboard.");

        // The Wayland source is told what is playing, so a press on that text,
        // which ReadSelection turns into a stop, never has AutoCopy press Ctrl+C
        // first (review item 8). Null when idle: there is nothing to stop.
        if (_selection is WaylandSelectionSource wayland)
            return wayland.Capture(display, () =>
            {
                if (_session.State != SpeechState.Idle) return _session.CurrentText;
                lock (_gateLock) return _loadingSlot is not null ? _loadingText : null;
            });
        return _selection.Capture(display);
    }

    /// <summary>
    /// Inside a snap only: look for an update snapd is holding back, and report
    /// each new one once. Never acts on it; see <see cref="SnapUpdateWatch"/>.
    /// Runs on the serving token, so it ends with the accept loop.
    /// </summary>
    private async Task WatchForUpdateAsync(CancellationToken token)
    {
        // Validated, not just "$SNAP is set": a tarball daemon started from a
        // snap's terminal inherits $SNAP and must not act on it.
        if (SnapPeer.Current is null) return;
        string? snap = Environment.GetEnvironmentVariable("SNAP");
        string? instance = Environment.GetEnvironmentVariable("SNAP_INSTANCE_NAME");
        string? own = SnapUpdateWatch.OwnRevision(snap);
        if (own is null || instance is null) return;
        ClearStaleUpdateMarker(own);

        try
        {
            // Once at start as well: a daemon started while an update already
            // waits should say so on the first look, not five minutes later.
            do
            {
                int? pending = SnapUpdateWatch.Pending(instance, own, SnapUpdateWatch.CurrentRevision(snap), File.Exists);
                if (pending is { } rev && rev != _pendingRevision)
                {
                    _pendingRevision = rev;
                    Log($"update: revision {rev} is waiting to replace revision {own}; asking the user");
                    UpdatePending?.Invoke(rev);
                }
            }
            while (await WaitAsync(SnapUpdateWatch.Interval, token));
        }
        catch (OperationCanceledException) { /* shutting down anyway */ }
        catch (Exception ex) { Log($"update watch stopped: {ex.GetType().Name}: {ex.Message}"); }

        static async Task<bool> WaitAsync(TimeSpan delay, CancellationToken token)
        {
            await Task.Delay(delay, token);
            return true;
        }
    }

    /// <summary>
    /// The user chose to update now. Close everything of ours that holds the
    /// update back, and snapd applies it once the last one is gone: the window
    /// (told through its event stream), the Speech Dispatcher module (through
    /// the marker file it watches), and this daemon.
    /// </summary>
    public void ApplyUpdate()
    {
        string? own = SnapUpdateWatch.OwnRevision(Environment.GetEnvironmentVariable("SNAP"));
        string? common = Environment.GetEnvironmentVariable("SNAP_USER_COMMON");
        if (SnapPeer.Current is null || own is null || string.IsNullOrEmpty(common)) return;

        try { File.WriteAllText(Path.Combine(common, SnapUpdateMarker.FileName), own); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"update: could not tell the Speech Dispatcher module to step aside: {ex.Message}");
        }

        Log($"update: the user chose to update now; closing revision {own}");
        Interlocked.Increment(ref _utteranceEpoch);
        lock (_gateLock) ClearLoadingLocked();
        _session.Stop();
        OnSessionEvent(new SessionEvent { Kind = SessionEventKind.UpdateStarting });
        // A moment for the event to reach the window before the socket closes.
        _ = Task.Delay(TimeSpan.FromSeconds(1)).ContinueWith(_ => RequestShutdown(), TaskScheduler.Default);
    }

    private async Task WatchForGitHubUpdateAsync(CancellationToken token)
    {
        if (UpdateService is not { } svc) return;
        Action<UpdateCheckResult> onAvailable = res =>
        {
            GitHubUpdateAvailable?.Invoke(res);
            if (!string.IsNullOrWhiteSpace(res.LatestVersion))
            {
                OnSessionEvent(new SessionEvent
                {
                    Kind = SessionEventKind.UpdateAvailable,
                    Message = res.LatestVersion,
                });
            }
        };

        svc.UpdateAvailable += onAvailable;
        try { await svc.WatchLoopAsync(token).ConfigureAwait(false); }
        finally { svc.UpdateAvailable -= onAvailable; }
    }

    private async Task<Response> UpdateCheckAsync(Request request, CancellationToken token)
    {
        RefreshConfig(force: false);
        if (UpdateService is not { } svc)
            return Response.Fail("update service is not active on this daemon");

        if (string.Equals(request.Text, "cached", StringComparison.OrdinalIgnoreCase))
        {
            var cached = svc.CachedSnapshot();
            if (cached is not null)
                return new Response { Ok = true, Update = cached };
            return new Response
            {
                Ok = true,
                Update = new UpdateCheckResult(
                    Ok: true,
                    CurrentVersion: _options.Version,
                    InstallKind: svc.Kind,
                    ManagedExternally: svc.Kind is InstallKind.LinuxSnap or InstallKind.LinuxFlatpak,
                    CanSelfUpdate: svc.Kind == InstallKind.LinuxAppImage,
                    UpdateAvailable: false,
                    Skipped: false,
                    FromCache: true,
                    StatusMessage: "Not checked yet."),
            };
        }

        var result = await svc.CheckAsync(request.Force == true, token).ConfigureAwait(false);
        return new Response
        {
            Ok = result.Ok,
            Error = result.Ok ? null : result.Error,
            Update = result,
        };
    }

    private async Task UpdateApplyAsync(StreamWriter writer, Request request, CancellationToken token)
    {
        Interlocked.Increment(ref _utteranceEpoch);
        lock (_gateLock) ClearLoadingLocked();
        RefreshConfig(force: false);
        if (UpdateService is not { } svc)
        {
            await WriteAsync(writer, Response.Fail("update service is not active on this daemon"));
            return;
        }

        var gate = new object();
        var progress = new InlineProgress<UpdateProgress>(p =>
            WriteLocked(writer, gate, new Response { Ok = true, UpdateProgress = p }));

        var result = await svc.ApplyAppImageUpdateAsync(progress, request.Force == true, token).ConfigureAwait(false);
        WriteLocked(writer, gate, new Response
        {
            Ok = result.Ok,
            Error = result.Ok ? null : result.Error,
            Update = result,
            Notice = result.StatusMessage,
        });
    }

    /// <summary>Schedule clean shutdown and detached relaunch of the updated AppImage daemon.</summary>
    public void ScheduleAppImageRestart(string appImagePath)
    {
        PendingRestartAppImage = appImagePath;
        Interlocked.Increment(ref _utteranceEpoch);
        lock (_gateLock) ClearLoadingLocked();
        _session.Stop();
        OnSessionEvent(new SessionEvent { Kind = SessionEventKind.UpdateStarting });
        _ = Task.Delay(TimeSpan.FromMilliseconds(600))
            .ContinueWith(_ => RequestShutdown(), TaskScheduler.Default);
    }

    /// <summary>Apply a pending GitHub AppImage update from the tray menu or desktop notification.</summary>
    public void ApplyGitHubUpdate()
    {
        if (UpdateService is not { } svc) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var res = await svc.ApplyAppImageUpdateAsync(progress: null, force: false, CancellationToken.None)
                    .ConfigureAwait(false);
                if (!res.Ok)
                    Log($"update: apply failed: {res.Error}");
            }
            catch (Exception ex)
            {
                Log($"update: apply failed: {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    /// <summary>A marker naming another revision was for a module that is gone by now.</summary>
    private static void ClearStaleUpdateMarker(string own)
    {
        string? common = Environment.GetEnvironmentVariable("SNAP_USER_COMMON");
        if (string.IsNullOrEmpty(common)) return;
        string path = Path.Combine(common, SnapUpdateMarker.FileName);
        try
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() != own) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* harmless */ }
    }

    private static async Task WriteAsync(StreamWriter writer, Response response) =>
        await writer.WriteLineAsync(Protocol.Encode(response));

    // ---------------------------------------------------------------- dispatch

    private Response Handle(Request request)
    {
        switch (request.Verb)
        {
            case RequestVerb.Toggle:
                return Toggle(request);

            case RequestVerb.Speak:
                if (string.IsNullOrWhiteSpace(request.Text))
                    return Response.Fail("speak needs text");
                return StartSpeaking(request.Text, request);

            case RequestVerb.Read:
                return ReadSelection(request);

            case RequestVerb.Seek:
                return Seek(request);

            case RequestVerb.Stop:
                Interlocked.Increment(ref _utteranceEpoch);
                lock (_gateLock)
                {
                    ClearLoadingLocked();
                    _gate.NoteState(SpeechState.Stopping);
                }
                _session.Stop();
                return Response.Success();

            case RequestVerb.Pause:
            {
                bool shouldCue = _session.State != SpeechState.Idle && !_session.IsPaused;
                _session.Pause();
                if (shouldCue) PlayEarcon(EarconKind.Pause);
                return Response.Success();
            }

            case RequestVerb.Resume:
            {
                bool shouldCue = _session.State != SpeechState.Idle && _session.IsPaused;
                _session.Resume();
                if (shouldCue) PlayEarcon(EarconKind.Resume);
                return Response.Success();
            }

            case RequestVerb.PauseToggle:
                return PauseToggle();

            case RequestVerb.Rate:
                return StepRate(request);

            case RequestVerb.Status:
                return new Response { Ok = true, Status = Snapshot() };

            case RequestVerb.Reload:
                return new Response
                {
                    Ok = true,
                    Notice = RefreshConfig(force: true),
                };

            case RequestVerb.Config:
                RefreshConfig(force: false);
                return new Response { Ok = true, Config = ConfigSnapshot() };

            case RequestVerb.Diagnostics:
                return new Response
                {
                    Ok = true,
                    Diagnostics = DiagnosticsSnapshot(
                        includeSnippet: request.Text == Protocol.DiagnosticsSnippet),
                };

            case RequestVerb.Shortcuts:
                if (ShortcutsStatus is { } shortcutsStatus)
                    return new Response { Ok = true, Shortcuts = shortcutsStatus() };
                return Response.Fail("global shortcuts integration is not active on this daemon");

            case RequestVerb.ShortcutsConfigure:
                return ShortcutsConfigureHandler is { } configureHandler
                    ? configureHandler(request.Text).GetAwaiter().GetResult()
                    : Response.Fail("global shortcuts integration is not active on this daemon");

            case RequestVerb.Voices:
                return Voices();

            case RequestVerb.VoiceRemove:
                return VoiceRemove(request);

            case RequestVerb.Hygiene:
                RefreshConfig(force: false);
                if (UpdateService is not { } hygieneSvc)
                    return Response.Fail("hygiene service is not active on this daemon");
                return new Response { Ok = true, Hygiene = hygieneSvc.RunHygiene(request.DryRun == true) };

            case RequestVerb.UpdateCheck:
                return Response.Fail("update check is asynchronous and must be sent over a connection");

            case RequestVerb.UpdateApply:
                return Response.Fail("update apply streams progress and must be sent over a connection");

            case RequestVerb.Render:
                return Response.Fail("render streams audio and must be sent over a connection");

            case RequestVerb.VoiceInstall:
                // Handled in the connection loop, which owns the writer for the
                // duration. Same shape as Shutdown below: reaching here means a
                // direct call, and answering honestly beats "unsupported verb"
                // about a verb that exists.
                return Response.Fail("voice install streams progress and must be sent over a connection");

            case RequestVerb.VoiceClone:
                return Response.Fail("voice clone streams progress and must be sent over a connection");

            case RequestVerb.Shutdown:
                // Handled in the connection loop, which owns the ordering between
                // the reply and the teardown. Reaching here means someone called
                // Handle directly, and answering honestly beats falling through
                // to "unsupported verb" — which would be a lie about a verb that
                // exists.
                RequestShutdown();
                return Response.Success();

            default:
                return Response.Fail($"unsupported verb {request.Verb}");
        }
    }

    /// <summary>
    /// Everything a client needs to render the current moment without having
    /// watched the whole utterance.
    /// </summary>
    /// <summary>
    /// argv beats the file, and a per-request value beats both. An explicit ask
    /// is always more specific than a stored preference — while the file
    /// winning by default is what makes a portable folder resume with the voice
    /// it was last used with.
    /// </summary>
    /// <summary>
    /// The voice the next press would use, as configured — possibly
    /// engine-qualified. <c>ConfiguredVoice</c> resolves the two settings keys;
    /// a --voice override on the command line still wins over both.
    /// </summary>
    private static string? NonBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private string EffectiveVoice
    {
        get { lock (_configGate) return NonBlank(_options.VoiceOverride) ?? _config.ConfiguredVoice; }
    }

    private string EffectiveLanguage
    {
        get { lock (_configGate) return NonBlank(_options.LanguageOverride) ?? _config.Settings.Language; }
    }

    /// <summary>
    /// Two notices, or whichever of them exists. The capture path already has
    /// something to say often enough that dropping one for the other would hide
    /// whichever came second.
    /// </summary>
    private static string? Combine(string? first, string? second) =>
        first is null ? second
        : second is null ? first
        : $"{first} {second}";

    /// <summary>
    /// Everything one utterance needs, and the moment the engine may change.
    ///
    /// <para><b>Three things happen here and their order is load-bearing.</b>
    /// The engine is selected from the voice, then the sink is re-tuned to
    /// whatever that engine renders at, and only then are the session's DSP
    /// options set. All three are between utterances by construction — the
    /// session is idle at every call site — for the reason the audio-device
    /// reconnect and the provider switch already document, plus one that is
    /// specific to this layer: the engines do not share a sample rate, so a
    /// change inside an utterance would play the remainder at the wrong speed
    /// as well as putting every boundary permanently wrong.</para>
    ///
    /// <para>The stretch factor is per UTTERANCE rather than per reload now,
    /// because it depends on which engine speaks: Supertonic splits the
    /// requested rate with the DSP stage, and Piper gives all of it to
    /// <c>length_scale</c> until the model saturates just under 2x.</para>
    /// </summary>
    /// <param name="interrupting">
    /// True for the verbs that replace whatever is playing — <c>read</c> and
    /// <c>seek</c>. An engine change needs an idle session, and on those paths
    /// the session is about to be stopped anyway, so it is stopped HERE rather
    /// than refused: without this, pressing the read key while a Supertonic
    /// utterance plays would refuse to switch to a Piper voice, which is the
    /// single most ordinary thing a user can do with two engines installed.
    /// </param>
    /// <returns>The options to speak with, or null when <paramref name="refusal"/> says why not.</returns>
    private sealed record PreparedUtterance(
        long Epoch,
        string Text,
        bool StopFirst,
        int StartOffset,
        bool StartPaused,
        ToggleAction? SuccessAction,
        string? Notice,
        string? RequestedVoice,
        string? RequestedLanguage,
        double RateScale,
        HostConfig.UtterancePlan Plan,
        SpeechSessionOptions BaseSessionOptions,
        string EffectiveVoice,
        bool MultiRun,
        IReadOnlyList<HostConfig.ResolvedScriptRun>? InitialRuns);

    private PreparedUtterance? ResolveUtterancePlanLocked(
        long epoch,
        string fullText,
        string planSlice,
        string? voice,
        string? language,
        bool stopFirst,
        int startOffset,
        bool startPaused,
        ToggleAction? successAction,
        string? notice,
        out Response? refusal)
    {
        int rateSteps;
        lock (_gateLock) rateSteps = _rateSteps;
        string? requestedVoice = NonBlank(voice) ?? NonBlank(_options.VoiceOverride);
        string? requestedLanguage = NonBlank(language) ?? NonBlank(_options.LanguageOverride);
        double rateScale = rateSteps == 0 ? 1.0 : Protocol.RateScale(rateSteps);

        HostConfig.UtterancePlan plan;
        SpeechSessionOptions baseSessionOptions;
        string effectiveVoice;
        string? routeNotice = null;
        bool multiRun = false;
        IReadOnlyList<HostConfig.ResolvedScriptRun>? initialRuns = null;

        bool hasSupertonicOnnx = Directory.Exists(Path.Combine(_config.ModelsRoot, "onnx"));
        bool missingModels = false;

        lock (_configGate)
        {
            if (_config.Settings.AutoDetectLanguage
                && requestedLanguage is null
                && !string.IsNullOrEmpty(planSlice))
            {
                initialRuns = _config.ResolveScriptRuns(
                    planSlice, requestedVoice, requestedLanguage, rateScale, out routeNotice);
                if (!hasSupertonicOnnx)
                {
                    foreach (var r in initialRuns)
                    {
                        var rEngine = _config.ResolveEngine(r.Voice);
                        if (rEngine == VoiceEngine.Supertonic || !_config.IsVoiceInstalled(r.Voice))
                        {
                            missingModels = true;
                            break;
                        }
                    }
                }
                var first = initialRuns[0];
                plan = first.Plan;
                effectiveVoice = first.Voice;
                baseSessionOptions = _config.SessionOptionsFor(effectiveVoice);
                multiRun = true;
            }
            else
            {
                plan = _config.Utterance(requestedVoice, requestedLanguage, rateScale);
                baseSessionOptions = _config.SessionOptionsFor(requestedVoice);
                effectiveVoice = requestedVoice ?? _config.ConfiguredVoice;
                if (!hasSupertonicOnnx)
                {
                    var effEngine = _config.ResolveEngine(effectiveVoice);
                    if (effEngine == VoiceEngine.Supertonic || !_config.IsVoiceInstalled(effectiveVoice))
                        missingModels = true;
                }
            }
        }

        string? combinedNotice = Combine(notice, Combine(routeNotice, plan.Note));
        if (missingModels)
        {
            refusal = Refuse(
                $"no models under {_config.ModelsRoot}. Open VibeSuperTonic and " +
                "install a voice or download the model set.");
            return null;
        }

        refusal = null;
        return new PreparedUtterance(
            Epoch: epoch,
            Text: fullText,
            StopFirst: stopFirst,
            StartOffset: startOffset,
            StartPaused: startPaused,
            SuccessAction: successAction,
            Notice: combinedNotice,
            RequestedVoice: requestedVoice,
            RequestedLanguage: requestedLanguage,
            RateScale: rateScale,
            Plan: plan,
            BaseSessionOptions: baseSessionOptions,
            EffectiveVoice: effectiveVoice,
            MultiRun: multiRun,
            InitialRuns: initialRuns);
    }

    private SpeechSessionOptions BuildSessionOptions(PreparedUtterance prep)
    {
        Func<string, IReadOnlyList<SpeechUtteranceRun>>? planRuns = null;
        if (prep.MultiRun)
        {
            bool useKnownRates = _engines is not null;
            string? requestedVoice = prep.RequestedVoice;
            string? requestedLanguage = prep.RequestedLanguage;
            double rateScale = prep.RateScale;
            planRuns = activeSlice =>
            {
                IReadOnlyList<HostConfig.ResolvedScriptRun> resolved;
                lock (_configGate)
                {
                    resolved = _config.ResolveScriptRuns(
                        activeSlice, requestedVoice, requestedLanguage, rateScale, out _);
                }

                var list = new List<SpeechUtteranceRun>(resolved.Count);
                foreach (var r in resolved)
                {
                    list.Add(new SpeechUtteranceRun(
                        Start: r.Start,
                        Length: r.Length,
                        Synthesis: r.Plan.Synthesis,
                        Language: r.Language,
                        StretchFactor: r.Plan.StretchFactor,
                        PitchSemitones: Math.Clamp(r.ScopedSettings.PitchSemitones, PitchShift.MinSemitones, PitchShift.MaxSemitones),
                        VolumeScale: SpeechRate.VolumeScale(r.ScopedSettings.VolumeTrimDb),
                        InterChunkSilenceMs: Math.Clamp(r.ScopedSettings.InterChunkSilenceMs, 0, HostConfig.MaxInterChunkSilenceMs),
                        TrimChunkEdges: r.ScopedSettings.TrimChunkEdges,
                        TrimLeadingSilence: r.ScopedSettings.TrimLeadingSilence ?? false,
                        SampleRate: useKnownRates ? r.KnownSampleRate : 0));
                }
                return list;
            };
        }

        return prep.BaseSessionOptions with
        {
            StretchFactor = prep.Plan.StretchFactor,
            Language = prep.RequestedLanguage ?? prep.BaseSessionOptions.Language,
            PlanRuns = planRuns,
        };
    }

    /// <summary>
    /// Pick up an edited settings.json / pronunciations.json and hand the result
    /// to the session. Never invokes <see cref="ConfigReloaded"/> while holding
    /// <c>_utteranceGate</c>.
    /// </summary>
    private string? RefreshConfig(bool force)
    {
        bool reloaded;
        string? note;
        lock (_utteranceGate)
            note = RefreshConfigLocked(force, out reloaded);
        if (reloaded)
            ConfigReloaded?.Invoke();
        return note;
    }

    /// <summary>Caller holds <c>_utteranceGate</c>; caller fires <see cref="ConfigReloaded"/> after releasing it.</summary>
    private string? RefreshConfigLocked(bool force, out bool reloaded)
    {
        reloaded = false;
        SpeechSessionOptions? updated = null;
        IReadOnlyList<string> notes;
        lock (_configGate)
        {
            if (_config.Reload(force))
            {
                updated = _config.SessionOptions;
                reloaded = true;
            }
            notes = _config.Notes;
        }
        if (updated is not null)
            _session.Options = updated;
        return notes.Count > 0 ? string.Join(" ", notes) : null;
    }

    private ConfigPayload ConfigSnapshot()
    {
        IReadOnlyList<string> configNotes;
        bool writable;
        int ruleCount;
        bool pronEnabled;
        string effectiveVoice;
        string effectiveLanguage;
        int totalStep;
        int maxChunkChars;
        int minChunkChars;
        int interChunkSilenceMs;
        string activeEngine;
        string activePrecision;
        string benchmarkVoice;
        int benchmarkTotalStep;

        lock (_configGate)
        {
            configNotes = _config.Notes;
            writable = _config.Writable;
            ruleCount = _config.Pronunciations.Rules.Count;
            pronEnabled = _config.Pronunciations.Enabled;
            effectiveVoice = EffectiveVoice;
            effectiveLanguage = EffectiveLanguage;
            totalStep = _config.TotalStepFor(effectiveVoice);
            maxChunkChars = _config.Settings.MaxChunkChars;
            minChunkChars = _config.Settings.MinChunkChars;
            interChunkSilenceMs = _config.Settings.InterChunkSilenceMs;
            activeEngine = _config.Utterance(NonBlank(_options.VoiceOverride), NonBlank(_options.LanguageOverride)).Engine;
            activePrecision = _config.PrecisionFor(effectiveVoice);
            benchmarkVoice = _config.BenchmarkVoiceFor(effectiveVoice);
            benchmarkTotalStep = _config.TotalStepFor(benchmarkVoice);
        }

        // The store's reason belongs with the other non-fatal explanations
        // rather than in the field itself: FirstRunView writes 383 MB to this
        // path, and a client that has to strip a parenthesis off it before
        // calling Path.Combine is a client that will one day forget.
        var notes = LinuxDataPaths.IsAppImage
            ? configNotes
                .Append($"running from {LinuxDataPaths.AppImageFile} — models and data are in " +
                        $"{LinuxDataPaths.StoreRoot} ({LinuxDataPaths.Store.Reason}), " +
                        "not beside the program, because an AppImage is read-only.")
                .ToList()
            : LinuxDataPaths.Sandbox is { } sandbox
                ? configNotes
                    .Append($"running as a {(sandbox.Kind == LinuxDataPaths.SandboxKind.Snap ? "snap" : "Flatpak")} " +
                            $"({sandbox.Id}) — models and data are in {LinuxDataPaths.StoreRoot} " +
                            $"({LinuxDataPaths.Store.Reason}), not beside the program, because the " +
                            "program's own directory is read-only.")
                    // The sandbox cannot bind the hotkeys or register with Speech
                    // Dispatcher, so the window is where the user learns the command.
                    .Append("hotkeys and the screen reader module are set up once, from a terminal: " +
                            $"{LinuxDataPaths.SetupCommand(sandbox, "bind")} and " +
                            $"{LinuxDataPaths.SetupCommand(sandbox, "speechd-install")}")
                    .ToList()
                : configNotes;

        var fallbackExec = new ExecutionDecision(CpuBudget.Auto, ExecutionProviders.Cpu, "not recorded", FromProfile: false);
        var exec = ExecutionFor(activeEngine, activePrecision) ?? fallbackExec;
        HostConfig.BenchmarkTarget? activeTarget;
        lock (_configGate)
        {
            activeTarget = _engines is not null
                ? _config.ResolveBenchmarkTarget(NonBlank(_options.VoiceOverride), NonBlank(_options.LanguageOverride))
                : null;
        }

        string benchmarkPath = LinuxDataPaths.BenchmarkFile(_config.DataDir);
        var rawBenchmark = BenchmarkStore.Load(benchmarkPath);
        BenchmarkMachine? machineNow;
        BenchmarkProfile? storedProfile;
        ExecutionDecision snapshotExec;
        if (activeTarget is not null)
        {
            string targetEngineKey = EngineCapabilities.KeyFor(activeTarget.Engine);
            snapshotExec = ExecutionFor(targetEngineKey, activeTarget.Precision) ?? exec;
            machineNow = MachineFacts.Current(
                _config.ModelsRoot, activeTarget.TotalStep, activeTarget.VoiceId, activeTarget.Language,
                engine: targetEngineKey,
                precision: activeTarget.Precision);
            storedProfile = BenchmarkStore.SelectFor(rawBenchmark, machineNow);
        }
        else
        {
            snapshotExec = exec;
            machineNow = null;
            storedProfile = null;
        }

        if (storedProfile is null && rawBenchmark is { Machine: not null })
        {
            string otherEngine = rawBenchmark.Machine.Engine;
            if (!string.IsNullOrWhiteSpace(otherEngine)
                && !string.Equals(otherEngine, activeEngine, StringComparison.Ordinal))
            {
                string displayName = EngineCapabilities.ForOrNull(activeEngine)?.DisplayName ?? activeEngine;
                notes = notes.Append(
                    $"the stored benchmark was measured on {otherEngine} and this daemon is speaking through {activeEngine}. " +
                    $"Run a measurement to tune {displayName} directly; " +
                    $"until then it uses {exec.Describe()}.")
                    .ToList();
            }
        }

        // Recompute BenchmarkStale live so the install banner disappears immediately
        // after the user re-measures (instead of holding a stale startup snapshot).
        var liveInstallCheck = _installCheck is null
            ? null
            : _installCheck with
            {
                BenchmarkStale = storedProfile is not null && machineNow is not null
                    ? storedProfile.StalenessAgainst(machineNow)
                    : Array.Empty<string>(),
            };

        if (LinuxDataPaths.PortableHome is { } portable)
            notes = notes.Append(
                $"a portable home is in use ({portable}), so $HOME points inside it. " +
                "Binding writes the desktop's shortcut configuration to your real home; " +
                "the rest of this install stays self-contained.")
                .ToList();

        return new ConfigPayload(
        LinuxDataPaths.BaseDir,
        _config.DataDir,
        _config.ModelsRoot,
        writable,
        File.Exists(_config.SettingsPath),
        File.Exists(_config.PronunciationsPath),
        ruleCount,
        pronEnabled,
        effectiveVoice,
        effectiveLanguage,
        // The steps the EFFECTIVE VOICE runs at, not the file's top level: a
        // Status tab that reports a number no utterance uses is worse than one
        // that reports nothing.
        totalStep,
        maxChunkChars,
        minChunkChars,
        interChunkSilenceMs,
        notes,
        exec.Provider,
        exec.Threads,
        exec.Reason,
        machineNow is not null ? BenchmarkSnapshot(storedProfile, snapshotExec, machineNow) : null,
        LinuxDataPaths.StoreRoot,
        liveInstallCheck,
        File.Exists(SteppedAsidePath() ?? ""));
    }

    /// <summary>The module's "I stepped aside" note, or null outside a snap. See <see cref="SnapUpdateMarker"/>.</summary>
    private static string? SteppedAsidePath() =>
        SnapPeer.Current is null
            ? null
            : SnapUpdateMarker.PathIn(Environment.GetEnvironmentVariable("SNAP_USER_COMMON")) is { } marker
                ? Path.Combine(Path.GetDirectoryName(marker)!, SnapUpdateMarker.SteppedAsideFileName)
                : null;

    /// <summary>
    /// The stored profile as reported, re-tested against the machine as it is
    /// now rather than as it was at startup.
    /// </summary>
    private static BenchmarkSummary? BenchmarkSnapshot(
        BenchmarkProfile? stored, ExecutionDecision exec, BenchmarkMachine now)
    {
        if (stored is null) return null;

        var staleness = stored.StalenessAgainst(now);

        bool inForce = staleness.Count == 0
                       && stored.Threads == exec.Threads
                       && string.Equals(stored.Provider, exec.Provider, StringComparison.Ordinal);

        var reasons = staleness.Count > 0
            ? staleness
            : inForce
                ? Array.Empty<string>()
                : new[] { "valid, but overridden by current settings/power state or pending the next utterance" };

        return new BenchmarkSummary(
            stored.MeasuredUtc, stored.Threads, stored.Provider, inForce, reasons);
    }

    // --------------------------------------------------------------- benchmark

    /// <summary>
    /// Sweep this machine and record the answer, reporting a row at a time.
    ///
    /// <para><b>Why the daemon runs it and not the client.</b> Sweeping means
    /// building ONNX sessions, and <c>vst-ctl</c> is NativeAOT precisely so that
    /// it carries nothing — putting ORT in it would trade 6 ms of process start
    /// for ~100 ms on every hotkey press. The daemon is the process that already
    /// has the model, so it is the one that can measure.</para>
    ///
    /// <para><b>What it costs while it runs.</b> One extra session at a time,
    /// built and disposed per row, alongside whatever the daemon already holds.
    /// Peak is therefore two sessions, not eight.</para>
    /// </summary>
    private async Task BenchmarkAsync(StreamWriter writer, Request request, CancellationToken token)
    {
        if (_engines is null)
        {
            await WriteAsync(writer, Response.Fail("this daemon was built without a benchmark backend"));
            return;
        }

        // Interlocked rather than a lock: the refusal has to be immediate and
        // must never queue behind the sweep it is refusing to duplicate.
        if (Interlocked.CompareExchange(ref _benchmarking, 1, 0) != 0)
        {
            await WriteAsync(writer, Response.Fail("a benchmark is already running"));
            return;
        }

        bool streamSteps = request.StreamSteps == true;
        string? canonicalVoiceId = null;
        string? targetEngineKey = null;
        string? targetPrecision = null;
        string statePath = MeasurementStateFilePath();
        bool startedSweep = false;
        bool completedSweep = false;
        var writeLock = new object();

        void WriteStep(BenchmarkStepEvent step)
        {
            if (!streamSteps) return;
            lock (writeLock)
            {
                try
                {
                    writer.WriteLine(Protocol.Encode(new Response { Ok = true, BenchmarkStep = step }));
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        }

        try
        {
            RefreshConfig(force: false);

            string? requestedVoice = NonBlank(request.Voice) ?? NonBlank(_options.VoiceOverride);
            string? requestedLang = NonBlank(request.Language) ?? NonBlank(_options.LanguageOverride);
            HostConfig.BenchmarkTarget? target;
            bool hasAnyEngine;
            lock (_configGate)
            {
                hasAnyEngine = _config.HasAnyInstalledEngine();
                target = _config.ResolveBenchmarkTarget(requestedVoice, requestedLang);
            }

            if (target is null)
            {
                string refusal = !hasAnyEngine
                    ? $"no models under {_config.ModelsRoot} — nothing to measure. Download a voice or model set first."
                    : !string.IsNullOrWhiteSpace(request.Voice)
                        ? $"voice '{request.Voice}' is not installed — install it first or omit --voice to measure the active engine."
                        : $"no installed voice found under {_config.ModelsRoot} to measure.";
                await WriteAsync(writer, Response.Fail(refusal));
                return;
            }

            if (_engines is null || !_engines.SupportsBenchmark(target.Engine))
            {
                string displayName = EngineCapabilities.ForOrNull(target.Engine)?.DisplayName ?? target.Engine.ToString();
                await WriteAsync(writer, Response.Fail(
                    $"this daemon was built without a benchmark backend for {displayName}"));
                return;
            }
            var parsedTargetVoice = VoiceId.Parse(target.VoiceId);
            Func<int, string, ISynthesizer> factory = (threads, prov) =>
                _engines.CreateForBenchmark(parsedTargetVoice, target.Precision, threads, prov);

            // Speaking is the most obvious form of "this machine is busy", and it
            // is also the one case where the load is ours: the sweep would both
            // measure the utterance and stutter it.
            if (_session.State != SpeechState.Idle)
            {
                await WriteAsync(writer, Response.Fail(
                    "the daemon is speaking — stop it first, or the sweep measures the utterance"));
                return;
            }

            canonicalVoiceId = MeasurementStateStore.NormalizeVoiceId(target.VoiceId);
            targetEngineKey = EngineCapabilities.KeyFor(target.Engine);
            targetPrecision = target.Precision;
            Volatile.Write(ref _activeBenchmarkVoice, canonicalVoiceId);

            // Drain any active Piper rate-curve calibration before measuring load or sweeping,
            // so ~47s CPU ONNX calibration does not trip the 15% Load Guard or skew timings.
            if (_engines.TryGetProvider(VoiceEngine.Piper, out var piperProv)
                && piperProv is PiperEngineProvider piperEngine
                && piperEngine.Calibration.HasActiveCalibration())
            {
                WriteStep(new BenchmarkStepEvent(
                    VoiceId: canonicalVoiceId,
                    Engine: targetEngineKey,
                    Stage: "calibrating",
                    StepIndex: 0,
                    StepTotal: 0,
                    StepLabel: "Waiting for Piper rate calibration",
                    Provider: ExecutionProviders.Cpu));
                await piperEngine.Calibration.WaitForActiveAsync(cancellationToken: token).ConfigureAwait(false);
            }

            var notes = new List<string>();
            bool force = request.Force ?? false;

            WriteStep(new BenchmarkStepEvent(
                VoiceId: canonicalVoiceId,
                Engine: targetEngineKey,
                Stage: "checking_load",
                StepIndex: 0,
                StepTotal: 0,
                StepLabel: "Checking machine CPU load",
                Provider: ExecutionProviders.Cpu));

            double load = await MachineFacts.IdleCpuPercentAsync(cancellationToken: token);
            if (load >= LoadGuardPercent && !force)
            {
                await WriteAsync(writer, Response.Fail(
                    $"this machine is {load:F0}% busy — a sweep run now measures whatever else is " +
                    "running, and would be recorded with a timestamp as if it were sound. " +
                    "Wait, or pass --force."));
                return;
            }

            if (load >= LoadGuardPercent)
                notes.Add($"measured with the machine {load:F0}% busy (--force): treat the table as indicative.");
            else if (load < 0)
                notes.Add("could not read /proc/stat, so the machine's load before the sweep is unknown.");

            startedSweep = true;
            Volatile.Write(ref _benchmarkSweepActive, 1);
            MeasurementStateStore.TryMarkInProgress(statePath, canonicalVoiceId, targetEngineKey, targetPrecision, out _);

            var machine = MachineFacts.Current(
                _config.ModelsRoot, target.TotalStep,
                target.VoiceId, target.Language, Math.Max(load, 0),
                engine: targetEngineKey,
                precision: target.Precision);
            IReadOnlyList<string> eligibleGpuProviders = (_sweepableGpuProviders?.Invoke(target.Engine) ?? [])
                .Where(p => EngineExecutionPolicy.IsGpuEligible(target.Engine, target.Precision, p))
                .ToList();

            Log($"benchmark: sweeping {targetEngineKey} ({target.VoiceId}, {target.Precision}) — " +
                $"{BenchmarkSweep.Candidates(machine.LogicalProcessors).Count} CPU + {eligibleGpuProviders.Count} GPU " +
                $"configurations on {machine.LogicalProcessors} logical processors");

            // Off the connection's thread: the sweep is tens of seconds of
            // blocking native work, and holding an async continuation on it would
            // occupy a thread-pool thread for the duration.
            var profile = await Task.Run(() => BenchmarkSweep.Run(
                machine,
                factory,
                target.Options,
                candidates: null,
                gpuProviders: eligibleGpuProviders,
                onProgress: p =>
                {
                    // Nothing else writes to this connection — it is not a
                    // subscriber — so the lock is here to make that fact local
                    // rather than something a reader has to go and verify.
                    lock (writeLock)
                    {
                        writer.WriteLine(Protocol.Encode(new Response
                        {
                            Ok = true,
                            Progress = p,
                            BenchmarkStep = streamSteps
                                ? new BenchmarkStepEvent(
                                    VoiceId: canonicalVoiceId,
                                    Engine: targetEngineKey,
                                    Stage: p.Row.Failed ? "failed" : "measuring_row",
                                    StepIndex: p.Index,
                                    StepTotal: p.Total,
                                    StepLabel: p.Row.Label,
                                    Provider: p.Row.Provider,
                                    MedianWallMs: p.Row.Failed ? null : p.Row.MedianWallMs,
                                    Rtf: p.Row.Failed ? null : p.Row.Rtf,
                                    Error: p.Row.Error)
                                : null,
                        }));
                    }
                },
                cancellationToken: token,
                sampleText: target.SampleText,
                onStepStarted: streamSteps
                    ? step => WriteStep(new BenchmarkStepEvent(
                        VoiceId: canonicalVoiceId,
                        Engine: targetEngineKey,
                        Stage: step.Stage,
                        StepIndex: step.Index,
                        StepTotal: step.Total,
                        StepLabel: step.Label,
                        Provider: step.Provider))
                    : null), token);

            if (!IsBenchmarkVoiceStillInstalled(target.VoiceId))
            {
                MeasurementStateStore.TryRemoveVoice(statePath, canonicalVoiceId, out _);
                WriteStep(new BenchmarkStepEvent(
                    VoiceId: canonicalVoiceId,
                    Engine: targetEngineKey,
                    Stage: "failed",
                    StepIndex: profile.Table.Count,
                    StepTotal: profile.Table.Count,
                    StepLabel: "Voice removed",
                    Provider: profile.Provider,
                    Error: $"voice '{target.VoiceId}' was removed while benchmarking"));
                await WriteAsync(writer, Response.Fail(
                    $"voice '{target.VoiceId}' was removed while benchmarking — measurement discarded."));
                return;
            }

            string targetDisplayName = EngineCapabilities.ForOrNull(target.Engine)?.DisplayName ?? targetEngineKey;
            notes.Insert(0, $"measured {targetDisplayName} ({target.VoiceId}, {target.Precision}).");

            foreach (var failed in profile.Table.Where(r => r.Failed))
                notes.Add($"{failed.Label} threads could not be measured: {failed.Error}");

            string path = LinuxDataPaths.BenchmarkFile(_config.DataDir);
            bool saved = BenchmarkStore.TrySaveFor(path, profile, out string? saveError);
            if (!saved)
                notes.Add($"could not save the profile to {path}: {saveError}. " +
                          "The measurement above is still correct; it just will not survive a restart.");

            if (!MeasurementStateStore.TryMarkMeasured(statePath, canonicalVoiceId, profile, out string? stateSaveError))
                notes.Add($"could not save measurement state to {statePath}: {stateSaveError}.");
            else
                completedSweep = true;

            // Applied here rather than at the next start. The session has been
            // idle since the guard above, and both the Supertonic switch and
            // EngineRegistry's resident slots retire/rebuild when the answer changes.
            bool rebuilt = false;
            lock (_utteranceGate)
            {
                if (_engines?.RetireStaleSlotsWhenIdle() == true)
                    rebuilt = true;
            }

            var afterExec = ExecutionFor(targetEngineKey, target.Precision) ?? Execution;
            bool appliesNow =
                profile.Threads == afterExec.Threads &&
                string.Equals(profile.Provider, afterExec.Provider, StringComparison.Ordinal);

            if (appliesNow && rebuilt)
                notes.Add("applied now: the daemon rebuilt its session on this profile, " +
                          "so the next press uses it. No restart needed.");
            else if (!appliesNow)
                notes.Add(
                    $"the daemon is running {afterExec.Describe()} rather than what this sweep picked. " +
                    "That is the settings and the power lead having their say — see `vst-ctl config`.");

            Log($"benchmark: {targetEngineKey} ({target.Precision}) picked {profile.Provider} {Describe(profile.Threads)}" +
                $"{(saved ? $", saved to {path}" : ", not saved")}");

            WriteStep(new BenchmarkStepEvent(
                VoiceId: canonicalVoiceId,
                Engine: targetEngineKey,
                Stage: "completed",
                StepIndex: profile.Table.Count,
                StepTotal: profile.Table.Count,
                StepLabel: Describe(profile.Threads),
                Provider: profile.Provider,
                MedianWallMs: profile.Winner?.MedianWallMs,
                Rtf: profile.Winner?.Rtf));

            await WriteAsync(writer, new Response
            {
                Ok = true,
                Benchmark = new BenchmarkPayload(
                    profile, saved, saved ? path : null, appliesNow, notes),
            });
        }
        catch (OperationCanceledException)
        {
            if (startedSweep && !completedSweep && canonicalVoiceId is not null)
                PersistCancelledOrPrune(statePath, canonicalVoiceId, targetEngineKey, targetPrecision);
        }
        catch (IOException)
        {
            // Client disconnected mid-sweep.
            if (startedSweep && !completedSweep && canonicalVoiceId is not null)
                PersistCancelledOrPrune(statePath, canonicalVoiceId, targetEngineKey, targetPrecision);
        }
        catch (Exception ex)
        {
            if (startedSweep && !completedSweep && canonicalVoiceId is not null)
            {
                if (IsBenchmarkVoiceStillInstalled(canonicalVoiceId))
                    MeasurementStateStore.TryMarkFailed(statePath, canonicalVoiceId, targetEngineKey, targetPrecision, ex.Message, out _);
                else
                    MeasurementStateStore.TryRemoveVoice(statePath, canonicalVoiceId, out _);
            }
            WriteStep(new BenchmarkStepEvent(
                VoiceId: canonicalVoiceId ?? "",
                Engine: targetEngineKey ?? "",
                Stage: "failed",
                StepIndex: 0,
                StepTotal: 0,
                StepLabel: "Failed",
                Provider: ExecutionProviders.Cpu,
                Error: ex.Message));
            Log($"benchmark failed: {ex.GetType().Name}: {ex.Message}");
            try { await WriteAsync(writer, Response.Fail($"benchmark failed: {ex.Message}")); }
            catch (IOException) { /* client already gone */ }
        }
        finally
        {
            Volatile.Write(ref _benchmarkSweepActive, 0);
            Volatile.Write(ref _activeBenchmarkVoice, null);
            Interlocked.Exchange(ref _benchmarking, 0);
        }
    }

    private bool IsBenchmarkVoiceStillInstalled(string voiceId)
    {
        _engines?.InvalidateStores();
        lock (_configGate)
        {
            _config.PiperVoices.Invalidate();
            _config.KokoroVoices.Invalidate();
            _config.PhononVoices.Invalidate();
            _config.BlueTtsVoices.Invalidate();
            return _config.IsVoiceInstalled(voiceId);
        }
    }

    private void PersistCancelledOrPrune(
        string statePath, string canonicalVoiceId, string? engineKey, string? precision)
    {
        if (IsBenchmarkVoiceStillInstalled(canonicalVoiceId))
            MeasurementStateStore.TryMarkCancelled(statePath, canonicalVoiceId, engineKey, precision, out _);
        else
            MeasurementStateStore.TryRemoveVoice(statePath, canonicalVoiceId, out _);
    }

    private static bool IsSocketDisconnected(Socket client)
    {
        try
        {
            return client.Poll(0, SelectMode.SelectRead) && client.Available == 0;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            return true;
        }
    }

    private static async Task MonitorClientDisconnectAsync(
        Socket client,
        CancellationTokenSource disconnectCts,
        CancellationToken stopMonitorToken)
    {
        try
        {
            while (!stopMonitorToken.IsCancellationRequested)
            {
                if (IsSocketDisconnected(client))
                {
                    try { disconnectCts.Cancel(); } catch (ObjectDisposedException) { }
                    return;
                }
                await Task.Delay(50, stopMonitorToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal exit when BenchmarkAsync completes or daemon shuts down.
        }
    }

    /// <summary>
    /// Busy-percentage at or above which a sweep refuses to run unaided.
    ///
    /// <para>15 rather than something tighter: a desktop with a browser open is
    /// never at zero, and a guard that fires on an idle machine would be turned
    /// off with <c>--force</c> permanently, which is worse than not having it.</para>
    /// </summary>
    private const double LoadGuardPercent = 15;

    private static string Describe(int threads) =>
        threads == CpuBudget.Auto ? "auto threads" : $"{threads} threads";

    private long _lastCpuTicks;
    private long _lastCpuWallMs;
    private readonly object _cpuGate = new();

    /// <summary>
    /// The Windows engine's session snapshot, answered live: the tracker's half
    /// (renders, latency, errors, text) with the process's half (memory, CPU,
    /// provider, threads, underruns) added at the moment somebody asks.
    ///
    /// <para>Nothing here loads a model or touches the audio device — it is read
    /// on a timer by an open window, and a probe that woke the GPU every second
    /// would be the thing it was meant to diagnose.</para>
    /// </summary>
    private SessionSnapshot DiagnosticsSnapshot(bool includeSnippet)
    {
        var snap = _diagnostics.Snapshot(includeSnippet);

        string voiceId;
        string precision;
        HostConfig.UtterancePlan plan;
        lock (_configGate)
        {
            voiceId = EffectiveVoice;
            // The settings the NEXT utterance will speak with, resolved through the
            // voice's own scope so a per-voice step count is what is reported.
            plan = _config.Utterance(NonBlank(_options.VoiceOverride), NonBlank(_options.LanguageOverride));
            precision = _config.PrecisionFor(voiceId);
        }

        var (decision, interOp) = ExecutionAndInterOpFor(plan.Engine, precision);

        snap.SchemaVersion = 1;
        snap.Pid = Environment.ProcessId;
        snap.ProcessName = "vibesupertonicd";
        snap.VoiceId = voiceId;
        snap.Engine = plan.Engine;
        snap.Precision = precision;
        snap.ResidentModelMb = _engines?.ResidentModelMb ?? 0;
        snap.MaxResidentModelMb = _engines?.MaxResidentModelMb ?? 0;
        snap.LoadedEngines = _engines is { LoadedEnginesSnapshot: { Count: > 0 } loaded }
            ? string.Join(", ", loaded)
            : "";
        snap.UnderrunCount = _session.UnderrunCount;
        snap.UptimeSec = Math.Round((DateTime.UtcNow - _startedUtc).TotalSeconds, 1);
        snap.Provider = decision is null ? "" : decision.Provider;
        snap.OnnxThreads = decision is null ? 0 : decision.Threads;
        snap.OnnxInterOpThreads = interOp;
        snap.ProfileApplied = decision?.FromProfile ?? false;

        switch (plan.Synthesis)
        {
            case SupertonicOptions st:
                snap.TotalStep = st.TotalStep;
                snap.EngineSpeed = st.Speed;
                break;
            case BlueTtsOptions bt:
                snap.TotalStep = bt.TotalStep;
                snap.EngineSpeed = bt.Speed;
                break;
            case KokoroOptions kk:
                snap.EngineSpeed = kk.Speed;
                break;
        }
        snap.DspRate = (float)plan.StretchFactor;

        try
        {
            snap.EngineRssMb = Math.Round(EngineRegistry.ProcessResidentMb(), 1);
            using var process = System.Diagnostics.Process.GetCurrentProcess();

            // CPU share since the previous call, as the Windows writer does per
            // tick. The first call after start has no previous sample and reports
            // 0, which the window renders as "not yet" rather than as idle.
            long nowMs = Environment.TickCount64;
            long cpuTicks = process.TotalProcessorTime.Ticks;
            lock (_cpuGate)
            {
                long wall = nowMs - _lastCpuWallMs;
                if (_lastCpuWallMs != 0 && wall > 0)
                    snap.EngineCpuPct = Math.Round(
                        TimeSpan.FromTicks(cpuTicks - _lastCpuTicks).TotalMilliseconds / wall * 100.0, 1);
                _lastCpuTicks = cpuTicks;
                _lastCpuWallMs = nowMs;
            }
        }
        catch
        {
            // A /proc that cannot be read is a blank row, not a failed verb.
        }

        return snap;
    }

    private StatusPayload Snapshot()
    {
        var at = _session.LastBoundary;
        string voice;
        string language;
        string? engine;
        string? precision = null;
        lock (_configGate)
        {
            voice = EffectiveVoice;
            language = EffectiveLanguage;
            // Which engine the CURRENT voice belongs to. Asked of the config
            // rather than of the router, so it answers for the voice that would
            // speak next rather than for the one that spoke last — those differ
            // exactly when someone has edited settings.json since.
            if (_engines is not null)
            {
                engine = _config.Utterance(NonBlank(_options.VoiceOverride), NonBlank(_options.LanguageOverride)).Engine;
                precision = _config.PrecisionFor(voice);
            }
            else
            {
                engine = null;
            }
        }
        var loadedEngines = _engines?.LoadedEnginesSnapshot;
        var activeExec = ExecutionFor(engine, precision);
        return new StatusPayload(
            _session.State, _session.IsPaused, _modelLoaded,
            voice, language, _options.Version,
            _session.CurrentText, at?.SourceOffset, at?.SourceLength,
            TrayStatus?.Invoke(),
            // Asked live for the active engine every time rather than cached: reflects
            // both the active engine's real provider/threads and AC <-> battery changes.
            activeExec?.Describe(),
            engine,
            RateStepsNow() is var steps && steps != 0 ? steps : null,
            Precision: precision,
            ResidentModelMb: _engines?.ResidentModelMb,
            MaxResidentModelMb: _engines?.MaxResidentModelMb,
            LoadedEngines: loadedEngines is { Count: > 0 } ? loadedEngines : null);
    }

    private int RateStepsNow()
    {
        lock (_gateLock) return _rateSteps;
    }

    /// <summary>
    /// The primary key: read what is selected now, interrupting whatever is
    /// playing. Never means stop — <c>stop</c> has its own binding.
    /// </summary>
    private Response ReadSelection(Request request)
    {
        lock (_gateLock)
        {
            if (!_gate.PressToRead(Environment.TickCount64))
            {
                // Debounce. Logged like any other press that produces no speech —
                // it is the expected outcome of a double tap, and it is also what
                // a key repeating under a stuck modifier looks like.
                Log($"press ignored: within the {ToggleGate.DefaultDebounceMs} ms debounce window");
                return Response.Success(ToggleAction.Ignored);
            }
        }

        string? text = request.Text;
        string? notice = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            // BEFORE the stop, not after. Capturing first means a press with
            // nothing selected leaves the current reading alone; capturing
            // after would silence it and then fail, so a mis-press would cost
            // the user their place with nothing to show for it.
            var selection = CaptureSelection(request);
            if (!selection.Ok)
            {
                PlayEarcon(EarconKind.Notice);
                return Refuse(selection.Reason!);
            }
            text = selection.Text;
            notice = selection.Notice;

            // A capture that had to change what it read — truncated by R-9, or cut
            // short by an owner that stopped sending. Both reach the user as a
            // passage that ends early, which is exactly the shape nobody reports
            // as a bug because it sounds like the selection was short.
            if (notice is { Length: > 0 }) Log($"selection: {notice}");

            // Already reading exactly this? Then the press means stop.
            //
            // X11 has no "nothing is selected", and neither does Wayland's
            // data-control: the session holds one selection, and highlighting
            // text in a second window takes it from the first. That window keeps
            // its highlight on screen but no longer publishes it, so a press
            // there with nothing newly highlighted still captures the LAST
            // selection. Restarting the passage the user is in the middle of
            // hearing, from the top, is never what that press meant.
            //
            // Until 2026-10-18 this press did nothing. Reported from real use:
            // select in two windows, read the first, press in the second, and
            // the key looks dead with nothing anywhere saying why. The user
            // chose stop over a notice: the key then behaves as start/stop, and
            // the next press after selecting again reads the new text.
            //
            // Only for a captured selection. An explicit `read <text>` is a
            // caller asking for something by name, and re-reading it is a
            // reasonable thing to have asked for.
            bool sameAsActiveOrLoading = false;
            SpeechState currentState = _session.State;
            if (currentState != SpeechState.Idle)
            {
                sameAsActiveOrLoading = string.Equals(text, _session.CurrentText, StringComparison.Ordinal);
            }
            else
            {
                lock (_gateLock)
                {
                    if (_loadingSlot is not null && string.Equals(text, _loadingText, StringComparison.Ordinal))
                    {
                        sameAsActiveOrLoading = true;
                        currentState = SpeechState.Preparing;
                    }
                }
            }
            if (sameAsActiveOrLoading)
            {
                Interlocked.Increment(ref _utteranceEpoch);
                lock (_gateLock)
                {
                    ClearLoadingLocked();
                    _gate.NoteState(SpeechState.Stopping);
                }
                Log($"press stops: already reading this selection ({text!.Length} chars, {currentState})");
                _session.Stop();
                return Response.Success(ToggleAction.Stop);
            }
        }

        bool configReloaded;
        PreparedUtterance? prep;
        Response? earlyReply;
        lock (_utteranceGate)
        {
            prep = LaunchUtterancePrepareLocked(
                text!, request, notice,
                stopFirst: true, startOffset: 0, startPaused: false,
                successAction: ToggleAction.Speak,
                checkIdleBeforeReserve: false,
                out earlyReply,
                out configReloaded);
        }
        if (configReloaded) ConfigReloaded?.Invoke();
        return prep is not null ? FinishUtteranceLaunch(prep) : earlyReply!;
    }

    /// <summary>
    /// Jump to a character offset and read from there.
    ///
    /// <para>Deliberately <b>not</b> debounced, which is the one place this
    /// departs from the other speaking verbs. The 150 ms window exists because a
    /// finger on a key double-taps and the second tap means nothing; a click is
    /// aimed at a specific word, so dropping it silently would leave the user
    /// having clicked and heard nothing. Two clicks in 150 ms are two requests,
    /// and the later one wins because it stops the earlier.</para>
    ///
    /// <para>The gate is still told the resulting state, or the next press of the
    /// hotkey would be decided from a stale one.</para>
    /// </summary>
    private Response Seek(Request request)
    {
        bool configReloaded = false;
        PreparedUtterance? prep;
        Response? earlyReply;
        lock (_utteranceGate)
        {
            prep = SeekPrepareLocked(request, out earlyReply, out configReloaded);
        }
        if (configReloaded) ConfigReloaded?.Invoke();
        return prep is not null ? FinishUtteranceLaunch(prep) : earlyReply!;
    }

    private PreparedUtterance? SeekPrepareLocked(
        Request request, out Response? earlyReply, out bool configReloaded)
    {
        configReloaded = false;
        {
            bool idle;
            int position;
            string? currentText;
            string? lastText;
            string? activeVoice;
            string? activeLanguage;
            lock (_gateLock)
            {
                position = _session.LastBoundary?.SourceOffset ?? _session.CurrentStartOffset;
                Thread.MemoryBarrier();
                currentText = _session.CurrentText;
                lastText = _session.LastText;
                idle = _session.State == SpeechState.Idle || currentText is null;
                activeVoice = _activeVoice;
                activeLanguage = _activeLanguage;
            }

            // CurrentText while a reading is in progress, LastText after it ended.
            // The second is the ordinary case rather than the exotic one: the reading
            // finishes, the text is still on screen, and the user clicks a word in it.
            string? text = request.Text ?? currentText ?? lastText;

            int offset;
            if (request.Sentences is int skip)
            {
                // Review item 93: relative, from the word being heard. The text is
                // the session's own; a Text sent with --sentence would make "the one
                // being heard" mean nothing.
                text = currentText ?? lastText;
                if (string.IsNullOrEmpty(text))
                {
                    earlyReply = Response.Fail("nothing has been read yet, so there is no sentence to skip to");
                    return null;
                }
                if (SentenceTarget(
                        text,
                        idle ? null : position,
                        idle,
                        skip) is not int target)
                {
                    if (SentenceStarts(text).Count == 0)
                    {
                        earlyReply = Response.Fail("no sentences in this text");
                        return null;
                    }
                    earlyReply = Response.Fail(skip > 0 ? "there is no sentence after this one" : "the reading has finished");
                    return null;
                }
                offset = target;
            }
            else
            {
                if (request.Offset is not int at)
                {
                    earlyReply = Response.Fail("seek needs an offset");
                    return null;
                }
                if (at < 0)
                {
                    earlyReply = Response.Fail("offset cannot be negative");
                    return null;
                }
                if (string.IsNullOrEmpty(text))
                {
                    earlyReply = Response.Fail("nothing has been read yet, so there is nothing to seek in");
                    return null;
                }
                offset = at;
            }

            if (offset >= text.Length)
            {
                earlyReply = Response.Fail($"offset {offset} is past the end of {text.Length} characters");
                return null;
            }

            var effective = request;
            if (!idle && (request.Sentences is not null || request.Text is null) && NonBlank(request.Voice) is null)
            {
                if (activeVoice is not null || (NonBlank(request.Language) is null && activeLanguage is not null))
                {
                    effective = request with
                    {
                        Voice = activeVoice,
                        Language = NonBlank(request.Language) ?? activeLanguage,
                    };
                }
            }

            int start = BoundaryPlanner.SnapToWordStart(text, offset);
            return LaunchUtterancePrepareLocked(
                text, effective, notice: null,
                stopFirst: true, startOffset: start, startPaused: false,
                successAction: ToggleAction.Speak,
                checkIdleBeforeReserve: false,
                out earlyReply,
                out configReloaded);
        }
    }

    /// <summary>
    /// Where <c>seek --sentence <paramref name="skip"/></c> starts, or null when
    /// there is no such sentence (review item 93).
    ///
    /// <para>Sentences are the chunker's own first pass,
    /// <see cref="SentenceChunker.SplitSentences"/>, asked to pack nothing
    /// (<c>maxLength: 1</c>), so the skip uses the same sentence rule the reading
    /// pauses on. Not <see cref="SentenceChunker.ChunkWithOffsets"/>: it packs
    /// sentences into render chunks of at least 80 characters, so "next" would
    /// skip three short sentences at once (measured: that was this method's first
    /// version, and its test failed). The spans are recovered the way
    /// ChunkWithOffsets recovers its own, by walking the non-whitespace
    /// characters, which the split never changes; they are in the coordinates of
    /// <paramref name="text"/>, the same ones <see cref="RequestVerb.Seek"/>
    /// takes.</para>
    ///
    /// <para>The sentence "being heard" is the one holding
    /// <paramref name="position"/>, the last boundary released. With none yet (the
    /// first chunk is still rendering) it is the first. After the reading has
    /// ended (<paramref name="idle"/>) the position is past the last sentence, so
    /// -1 replays the last one and 0 or more has nowhere to go.</para>
    /// </summary>
    internal static int? SentenceTarget(string text, int? position, bool idle, int skip)
    {
        var sentences = SentenceStarts(text);
        if (sentences.Count == 0) return null;

        int current;
        if (idle)
        {
            current = sentences.Count;
        }
        else
        {
            int at = position ?? 0;
            current = 0;
            for (int i = 0; i < sentences.Count; i++)
                if (sentences[i] <= at) current = i;
        }

        long target = (long)current + skip;
        if (target >= sentences.Count) return null;
        return sentences[(int)Math.Max(0, target)];
    }

    /// <summary>Where each sentence of <paramref name="text"/> starts; see <see cref="SentenceTarget"/>.</summary>
    internal static List<int> SentenceStarts(string text)
    {
        var starts = new List<int>();
        int cursor = 0;
        foreach (string sentence in SentenceChunker.SplitSentences(text, maxLength: 1))
        {
            int start = -1;
            foreach (char ch in sentence)
            {
                if (char.IsWhiteSpace(ch)) continue;
                while (cursor < text.Length && char.IsWhiteSpace(text[cursor])) cursor++;
                // The split only drops or rewrites whitespace; a mismatch means
                // that stopped being true, and a skip to a wrong place is worse
                // than the sentences found so far.
                if (cursor >= text.Length || text[cursor] != ch) return starts;
                if (start < 0) start = cursor;
                cursor++;
            }
            if (start >= 0) starts.Add(start);
        }
        return starts;
    }

    /// <summary>
    /// Pause if a reading is playing, resume if one is paused (review item 92).
    /// </summary>
    private Response PauseToggle()
    {
        if (_session.State == SpeechState.Idle)
            return new Response { Ok = true, Notice = "nothing is being read" };

        if (_session.IsPaused)
        {
            _session.Resume();
            PlayEarcon(EarconKind.Resume);
            return new Response { Ok = true, Notice = "resumed" };
        }

        _session.Pause();
        PlayEarcon(EarconKind.Pause);
        return new Response { Ok = true, Notice = "paused" };
    }

    /// <summary>
    /// Step the hotkey speed (review item 92). Applied per utterance, through
    /// <see cref="PlanUtterance"/>, exactly where the speechd rate is: as a factor
    /// on the configured rate. So a reading in progress is restarted from the word
    /// being heard, which is the only way a per-utterance rate can reach it; a
    /// paused one is restarted and paused again, so the press does not unpause
    /// it.
    /// </summary>
    private Response StepRate(Request request)
    {
        if (request.RateSteps is not int steps)
            return Response.Fail("rate needs a step");

        int prev;
        int now;
        lock (_gateLock)
        {
            prev = _rateSteps;
            long next = request.RateAbsolute == true ? steps : (long)_rateSteps + steps;
            _rateSteps = (int)Math.Clamp(next, -Protocol.MaxRateSteps, Protocol.MaxRateSteps);
            now = _rateSteps;
        }

        string notice = $"speed {Protocol.RateScale(now):0.00}x of the configured rate (step {now:+0;-0;0})";
        if (Math.Abs(steps) > 0 && Math.Abs(now) == Protocol.MaxRateSteps && request.RateAbsolute != true)
            notice += ", the limit";
        Log($"rate: {notice}");
        int delta = now - prev;
        if (delta != 0)
            PlayEarcon(delta > 0 ? EarconKind.RateUp : EarconKind.RateDown);

        bool configReloaded = false;
        PreparedUtterance? prep;
        Response? earlyReply;
        lock (_utteranceGate)
        {
            SpeechState state;
            int offset;
            string? text;
            bool keepPaused;
            string? voice;
            string? language;
            lock (_gateLock)
            {
                state = _session.State;
                offset = _session.LastBoundary?.SourceOffset ?? _session.CurrentStartOffset;
                text = _session.CurrentText;
                keepPaused = _session.IsPaused;
                voice = _activeVoice;
                language = _activeLanguage;
            }

            if (state is not (SpeechState.Preparing or SpeechState.Speaking) ||
                text is null || offset >= text.Length)
            {
                // Nothing playing, or already past the end: the next utterance takes it.
                return new Response { Ok = true, Notice = notice };
            }

            int start = BoundaryPlanner.SnapToWordStart(text, offset);
            prep = LaunchUtterancePrepareLocked(
                text,
                new Request { Verb = RequestVerb.Seek, Voice = voice, Language = language },
                notice: notice,
                stopFirst: true, startOffset: start, startPaused: keepPaused,
                successAction: null,
                checkIdleBeforeReserve: false,
                out earlyReply,
                out configReloaded);
        }
        if (configReloaded) ConfigReloaded?.Invoke();
        return prep is not null ? FinishUtteranceLaunch(prep) : earlyReply!;
    }

    /// <summary>
    /// One key does everything. The gate decides which thing, and it is held
    /// under a lock so that two clients pressing at once cannot both be told
    /// "you started it".
    ///
    /// <para>Kept alongside <see cref="ReadSelection"/> rather than replaced by
    /// it: the tray menu's single Speak/Stop item is a toggle, and so is
    /// anything scripted against the original contract.</para>
    /// </summary>
    private Response Toggle(Request request)
    {
        ToggleAction action;
        lock (_gateLock)
        {
            _gate.NoteState(EffectiveSpeechStateLocked());
            action = _gate.Press(Environment.TickCount64);
        }

        switch (action)
        {
            case ToggleAction.Speak:
                if (!string.IsNullOrWhiteSpace(request.Text))
                {
                    var directSpeakReply = StartSpeaking(request.Text, request);
                    return directSpeakReply.Action is not null ? directSpeakReply : directSpeakReply with { Action = action };
                }

                var selection = CaptureSelection(request);
                if (!selection.Ok)
                {
                    // Not a state change. An empty selection is a no-op with a
                    // tray blip, so the gate must go back to Idle or the next
                    // press would be read as a stop.
                    lock (_gateLock) _gate.NoteState(EffectiveSpeechStateLocked());
                    return Response.Fail(selection.Reason!);
                }
                // Notice rides along rather than replacing the outcome: a
                // truncated selection (R-9) is speech that started, and the fact
                // that it was cut is something to say afterwards, not instead.
                // It is dropped if the speak itself failed, where it would only
                // dilute the reason.
                var speakReply = StartSpeaking(selection.Text, request, selection.Notice);
                return speakReply.Action is not null ? speakReply : speakReply with { Action = action };

            case ToggleAction.Stop:
                Interlocked.Increment(ref _utteranceEpoch);
                lock (_gateLock)
                {
                    ClearLoadingLocked();
                    _gate.NoteState(SpeechState.Stopping);
                }
                _session.Stop();
                return Response.Success(ToggleAction.Stop);

            default:
                // Debounced, or a press that arrived mid-teardown. Success, not
                // an error: the request was understood and deliberately dropped,
                // and a client that logged an error for every double-tap would
                // be noise. Action says which, so the ambiguity is only in how
                // loudly it is reported, never in whether it can be known.
                return Response.Success(ToggleAction.Ignored);
        }
    }

    /// <summary>
    /// Caller holds <c>_utteranceGate</c>. Checks that the models needed for
    /// <paramref name="requestedVoice"/> exist on disk: any non-Supertonic install
    /// (Piper, Kokoro, Phonon, BlueTTS) can speak without Supertonic's <c>onnx/</c>.
    /// </summary>
    private Response? CheckModelsReadyLocked(string? requestedVoice, string? requestedLanguage, out bool configReloaded)
    {
        RefreshConfigLocked(force: false, out configReloaded);

        if (Directory.Exists(Path.Combine(_config.ModelsRoot, "onnx")))
            return null;

        // Allow non-Supertonic installs when the target voice (or AutoDetectLanguage
        // script routing with at least one installed non-Supertonic engine) can serve
        // the utterance; PlanUtterance validates every resolved run before speaking.
        string effective;
        VoiceEngine resolvedEngine;
        bool installed;
        bool allowAutoDetectRouting;
        lock (_configGate)
        {
            effective = NonBlank(requestedVoice) ?? EffectiveVoice;
            resolvedEngine = _config.ResolveEngine(effective);
            installed = resolvedEngine != VoiceEngine.Supertonic && _config.IsVoiceInstalled(effective);
            bool explicitVoice = !string.IsNullOrWhiteSpace(NonBlank(requestedVoice) ?? NonBlank(_options.VoiceOverride));
            bool explicitLang = !string.IsNullOrWhiteSpace(NonBlank(requestedLanguage) ?? NonBlank(_options.LanguageOverride));
            allowAutoDetectRouting = !explicitVoice
                && !explicitLang
                && _config.Settings.AutoDetectLanguage
                && _config.HasAnyInstalledEngine();
        }

        if (installed || allowAutoDetectRouting)
            return null;

        return Refuse(
            $"no models under {_config.ModelsRoot}. Open VibeSuperTonic and " +
            "install a voice or download the model set.");
    }

    private Response? CheckSinkReady()
    {
        // Called AFTER PlanUtterance has retuned the sink to the selected engine's
        // sample rate (#159), so switching from 44.1 kHz Supertonic to 22.05 kHz
        // Piper never opens 44.1 kHz only to drop it immediately.
        if (_sink is not null)
        {
            int before = _sink.Reconnects;
            if (!_sink.TryOpen(out string? audioError))
                return Refuse($"no audio device available: {audioError}");

            if (_sink.Reconnects != before)
                Log($"audio device was lost ({_sink.LastLoss}) — reopened, " +
                    $"{_sink.Reconnects} time(s) this run");
        }

        return null;
    }

    /// <summary>
    /// Decline, and put the gate back where the session actually is — a refusal
    /// is not a state change, and leaving the optimistic Preparing behind would
    /// make the next press read as a stop.
    /// </summary>
    /// <summary>
    /// Decline a request, and <b>say so where somebody can find it</b>.
    ///
    /// <para><b>The logging is the point, and its absence cost a diagnosis.</b>
    /// A refusal travels back to <c>vst-ctl</c>, which prints it to stderr — and
    /// on the hotkey path there is no stderr: a desktop shortcut discards it. So
    /// every refusal was invisible on both sides at once, and a press that did
    /// nothing left no trace anywhere. Asked on 2026-09-06 why the key sometimes
    /// does nothing, the honest answer was that the product had never recorded a
    /// single instance of it.</para>
    ///
    /// <para>R-5 says a press must never be silent. A refused press is still a
    /// press, and one line in the log is the difference between a user who can
    /// report what happened and one who can only say "sometimes".</para>
    /// </summary>
    private SpeechState EffectiveSpeechStateLocked()
    {
        SpeechState state = _session.State;
        return state != SpeechState.Idle
            ? state
            : (_loadingSlot is not null ? SpeechState.Preparing : SpeechState.Idle);
    }

    private void ClearLoadingLocked()
    {
        _loadingSlot = null;
        _loadingText = null;
        _loadingEpoch = 0;
    }

    private bool ClearLoadingIfEpochLocked(long epoch)
    {
        if (_loadingEpoch != epoch)
            return false;
        ClearLoadingLocked();
        return true;
    }

    private Response Refuse(string message)
    {
        lock (_gateLock) _gate.NoteState(EffectiveSpeechStateLocked());
        Log($"refused: {message}");
        _diagnostics.RecordError($"refused: {message}");
        return Response.Fail(message);
    }

    /// <param name="notice">
    /// Carried out on the Preparing event so subscribers see it — see
    /// <see cref="SessionEvent.Notice"/>. Null for a plain <c>speak</c>, where
    /// the caller named the text and there is nothing to report about it.
    /// </param>
    private Response StartSpeaking(string text, Request request, string? notice = null)
    {
        bool configReloaded;
        PreparedUtterance? prep;
        Response? earlyReply;
        lock (_utteranceGate)
        {
            prep = LaunchUtterancePrepareLocked(
                text, request, notice,
                stopFirst: false, startOffset: 0, startPaused: false,
                successAction: null,
                checkIdleBeforeReserve: true,
                out earlyReply,
                out configReloaded);
        }
        if (configReloaded) ConfigReloaded?.Invoke();
        return prep is not null ? FinishUtteranceLaunch(prep) : earlyReply!;
    }

    /// <summary>
    /// Phase 1 of unified utterance launch: under short <c>_utteranceGate</c>,
    /// optionally stops prior speech, validates model files, resolves config/plan,
    /// and reserves an in-flight epoch before releasing <c>_utteranceGate</c> so
    /// cold ONNX loads never block IPC.
    /// </summary>
    private PreparedUtterance? LaunchUtterancePrepareLocked(
        string text, Request request, string? notice,
        bool stopFirst, int startOffset, bool startPaused,
        ToggleAction? successAction, bool checkIdleBeforeReserve,
        out Response? earlyReply, out bool configReloaded)
    {
        configReloaded = false;
        earlyReply = null;
        Volatile.Write(ref _utteranceStarted, true);

        if (checkIdleBeforeReserve)
        {
            SpeechState current = _session.State;
            if (current != SpeechState.Idle)
            {
                lock (_gateLock) _gate.NoteState(current);
                earlyReply = Response.Fail($"busy ({current})");
                return null;
            }
            lock (_gateLock)
            {
                if (_loadingSlot is not null)
                {
                    _gate.NoteState(SpeechState.Preparing);
                    earlyReply = Response.Fail("busy (Preparing)");
                    return null;
                }
            }
        }

        long myEpoch = Interlocked.Increment(ref _utteranceEpoch);
        if (stopFirst)
        {
            _session.Stop();
            try { _session.Completion.Wait(3000); } catch { /* faulted or cancelled; it is done */ }
        }

        if (Volatile.Read(ref _utteranceEpoch) != myEpoch)
        {
            earlyReply = Response.Success(ToggleAction.Ignored);
            return null;
        }

        if (CheckModelsReadyLocked(request.Voice, request.Language, out configReloaded) is { } refusal)
        {
            earlyReply = refusal;
            return null;
        }

        _engines?.RetireStaleSlotsWhenIdle();

        string planSlice = startOffset > 0 && startOffset < text.Length ? text[startOffset..] : text;
        var prep = ResolveUtterancePlanLocked(
            myEpoch,
            text,
            planSlice,
            request.Voice,
            request.Language,
            stopFirst,
            startOffset,
            startPaused,
            successAction,
            notice,
            out var planRefusal);
        if (prep is null)
        {
            earlyReply = planRefusal!;
            return null;
        }

        lock (_gateLock)
        {
            _loadingEpoch = myEpoch;
            _loadingSlot = prep.EffectiveVoice;
            _loadingText = text;
            _gate.NoteState(SpeechState.Preparing);
        }

        return prep;
    }

    /// <summary>
    /// Phase 2 (off <c>_utteranceGate</c>: cold ONNX load via <see cref="EngineRegistry.Select"/>)
    /// + Phase 3 (briefly re-acquiring <c>_utteranceGate</c> to retune sink and start
    /// <see cref="SpeechSession"/> if <see cref="_utteranceEpoch"/> has not advanced).
    /// </summary>
    private Response FinishUtteranceLaunch(PreparedUtterance prep)
    {
        EngineRegistry.EngineLease? utteranceLease = null;
        try
        {
            if (Volatile.Read(ref _utteranceEpoch) != prep.Epoch)
                return Response.Success(ToggleAction.Ignored);

            int selectedSampleRate = 0;
            if (_engines is { } engines)
            {
                if (prep.InitialRuns is { Count: > 1 })
                {
                    var checkedVoices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var r in prep.InitialRuns)
                    {
                        if (!checkedVoices.Add(r.Voice)) continue;
                        if (engines.ValidateVoice(r.Voice) is { } runError)
                        {
                            lock (_gateLock) ClearLoadingIfEpochLocked(prep.Epoch);
                            return Refuse(runError);
                        }
                    }
                }

                var selection = engines.Select(
                    prep.EffectiveVoice,
                    out utteranceLease,
                    shouldAbort: () => Volatile.Read(ref _utteranceEpoch) != prep.Epoch);

                if (Volatile.Read(ref _utteranceEpoch) != prep.Epoch)
                    return Response.Success(ToggleAction.Ignored);

                if (selection.NeedsIdle)
                {
                    lock (_gateLock) ClearLoadingIfEpochLocked(prep.Epoch);
                    return Refuse($"busy ({_session.State})");
                }

                if (selection.Error is { } error)
                {
                    lock (_gateLock) ClearLoadingIfEpochLocked(prep.Epoch);
                    return Refuse(error);
                }

                selectedSampleRate = selection.SampleRate;
            }

            lock (_utteranceGate)
            {
                if (Volatile.Read(ref _utteranceEpoch) != prep.Epoch)
                    return Response.Success(ToggleAction.Ignored);

                if (_engines is { } activeEngines)
                {
                    var reconfirm = activeEngines.Select(
                        prep.EffectiveVoice,
                        shouldAbort: () => Volatile.Read(ref _utteranceEpoch) != prep.Epoch);

                    if (Volatile.Read(ref _utteranceEpoch) != prep.Epoch)
                        return Response.Success(ToggleAction.Ignored);

                    if (reconfirm.NeedsIdle)
                    {
                        lock (_gateLock) ClearLoadingIfEpochLocked(prep.Epoch);
                        return Refuse($"busy ({_session.State})");
                    }

                    if (reconfirm.Error is { } error)
                    {
                        lock (_gateLock) ClearLoadingIfEpochLocked(prep.Epoch);
                        return Refuse(error);
                    }

                    selectedSampleRate = reconfirm.SampleRate;
                }

                if (selectedSampleRate > 0 && _sink is { } sink && sink.Retune(selectedSampleRate))
                    Log($"audio: re-tuned to {selectedSampleRate} Hz for {prep.Plan.Engine}");

                var sessionOptions = BuildSessionOptions(prep);
                _session.Options = sessionOptions;

                if (CheckSinkReady() is { } sinkRefusal)
                    return sinkRefusal;

                lock (_gateLock)
                {
                    _pendingVoice = prep.RequestedVoice;
                    _pendingLanguage = prep.RequestedLanguage;
                    ClearLoadingIfEpochLocked(prep.Epoch);
                }

                bool started;
                try
                {
                    started = prep.StopFirst
                        ? _session.Restart(prep.Text, prep.Plan.Synthesis, timeoutMs: 0, startOffset: prep.StartOffset,
                            notice: prep.Notice, sessionOptions: sessionOptions, startPaused: prep.StartPaused)
                        : _session.Speak(prep.Text, prep.Plan.Synthesis, notice: prep.Notice, sessionOptions: sessionOptions);
                }
                finally
                {
                    lock (_gateLock)
                    {
                        _pendingVoice = null;
                        _pendingLanguage = null;
                    }
                }
                if (!started)
                {
                    if (prep.StopFirst) return Refuse($"busy ({_session.State})");
                    lock (_gateLock) _gate.NoteState(_session.State);
                    return Response.Fail($"busy ({_session.State})");
                }

                lock (_gateLock) _gate.NoteState(_session.State);
                _modelLoaded = true;
                return new Response { Ok = true, Action = prep.SuccessAction, Notice = prep.Notice };
            }
        }
        finally
        {
            try { utteranceLease?.Dispose(); } catch { }
            lock (_gateLock)
            {
                if (ClearLoadingIfEpochLocked(prep.Epoch) && _session.State == SpeechState.Idle)
                    _gate.NoteState(SpeechState.Idle);
            }
        }
    }

    // ------------------------------------------------------------------ events

    private void OnSessionEvent(SessionEvent e)
    {
        lock (_gateLock)
        {
            if (e.Kind == SessionEventKind.StateChanged && e.State is { } state)
            {
                _gate.NoteState(state);
                if (state == SpeechState.Preparing)
                {
                    _activeVoice = _pendingVoice;
                    _activeLanguage = _pendingLanguage;
                    _pendingVoice = null;
                    _pendingLanguage = null;
                }
                else if (state == SpeechState.Idle)
                {
                    _activeVoice = null;
                    _activeLanguage = null;
                }
            }
        }

        // An utterance that failed is the single most useful line this daemon can
        // write, and until now it was written nowhere. It went to the event
        // stream and stopped there — and nothing subscribes to that yet, so the
        // one report of "the audio device died five hours ago" was delivered to
        // an empty room. The dead-stream defect survived exactly that long
        // because of this.
        if (e.Kind == SessionEventKind.Error)
        {
            Log($"utterance failed: {e.Message}");
            _diagnostics.RecordError(e.Message);
        }
        else if (e.Kind == SessionEventKind.Notice && (e.Notice ?? e.Message) is { Length: > 0 } noticeText)
        {
            Log($"notice: {noticeText}");
        }

        // The diagnostics tracker follows the same events a window does. Cheap and
        // lock-light: this runs on the audio thread (see the note on Emitted).
        switch (e.Kind)
        {
            case SessionEventKind.StateChanged when e.State == SpeechState.Preparing:
                _diagnostics.UtteranceStarting(e.Text);
                break;
            case SessionEventKind.Started:
                _diagnostics.FirstAudio();
                break;
            case SessionEventKind.Finished or SessionEventKind.Stopped:
                _diagnostics.UtteranceEnded();
                break;
        }

        if (_subscribers.IsEmpty) return;

        string line = Protocol.Encode(e);
        foreach (var (id, sub) in _subscribers)
        {
            // Queued, never written here: this is the audio thread, and a
            // subscriber that has stopped reading would block it in the write.
            // The lock orders this against the subscribe snapshot.
            bool queued;
            lock (sub.Lock) queued = sub.Queue.Writer.TryWrite(line);
            if (queued) continue;

            // A whole queue behind, or already gone. Either way it is let go
            // rather than waited for: one stalled client must not stop the
            // speech everyone else is listening to.
            if (RemoveSubscriber(id, sub, $"{Subscriber.QueueLines} events behind"))
            {
                try { sub.Abort.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>
    /// Write one subscriber's queued lines to its socket, in order, until the
    /// connection ends. Never throws: a client that hangs up mid-line is routine.
    /// </summary>
    private static async Task PumpAsync(Subscriber sub)
    {
        var token = sub.Abort.Token;
        try
        {
            await foreach (var line in sub.Queue.Reader.ReadAllAsync(token))
                await sub.Writer.WriteLineAsync(line.AsMemory(), token);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            sub.Queue.Writer.TryComplete();
            // A failed write means the client is gone; end the read that parks
            // the connection too, rather than leave it to notice on its own.
            try { sub.Abort.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Ask an open window to come to the front.
    ///
    /// <para>Goes out on the event stream because that is the only channel the
    /// window listens on — it subscribes, it does not serve. Nothing happens if
    /// no window is attached, which is the case the tray handles by launching
    /// one instead.</para>
    /// </summary>
    public void RaiseWindow() =>
        OnSessionEvent(new SessionEvent { Kind = SessionEventKind.WindowRequested });

    /// <summary>Load the model now rather than on the first press.</summary>
    public async Task PreloadAsync(CancellationToken token)
    {
        try
        {
            await _synth.PreloadAsync(token);
            _modelLoaded = true;
            Log("model preloaded");
        }
        catch (OperationCanceledException)
        {
            // Shutting down during preload; not an error.
        }
        catch (Exception ex)
        {
            // Not fatal. A daemon that refuses to start because a preload failed
            // is worse than one that tries again on the first press and reports
            // the error where the user is looking.
            Log($"preload failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Preload the currently selected voice's engine if its models exist on disk;
    /// silently no-ops on a fresh install with no downloaded models yet.
    /// </summary>
    public async Task PreloadActiveIfInstalledAsync(CancellationToken token)
    {
        VoiceEngine active = _engines?.ActiveEngine ?? _config.ResolveEngine(EffectiveVoice);
        if (EngineCapabilities.ForOrNull(active) is not { } desc)
            return;

        if (!new StampCachedVoiceStore(_config.ModelsRoot, desc).HasModel)
            return;

        await PreloadAsync(token).ConfigureAwait(false);
    }

    // Stderr AND data/logs/daemon.log. A daemon started by a hotkey or a
    // double-click has no terminal, and those are the runs a field report is
    // written about — see DaemonLog.
    private static void Log(string message) => DaemonLog.Write(message);

    public void Dispose()
    {
        _session.Emitted -= OnSessionEvent;
        _session.Dispose();

        // The listener is no longer a `using` local of the accept loop, because
        // binding happens before that loop exists. It is closed here instead, and
        // closing it is what removes the socket file's usefulness to a client —
        // ClearStaleSocket on the next start does the rest.
        _listener?.Dispose();
        _listener = null;
    }

    /// <summary>
    /// Reads newline-delimited frames with a hard character ceiling per line (#59)
    /// while keeping pipelined lines buffered across calls on persistent sockets.
    /// </summary>
    private sealed class BoundedLineReader(StreamReader reader)
    {
        private readonly char[] _buf = new char[4096];
        private int _pos;
        private int _len;

        public async ValueTask<(string? Line, bool Eof, bool TooLong)> ReadLineAsync(
            int maxChars, CancellationToken token)
        {
            var sb = new StringBuilder();
            bool overflow = false;

            while (true)
            {
                if (_pos < _len)
                {
                    int nl = Array.IndexOf(_buf, '\n', _pos, _len - _pos);
                    if (nl >= 0)
                    {
                        int chunkLen = nl - _pos;
                        if (!overflow)
                        {
                            if (sb.Length + chunkLen > maxChars)
                            {
                                overflow = true;
                                sb.Clear();
                            }
                            else
                            {
                                sb.Append(_buf, _pos, chunkLen);
                            }
                        }
                        _pos = nl + 1;
                        if (overflow) return (null, false, true);
                        if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                        return (sb.ToString(), false, false);
                    }

                    int rem = _len - _pos;
                    if (!overflow)
                    {
                        if (sb.Length + rem > maxChars)
                        {
                            overflow = true;
                            sb.Clear();
                        }
                        else
                        {
                            sb.Append(_buf, _pos, rem);
                        }
                    }
                    _pos = _len;
                }

                _pos = 0;
                _len = await reader.ReadAsync(_buf.AsMemory(), token);
                if (_len == 0)
                {
                    if (overflow) return (null, false, true);
                    if (sb.Length == 0) return (null, true, false);
                    if (sb[^1] == '\r') sb.Length--;
                    return (sb.ToString(), false, false);
                }
            }
        }
    }
}

/// <param name="VoiceOverride">
/// Voice from <c>--voice</c>, or null to take whatever <c>settings.json</c>
/// says. A flag is an explicit instruction for this run and outranks the file.
/// </param>
/// <param name="LanguageOverride">Language from <c>--lang</c>, same precedence.</param>
/// <param name="Version">
/// Reported by <c>status</c> so a stale client is diagnosable. Supplied by
/// <c>Program</c> from the assembly, which takes it from <c>&lt;VstVersion&gt;</c>
/// in Directory.Build.props — the same element both packers read. The default
/// here is deliberately not a version number: a stale literal that looks
/// plausible is worse than one that says it does not know.
/// </param>
public sealed record DaemonOptions(
    string? VoiceOverride = null,
    string? LanguageOverride = null,
    string Version = "unknown");

/// <summary>
/// A selection source that can also read the clipboard when asked for it by
/// name: <c>vst-ctl read --clipboard</c> (review item 95). Separate from
/// <see cref="ISelectionSource"/> so a source without it is refused honestly
/// rather than silently reading the selection instead.
/// </summary>
internal interface IClipboardCapture
{
    /// <summary>The clipboard's text, under the same 100 KB cap as a selection.</summary>
    SelectionResult CaptureClipboard(string? display);
}
