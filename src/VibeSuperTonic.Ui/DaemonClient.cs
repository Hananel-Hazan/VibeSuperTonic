using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;

namespace VibeSuperTonic.Ui;

/// <summary>
/// The window's entire relationship with the daemon: one long-lived subscription
/// for what is happening, and one short connection per verb for making something
/// happen.
///
/// <para><b>R-1, enforced rather than intended.</b> Everything here goes over the
/// same socket, in the same JSON, as <c>vst-ctl</c>. There is no privileged path
/// and no shared object — the UI cannot read pipeline state even if a later
/// change would find it convenient, because the pipeline is in another
/// process.</para>
///
/// <para><b>It starts a daemon exactly once</b>, when the window opens, and never
/// again. Opening the window is a person asking for the product; a reconnect is
/// not. Without that distinction the tray's "stop the engine" item would be
/// undone a second later by this loop, and the one verb whose whole job is to
/// release 830 MB would do nothing while a window was open.</para>
/// </summary>
public sealed class DaemonClient : IDisposable
{
    /// <summary>How long to wait before looking for a daemon again.</summary>
    private const int RetryMs = 1000;
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    private readonly Func<Request, CancellationToken, Task<Response?>>? _send;
    private readonly Func<Request, Action<Response>, CancellationToken, Task<Response?>>? _stream;
    private readonly Func<Request, RenderSession?>? _openRender;
    private readonly bool _isFake;
    private readonly SemaphoreSlim _subWriteGate = new(1, 1);
    private StreamWriter? _subWriter;
    private volatile bool _uiFocused;
    private volatile bool _disposed;

    public DaemonClient() { }

    internal DaemonClient(
        Func<Request, CancellationToken, Task<Response?>> send,
        Func<Request, Action<Response>, CancellationToken, Task<Response?>> stream)
        : this(send, stream, null) { }

    internal DaemonClient(
        Func<Request, CancellationToken, Task<Response?>> send,
        Func<Request, Action<Response>, CancellationToken, Task<Response?>> stream,
        Func<Request, RenderSession?>? openRender)
    {
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(stream);
        _send = send;
        _stream = stream;
        _openRender = openRender;
        _isFake = true;
    }

    /// <summary>
    /// Fired for every line of the event stream, on a background thread. The
    /// caller marshals — the daemon is not made to wait for a repaint.
    /// </summary>
    public event Action<SessionEvent>? Received;

    /// <summary>The first line of a subscription: state, text and offset in one.</summary>
    public event Action<StatusPayload>? Snapshotted;

    /// <summary>Connected or not. The window stays open either way, and says which.</summary>
    public event Action<bool>? ConnectedChanged;

    internal void RaiseSnapshotted(StatusPayload status) => Snapshotted?.Invoke(status);
    internal void RaiseReceived(SessionEvent evt) => Received?.Invoke(evt);
    internal void RaiseConnectedChanged(bool connected) => ConnectedChanged?.Invoke(connected);

