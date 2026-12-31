using Tmds.DBus.Protocol;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Owns ONE lazily connected <see cref="Connection"/> on the D-Bus session bus,
/// shared across <see cref="Tray.TrayIcon"/>, <see cref="Tray.MprisController"/>,
/// <see cref="PortalShortcuts"/>, <see cref="PortalCopyKey"/>, and
/// <see cref="PortalBackground"/> so the daemon holds 1 D-Bus socket and 1
/// reader thread instead of 5–6.
///
/// <para>Components MUST NOT dispose the shared <see cref="Connection"/>; only
/// <see cref="Dispose"/> closes it at daemon shutdown.</para>
/// </summary>
internal sealed class DbusSessionHub : IDisposable
{
    private readonly Action<string> _log;
    private readonly string? _busAddressOverride;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly object _gate = new();

    private Connection? _connection;
    private int _connectCount;
    private bool _disposed;

    public DbusSessionHub(Action<string>? log = null, string? busAddress = null)
    {
        _log = log ?? (_ => { });
        _busAddressOverride = busAddress;
    }

    public event Action<Connection>? Reconnected;
    public event Action<Exception?>? Disconnected;

    internal int ConnectionCreateCount => Volatile.Read(ref _connectCount);

    public string? BusAddress =>
        _busAddressOverride ?? Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");

    public async Task<Connection?> GetConnectionAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_disposed) return null;
            if (_connection is { } existing)
                return existing;
        }

        string? address = BusAddress;
        if (string.IsNullOrEmpty(address))
            return null;

        try
        {
            await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        try
        {
            lock (_gate)
            {
                if (_disposed) return null;
                if (_connection is { } raced)
                    return raced;
            }

            address = BusAddress;
            if (string.IsNullOrEmpty(address))
                return null;

            var conn = new Connection(address);
            bool keep = false;
            bool isReconnect = false;
            try
            {
                var connectTask = conn.ConnectAsync().AsTask();
                _ = connectTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                await connectTask.WaitAsync(ct).ConfigureAwait(false);

                lock (_gate)
                {
                    if (_disposed || ct.IsCancellationRequested)
                        return null;

                    _connection = conn;
                    int count = Interlocked.Increment(ref _connectCount);
                    isReconnect = count > 1;
                    keep = true;
                }
            }
            finally
            {
                if (!keep)
                    try { conn.Dispose(); } catch { }
            }

            WatchDisconnect(conn);
            if (isReconnect)
            {
                try { Reconnected?.Invoke(conn); }
                catch (Exception ex) { _log($"dbus hub: reconnect handler failed: {ex.GetType().Name}: {ex.Message}"); }
            }

            return conn;
        }
        finally
        {
            try { _connectGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public void InvalidateConnection(Connection? failed)
    {
        if (failed is null) return;

        Connection? toDispose = null;
        lock (_gate)
        {
            if (ReferenceEquals(_connection, failed))
            {
                _connection = null;
                toDispose = failed;
            }
        }
        if (toDispose is not null)
        {
            try { toDispose.Dispose(); } catch { }
        }
    }

    private void WatchDisconnect(Connection conn)
    {
        _ = conn.DisconnectedAsync().ContinueWith(t =>
        {
            Exception? reason = t.Status switch
            {
                TaskStatus.RanToCompletion => t.Result,
                TaskStatus.Faulted => t.Exception?.GetBaseException(),
                _ => null,
            };

            bool wasCurrent;
            bool disposed;
            lock (_gate)
            {
                disposed = _disposed;
                wasCurrent = ReferenceEquals(_connection, conn);
                if (wasCurrent)
                    _connection = null;
            }

            if (wasCurrent)
            {
                try { conn.Dispose(); } catch { }
            }

            if (!disposed && wasCurrent)
            {
                try { Disconnected?.Invoke(reason); }
                catch (Exception ex) { _log($"dbus hub: disconnect handler failed: {ex.GetType().Name}: {ex.Message}"); }
            }
        }, TaskScheduler.Default);
    }

    public void Dispose()
    {
        Connection? conn;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            conn = _connection;
            _connection = null;
        }
        if (conn is not null)
        {
            try { conn.Dispose(); } catch { }
        }
        if (_connectGate.Wait(TimeSpan.FromMilliseconds(250)))
        {
            try { _connectGate.Dispose(); } catch { }
        }
    }
}
