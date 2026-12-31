using System.Collections.Concurrent;
using System.Threading.Channels;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Manages <c>subscribe</c> connections, bounded per-subscriber event pumps,
/// UI attachment/focus tracking, and gapless snapshot+event delivery.
/// </summary>
internal sealed class EventBroadcaster
{
    private readonly ConcurrentDictionary<Guid, Subscriber> _subscribers = new();
    private readonly Action<SessionEvent>? _onBeforeBroadcast;
    private readonly Action<string> _log;

    public EventBroadcaster(Action<string> log, Action<SessionEvent>? onBeforeBroadcast = null)
    {
        _log = log;
        _onBeforeBroadcast = onBeforeBroadcast;
    }

    public event Action? UiAttachedChanged;

    public bool UiAttached =>
        _subscribers.Values.Any(s => s.Kind == Request.ClientKindUi);

    public bool IsOwnUiPid(int pid) =>
        pid > 0 && _subscribers.Values.Any(s => s.Kind == Request.ClientKindUi && s.Pid == pid);

    public bool UiFocused =>
        _subscribers.Values.Any(s => s.Kind == Request.ClientKindUi && s.UiFocused);

    public async Task ServeSubscriberAsync(
        Guid id,
        StreamWriter writer,
        IpcListener.BoundedLineReader bounded,
        int maxSubscriberLineChars,
        Request request,
        Func<StatusPayload> snapshotProvider,
        CancellationToken token)
    {
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(token);
        var subscriber = new Subscriber
        {
            Writer = writer,
            Kind = request.ClientKind,
            Pid = request.ClientPid,
            UiFocused = request.ClientKind == Request.ClientKindUi && request.UiFocused == true,
            Abort = abort,
        };

        // Registering and queuing the snapshot under subscriber.Lock guarantees
        // concurrent events queue behind the snapshot instead of being missed.
        lock (subscriber.Lock)
        {
            _subscribers[id] = subscriber;
            subscriber.Queue.Writer.TryWrite(Protocol.Encode(
                new Response { Ok = true, Status = snapshotProvider() }));
        }

        if (subscriber.Kind is { } kind)
        {
            _log($"{kind} attached (pid {subscriber.Pid?.ToString() ?? "unknown"})");
            if (kind == Request.ClientKindUi) UiAttachedChanged?.Invoke();
        }

        var pump = PumpAsync(subscriber);
        try
        {
            while (!abort.Token.IsCancellationRequested)
            {
                var (subLine, subEof, subTooLong) = await bounded.ReadLineAsync(maxSubscriberLineChars, abort.Token);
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
    }

    public bool RemoveSubscriber(Guid id, Subscriber? expected = null, string? droppedReason = null)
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
            _log(droppedReason is null
                ? $"{kind} detached (pid {gone.Pid?.ToString() ?? "unknown"})"
                : $"{kind} dropped: {droppedReason}");
            if (kind == Request.ClientKindUi) UiAttachedChanged?.Invoke();
        }

        return true;
    }

    public void OnSessionEvent(SessionEvent e)
    {
        _onBeforeBroadcast?.Invoke(e);

        if (_subscribers.IsEmpty) return;

        string line = Protocol.Encode(e);
        foreach (var (id, sub) in _subscribers)
        {
            bool queued;
            lock (sub.Lock) queued = sub.Queue.Writer.TryWrite(line);
            if (queued) continue;

            if (RemoveSubscriber(id, sub, $"{Subscriber.QueueLines} events behind"))
            {
                try { sub.Abort.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public void RaiseWindow() =>
        OnSessionEvent(new SessionEvent { Kind = SessionEventKind.WindowRequested });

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
            try { sub.Abort.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    internal sealed class Subscriber
    {
        public const int QueueLines = 1024;

        public required StreamWriter Writer { get; init; }

        public Channel<string> Queue { get; } = Channel.CreateBounded<string>(
            new BoundedChannelOptions(QueueLines) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        public required CancellationTokenSource Abort { get; init; }
        public string? Kind { get; init; }
        public int? Pid { get; init; }
        public volatile bool UiFocused;
        public object Lock { get; } = new();
    }
}