    public void SetWindowFocused(bool focused)
    {
        _uiFocused = focused;
        if (_isFake || _disposed) return;
        _ = PushFocusUpdateAsync(focused);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _subWriteGate.Dispose(); } catch (ObjectDisposedException) { }
    }

    private async Task PushFocusUpdateAsync(bool focused)
    {
        if (_disposed) return;
        try
        {
            await _subWriteGate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            StreamWriter? writer = _subWriter;
            if (writer is null) return;

            await writer.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Subscribe,
                UiFocused = focused,
            })).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            try { _subWriteGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task RunAsync(CancellationToken token)
    {
        if (_isFake) return;

        bool mayStartDaemon = true;
        bool reportedDisconnected = false;

        while (!token.IsCancellationRequested)
        {
            Socket? socket = await ConnectAsync(token).ConfigureAwait(false);

            if (socket is null && mayStartDaemon)
            {
                // The one place this happens. See the class remarks.
                if (TryStartDaemon(out string error))
                {
                    socket = await WaitForDaemonAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                }
                else
                {
                    Console.Error.WriteLine($"could not start the daemon: {error}");
                }
            }

            mayStartDaemon = false;

            if (socket is null)
            {
                if (!reportedDisconnected)
                {
                    reportedDisconnected = true;
                    ConnectedChanged?.Invoke(false);
                }
                await Task.Delay(RetryMs, token).ConfigureAwait(false);
                continue;
            }

            try
            {
                await SubscribeAsync(socket, () => reportedDisconnected = false, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                // The daemon went away mid-stream. Not an error to show: the
                // window reports it as disconnected and comes back by itself.
            }
            finally
            {
                socket.Dispose();
                if (!token.IsCancellationRequested)
                {
                    reportedDisconnected = true;
                    ConnectedChanged?.Invoke(false);
                }
            }

            if (!token.IsCancellationRequested)
                await Task.Delay(RetryMs, token).ConfigureAwait(false);
        }
    }

    private async Task SubscribeAsync(Socket socket, Action onConnected, CancellationToken token)
    {
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        await using var writer = new StreamWriter(stream, Utf8NoBom, leaveOpen: true) { AutoFlush = true };

        try
        {
            await _subWriteGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // hello, carried on the subscribe request itself — see Request.ClientKind.
                await writer.WriteLineAsync(Protocol.Encode(new Request
                {
                    Verb = RequestVerb.Subscribe,
                    ClientKind = Request.ClientKindUi,
                    ClientPid = Environment.ProcessId,
                    UiFocused = _uiFocused,
                }).AsMemory(), token).ConfigureAwait(false);
                _subWriter = writer;
            }
            finally
            {
                try { _subWriteGate.Release(); } catch (ObjectDisposedException) { }
            }

            // The snapshot is the first line, not a second call. A client that
            // called status and then subscribed would miss every event in between,
            // which at three to four boundaries a second is a highlight that starts
            // out wrong.
            string? first = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (first is null) return;

            var response = Protocol.TryDecode<Response>(first);
            if (response?.Status is not { } snapshot) return;

            onConnected();
            ConnectedChanged?.Invoke(true);
            Snapshotted?.Invoke(snapshot);

            while (!token.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (line is null) return;                       // daemon went away

                if (Protocol.TryDecode<SessionEvent>(line) is { } evt)
                    Received?.Invoke(evt);
            }
        }
        finally
        {
            // Clear _subWriter under _subWriteGate BEFORE writer.DisposeAsync() runs so
            // PushFocusUpdateAsync can never race disposal of the writer.
            if (!_disposed)
            {
                try
                {
                    await _subWriteGate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (ReferenceEquals(_subWriter, writer))
                            _subWriter = null;
                    }
                    finally
                    {
                        try { _subWriteGate.Release(); } catch (ObjectDisposedException) { }
                    }
                }
                catch (ObjectDisposedException)
                {
                    _subWriter = null;
                }
            }
            else
            {
                _subWriter = null;
            }
        }
    }

    /// <summary>
    /// Send one verb and read one reply, on a connection of its own — the same
    /// shape <c>vst-ctl</c> uses, for the same reason: a request is not a
    /// session, and multiplexing it onto the subscription would put a reply in
    /// the middle of the event stream.
    /// </summary>
    /// <returns>The daemon's reply, or null when there is no daemon to ask.</returns>
    public async Task<Response?> SendAsync(Request request, CancellationToken token = default)
    {
        if (_send is not null) return await _send(request, token);
        if (_isFake) return null;

        using Socket? socket = await ConnectAsync(token).ConfigureAwait(false);
        if (socket is null) return null;

        // A daemon that exits between the write and the read is "no daemon to
        // ask", as the contract above says. Callers are async-void handlers, where
        // an escaping IOException ends the process (review item 25).
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(SendTimeout);
        try
        {
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            await using var writer = new StreamWriter(stream, Utf8NoBom, leaveOpen: true) { AutoFlush = true };

            await writer.WriteLineAsync(Protocol.Encode(request).AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            string? line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);

            return line is null ? null : Protocol.TryDecode<Response>(line);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Send one verb that answers more than once — <c>benchmark</c> and
    /// <c>voice install</c> — reporting each intermediate reply and returning the
    /// last.
    ///
    /// <para><b>Why this exists rather than a longer timeout on
    /// <see cref="SendAsync"/>.</b> A sweep is about a minute of the daemon being
    /// deliberately busy, and a control that goes grey for a minute is
    /// indistinguishable from one that has hung. The progress replies are the
    /// difference, and they are already on the wire — <c>vst-ctl benchmark</c>
    /// reads exactly the same stream.</para>
    ///
    /// <para><paramref name="onReply"/> is invoked on a background thread; an
    /// Avalonia caller must marshal it. Returns null when there is no daemon, or
    /// when it closed the connection before answering.</para>
    /// </summary>
    public async Task<Response?> SendStreamingAsync(
        Request request, Action<Response> onReply, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(onReply);
        if (_stream is not null) return await _stream(request, onReply, token);
        if (_isFake) return null;

        using Socket? socket = await ConnectAsync(token).ConfigureAwait(false);
        if (socket is null) return null;

        using var cancelReg = token.Register(static state =>
        {
            var sock = (Socket)state!;
            try { sock.Shutdown(SocketShutdown.Both); } catch { }
            try { sock.Dispose(); } catch { }
        }, socket);

        try
        {
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            await using var writer = new StreamWriter(stream, Utf8NoBom, leaveOpen: true) { AutoFlush = true };

            await writer.WriteLineAsync(Protocol.Encode(request).AsMemory(), token).ConfigureAwait(false);

            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (Protocol.TryDecode<Response>(line) is not { } reply) continue;

                // Progress replies carry a row, a step update, or a byte count, and
                // nothing else; the final one carries the payload, or a failure.
                if (reply.Progress is not null
                    || reply.BenchmarkStep is not null
                    || reply.VoiceProgress is not null
                    || reply.UpdateProgress is not null)
                {
                    onReply(reply);
                    continue;
                }

                return reply;
            }

            if (token.IsCancellationRequested)
                throw new OperationCanceledException(token);

            return null;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            if (token.IsCancellationRequested)
                throw new OperationCanceledException(ex.Message, ex, token);
            return null;
        }
    }

    /// <summary>
    /// Open a <c>render</c> and hand back the stream to read, or null when there
    /// is no daemon. The caller reads lines with <see cref="RenderSession.ReadLine"/>
    /// on its own thread and may <see cref="RenderSession.Abort"/> from another —
    /// the read blocks, and aborting the socket is the only thing that wakes it.
    /// </summary>
    public RenderSession? OpenRender(Request request)
    {
        if (_isFake) return _openRender?.Invoke(request);
        return Task.Run(() => OpenRenderAsync(request)).GetAwaiter().GetResult();
    }

    public async Task<RenderSession?> OpenRenderAsync(Request request, CancellationToken token = default)
    {
        if (_isFake) return _openRender?.Invoke(request);

        Socket? socket = await ConnectAsync(token).ConfigureAwait(false);
        if (socket is null) return null;

        NetworkStream? stream = null;
        StreamReader? reader = null;
        try
        {
            stream = new NetworkStream(socket, ownsSocket: false);
            reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            using var writer = new StreamWriter(stream, Utf8NoBom, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(Protocol.Encode(request).AsMemory(), token).ConfigureAwait(false);
            return new RenderSession(socket, stream, reader);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            reader?.Dispose();
            stream?.Dispose();
            socket.Dispose();
            return null;
        }
    }

    // ------------------------------------------------------------- connecting

    private static async Task<Socket?> ConnectAsync(CancellationToken token = default)
    {
        string path = Protocol.SocketPath();
        // An abstract name (a snap's) is not a file; a refused connect says the same thing.
        if (!Protocol.IsAbstract(path) && !File.Exists(path)) return null;

        var endpoint = Protocol.EndPoint(path);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(endpoint, token).ConfigureAwait(false);
                return socket;
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                throw;
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                // Refused means no daemon is listening; retrying will not help here.
                if (ex.SocketErrorCode == SocketError.ConnectionRefused || attempt == 2)
                    return null;
                await Task.Delay((attempt + 1) * 10, token).ConfigureAwait(false);
            }
        }
        return null;
    }

    private static async Task<Socket?> WaitForDaemonAsync(TimeSpan budget, CancellationToken token)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < budget && !token.IsCancellationRequested)
        {
            if (await ConnectAsync(token).ConfigureAwait(false) is { } socket) return socket;
            await Task.Delay(50, token).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>
    /// Start the daemon beside this executable. Same rule as <c>vst-ctl</c>'s
    /// auto-start, deliberately: the tarball ships both binaries in one
    /// directory, so any other guess describes a layout this product does not
    /// produce.
    /// </summary>
    /// <summary>
    /// Start the daemon now, for the window's "Start it now". Null on success;
    /// the run loop connects once the socket answers.
    /// </summary>
    public static string? StartDaemon() => TryStartDaemon(out string error) ? null : error;

    /// <summary>
    /// Resolve the executable and arguments used to launch the daemon.
    ///
    /// <para>Inside an AppImage (<c>$APPIMAGE</c> set), the daemon MUST be started
    /// through <c>&lt;AppImage&gt; daemon</c> rather than the binary inside the UI's
    /// own <c>/tmp/.mount_*</c> FUSE mount. Otherwise closing the UI window unmounts
    /// the squashfs backing the daemon's mapped shared libraries (<c>libonnxruntime.so</c>),
    /// killing the daemon with <c>SIGBUS</c>.</para>
    /// </summary>
    internal static (string FileName, IReadOnlyList<string> Arguments, string? Error) ResolveDaemonCommand(
        string? overrideExe,
        string? appImageEnv,
        string baseDir,
        FlatpakPeer? flatpak,
        Func<string, bool> fileExists,
        string? appDirEnv = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideExe))
        {
            string exe = overrideExe.Trim();
            return fileExists(exe)
                ? (exe, [], null)
                : ("", [], $"{exe} not found (set VST_DAEMON to override)");
        }

        if (!string.IsNullOrWhiteSpace(appImageEnv))
        {
            try
            {
                bool insideAppDir = true;
                if (!string.IsNullOrWhiteSpace(appDirEnv) && !string.IsNullOrWhiteSpace(baseDir))
                {
                    string appDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirEnv.Trim()));
                    string cleanBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir));
                    insideAppDir = string.Equals(cleanBase, appDir, StringComparison.Ordinal)
                        || cleanBase.StartsWith(appDir + "/", StringComparison.Ordinal);
                }

                string img = Path.GetFullPath(appImageEnv.Trim());
                if (insideAppDir && fileExists(img))
                    return (img, ["daemon"], null);
            }
            catch { /* ignore malformed APPIMAGE and fall back to sibling binary */ }
        }

        string sibling = Path.Combine(baseDir, "vibesupertonicd");
        if (!fileExists(sibling))
            return ("", [], $"{sibling} not found (set VST_DAEMON to override)");

        var (fileName, arguments) = DaemonLaunch.Plan(sibling, [], flatpak);
        return (fileName, arguments, null);
    }

    private static bool TryStartDaemon(out string error)
    {
        var (fileName, arguments, resolveError) = ResolveDaemonCommand(
            Environment.GetEnvironmentVariable("VST_DAEMON"),
            Environment.GetEnvironmentVariable("APPIMAGE"),
            AppContext.BaseDirectory,
            FlatpakPeer.Current,
            File.Exists,
            Environment.GetEnvironmentVariable("APPDIR"));

        if (resolveError is not null)
        {
            error = resolveError;
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                // The daemon outlives this window. Its output is discarded
                // rather than captured, because a reader that stopped reading
                // would block the daemon's stderr once the pipe filled — a hang
                // hours later with no apparent cause. It has its own log.
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            foreach (string argument in arguments) psi.ArgumentList.Add(argument);

            var proc = Process.Start(psi);
            if (proc is null) { error = "Process.Start returned null"; return false; }

            proc.EnableRaisingEvents = true;
            proc.OutputDataReceived += (_, _) => { };
            proc.ErrorDataReceived += (_, _) => { };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            int disposed = 0;
            void DisposeOnce()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                {
                    try { proc.Dispose(); } catch { }
                }
            }
            proc.Exited += (_, _) => DisposeOnce();
            if (proc.HasExited) DisposeOnce();

            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }
}

/// <summary>One render in flight: the socket, and the lines coming back on it.</summary>
public sealed class RenderSession(Socket socket, NetworkStream stream, StreamReader reader) : IDisposable
{
    /// <summary>The next reply line, or null when the daemon went away or the session was aborted.</summary>
    public string? ReadLine()
    {
        try { return reader.ReadLine(); }
        catch (IOException) { return null; }
        catch (ObjectDisposedException) { return null; }
    }

    /// <summary>Wakes a blocked <see cref="ReadLine"/>; the daemon sees the close and stops synthesising.</summary>
    public void Abort()
    {
        try { socket.Shutdown(SocketShutdown.Both); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        reader.Dispose();
        stream.Dispose();
        socket.Dispose();
    }
}
