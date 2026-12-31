using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using VibeSuperTonic.Core.Ipc;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Unix-domain control socket lifecycle, accept loop, bounded line framing,
/// and per-connection request dispatch.
/// </summary>
internal sealed class IpcListener : IDisposable
{
    internal const int DefaultMaxRequestChars = 16 * 1024 * 1024;
    internal const int MaxSubscriberLineChars = 4096;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(200);

    private readonly EventBroadcaster _events;
    private readonly Func<Request, Response> _handleRequest;
    private readonly Func<StreamWriter, Stream, Request, CancellationToken, Task> _handleRender;
    private readonly Func<StreamWriter, Request, CancellationToken, Task> _handleBenchmark;
    private readonly Func<StreamWriter, Request, CancellationToken, Task> _handleVoiceInstall;
    private readonly Func<StreamWriter, Request, CancellationToken, Task> _handleVoiceClone;
    private readonly Func<Request, CancellationToken, Task<Response>> _handleUpdateCheck;
    private readonly Func<StreamWriter, Request, CancellationToken, Task> _handleUpdateApply;
    private readonly Func<Func<string?, Task<Response>>?> _getShortcutsConfigure;
    private readonly Func<StatusPayload> _getSnapshot;
    private readonly Func<string?> _getSteppedAsidePath;
    private readonly Action<CancellationToken>? _startWatchers;
    private readonly Func<IReadOnlyList<Task>>? _getDrainTasks;
    private readonly Action _onShutdownRequested;
    private readonly Action<string> _log;

    private CancellationTokenSource? _stopping;
    private Socket? _listener;
    private string? _boundPath;
    private bool _abstractSocket;

    public IpcListener(
        EventBroadcaster events,
        Func<Request, Response> handleRequest,
        Func<StreamWriter, Stream, Request, CancellationToken, Task> handleRender,
        Func<StreamWriter, Request, CancellationToken, Task> handleBenchmark,
        Func<StreamWriter, Request, CancellationToken, Task> handleVoiceInstall,
        Func<StreamWriter, Request, CancellationToken, Task> handleVoiceClone,
        Func<Request, CancellationToken, Task<Response>> handleUpdateCheck,
        Func<StreamWriter, Request, CancellationToken, Task> handleUpdateApply,
        Func<Func<string?, Task<Response>>?> getShortcutsConfigure,
        Func<StatusPayload> getSnapshot,
        Func<string?> getSteppedAsidePath,
        Action onShutdownRequested,
        Action<string> log,
        Action<CancellationToken>? startWatchers = null,
        Func<IReadOnlyList<Task>>? getDrainTasks = null)
    {
        _events = events;
        _handleRequest = handleRequest;
        _handleRender = handleRender;
        _handleBenchmark = handleBenchmark;
        _handleVoiceInstall = handleVoiceInstall;
        _handleVoiceClone = handleVoiceClone;
        _handleUpdateCheck = handleUpdateCheck;
        _handleUpdateApply = handleUpdateApply;
        _getShortcutsConfigure = getShortcutsConfigure;
        _getSnapshot = getSnapshot;
        _getSteppedAsidePath = getSteppedAsidePath;
        _onShutdownRequested = onShutdownRequested;
        _log = log;
        _startWatchers = startWatchers;
        _getDrainTasks = getDrainTasks;
    }

    internal int MaxRequestChars { get; set; } = DefaultMaxRequestChars;
    public ClientDisplay ClientDisplay { get; } = new();

    internal Func<Socket, CancellationToken, ValueTask<Socket>> Accept { get; set; } =
        static (listener, token) => listener.AcceptAsync(token);

    public void Bind()
    {
        if (_listener is not null) return;

        string path = Protocol.SocketPath();
        _abstractSocket = Protocol.IsAbstract(path);
        if (!_abstractSocket)
        {
            string dir = Path.GetDirectoryName(path)!;
            try
            {
                Directory.CreateDirectory(dir);
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (UnauthorizedAccessException ex)
            {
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

        _log($"listening on {path}");
    }

    public async Task RunAsync(CancellationToken token)
    {
        Bind();
        var listener = _listener!;

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        _stopping = stopping;
        var serving = stopping.Token;
        _startWatchers?.Invoke(serving);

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
                    if (acceptFailures++ % 100 == 0)
                        _log($"accept failed ({ex.SocketErrorCode}: {ex.Message}); still listening" +
                             (acceptFailures > 1 ? $", {acceptFailures} failures in a row" : ""));
                    try { await Task.Delay(AcceptRetryDelay, serving); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                if (_abstractSocket && !PeerCredentials.IsSameUser(client))
                {
                    _log($"refused a connection from uid {PeerCredentials.PeerUid(client)?.ToString() ?? "unknown"}: " +
                         "only this daemon's own user may control it");
                    client.Dispose();
                    continue;
                }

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
            if (!_abstractSocket && boundPath is not null)
                try { File.Delete(boundPath); } catch { /* going away anyway */ }

            var extraDrain = _getDrainTasks?.Invoke();
            var remaining = extraDrain is { Count: > 0 }
                ? activeClients.Keys.Concat(extraDrain).ToArray()
                : activeClients.Keys.ToArray();
            if (remaining.Length > 0)
            {
                try { await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch { /* bounded shutdown drain */ }
            }
        }
    }

    internal void RequestShutdown()
    {
        _onShutdownRequested();
        try { _stopping?.Cancel(); }
        catch (ObjectDisposedException) { /* already on the way out */ }
    }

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
            File.Delete(path);
        }
        catch (SocketException ex)
        {
            throw new IOException(
                $"could not determine whether a daemon is listening on {path} " +
                $"({ex.SocketErrorCode}). Refusing to start rather than risk " +
                "unlinking a live daemon's socket.", ex);
        }
    }

    private async Task ServeAsync(Socket client, CancellationToken token)
    {
        Guid id = Guid.NewGuid();
        try
        {
            using var _ = client;
            await using var stream = new NetworkStream(client, ownsSocket: false);
            // detectEncodingFromByteOrderMarks: false prevents 0xFF 0xFE from switching to UTF-16LE.
            using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: false);
            var bounded = new BoundedLineReader(reader);
            using var writer = new StreamWriter(stream, Utf8NoBom, leaveOpen: true) { AutoFlush = true };

            while (!token.IsCancellationRequested)
            {
                var (line, eof, tooLong) = await bounded.ReadLineAsync(MaxRequestChars, token);
                if (eof) break;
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
                    await _events.ServeSubscriberAsync(id, writer, bounded, MaxSubscriberLineChars, request, _getSnapshot, token);
                    break;
                }

                if (request.Verb == RequestVerb.Benchmark)
                {
                    if (await RunBenchmarkWithDisconnectMonitorAsync(client, writer, request, token))
                        break;
                    continue;
                }

                if (request.Verb == RequestVerb.Render)
                {
                    if (_getSteppedAsidePath() is { } note && File.Exists(note))
                    {
                        try { File.Delete(note); _log("update: the screen reader is speaking through VibeSuperTonic again"); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                    if (request.BinaryAudio == true)
                        await writer.FlushAsync(token);
                    await _handleRender(writer, stream, request, token);
                    if (request.BinaryAudio == true)
                        break;
                    continue;
                }

                if (request.Verb == RequestVerb.VoiceInstall)
                {
                    await _handleVoiceInstall(writer, request, token);
                    continue;
                }

                if (request.Verb == RequestVerb.VoiceClone)
                {
                    await _handleVoiceClone(writer, request, token);
                    continue;
                }

                if (request.Verb == RequestVerb.Shutdown)
                {
                    await WriteAsync(writer, Response.Success());
                    _log("shutdown requested");
                    RequestShutdown();
                    break;
                }

                if (request.Verb == RequestVerb.ShortcutsConfigure)
                {
                    var reply = _getShortcutsConfigure() is { } handler
                        ? await handler(request.Text)
                        : Response.Fail("global shortcuts integration is not active on this daemon");
                    await WriteAsync(writer, reply);
                    continue;
                }

                if (request.Verb == RequestVerb.UpdateCheck)
                {
                    await WriteAsync(writer, await _handleUpdateCheck(request, token));
                    continue;
                }

                if (request.Verb == RequestVerb.UpdateApply)
                {
                    await _handleUpdateApply(writer, request, token);
                    continue;
                }

                await WriteAsync(writer, _handleRequest(request));
            }
        }
        catch (IOException) { /* client vanished mid-write */ }
        catch (OperationCanceledException) { /* shutting down */ }
        catch (Exception ex) { _log($"connection error: {ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            _events.RemoveSubscriber(id);
        }
    }

    private async Task<bool> RunBenchmarkWithDisconnectMonitorAsync(
        Socket client, StreamWriter writer, Request request, CancellationToken token)
    {
        if (writer.BaseStream is not NetworkStream)
        {
            await _handleBenchmark(writer, request, token);
            return false;
        }

        using var disconnectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var stopMonitorCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var monitorTask = BenchmarkService.MonitorClientDisconnectAsync(client, disconnectCts, stopMonitorCts.Token);
        bool clientDisconnected;
        try
        {
            await _handleBenchmark(writer, request, disconnectCts.Token);
            clientDisconnected = disconnectCts.IsCancellationRequested || BenchmarkService.IsSocketDisconnected(client);
        }
        finally
        {
            try { stopMonitorCts.Cancel(); } catch (ObjectDisposedException) { }
            try { await monitorTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        return clientDisconnected;
    }

    internal static async Task WriteAsync(StreamWriter writer, Response response) =>
        await writer.WriteLineAsync(Protocol.Encode(response));

    internal static void WriteLocked(StreamWriter writer, object gate, Response response)
    {
        lock (gate)
        {
            try { writer.WriteLine(Protocol.Encode(response)); }
            catch (IOException) { /* client went away */ }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        _listener?.Dispose();
        _listener = null;
    }

    /// <summary>
    /// Reads newline-delimited frames with a hard character ceiling per line (#59)
    /// while keeping pipelined lines buffered across calls on persistent sockets.
    /// </summary>
    internal sealed class BoundedLineReader(StreamReader reader)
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
