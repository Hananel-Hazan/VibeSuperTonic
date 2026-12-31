using Microsoft.ML.OnnxRuntime;

namespace VibeSuperTonic.Onnx.Shared;

/// <summary>
/// Thread-safe, lazy, unloadable ONNX session wrapper integrating <see cref="OrtDrainGate"/>
/// with an external <see cref="SemaphoreSlim"/> load gate so multi-second cold session
/// construction never holds <see cref="OrtDrainGate.SyncRoot"/>, concurrent loads serialize
/// cleanly, idle sessions unload cleanly, and concurrent <see cref="Dispose"/> never causes
/// native use-after-free.
/// </summary>
public sealed class UnloadableOnnxSession<T> : IDisposable where T : class, IDisposable
{
    private readonly object _owner;
    private readonly Func<CancellationToken, T> _factory;
    private readonly Action<T>? _onUnloaded;
    private readonly OrtDrainGate _lifecycle = new();
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    private T? _session;
    private int _unloadDisposals;
    private int _loadCount;

    public UnloadableOnnxSession(
        object owner,
        Func<CancellationToken, T> factory,
        Action<T>? onUnloaded = null)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _onUnloaded = onUnloaded;
    }

    /// <summary>
    /// Lock-free volatile read so callers holding their own lock (e.g. engine registries)
    /// never invert lock order with <see cref="TryUnloadWhenIdle"/>.
    /// </summary>
    public bool IsLoaded => !_lifecycle.IsDisposed && Volatile.Read(ref _session) is not null;

    public bool IsDisposed => _lifecycle.IsDisposed;

    public int NativeDisposals => Volatile.Read(ref _unloadDisposals) + _lifecycle.NativeDisposals;

    internal int LoadCount => Volatile.Read(ref _loadCount);

    public TimeSpan DrainTimeout
    {
        get => _lifecycle.DrainTimeout;
        set => _lifecycle.DrainTimeout = value;
    }

    internal Action? BeforeCallForTest { get; set; }

    public Task PreloadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var _ = AcquireLease(cancellationToken);
        }, cancellationToken);
    }

    public TResult RunWithSession<TResult>(
        Func<T, RunOptions, TResult> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();

        using var lease = AcquireLease(cancellationToken);
        var (runOptions, registration) = OrtDrainGate.CreateRunOptions(cancellationToken);
        using var _1 = runOptions;
        using var _2 = registration;

        BeforeCallForTest?.Invoke();
        return action(lease.Session, runOptions);
    }

    internal SessionLease AcquireLease(CancellationToken cancellationToken = default)
    {
        if (_lifecycle.TryAcquireForCall(_owner, () => _session, out var fast))
            return new SessionLease(_lifecycle, fast);

        _loadGate.Wait(cancellationToken);
        try
        {
            if (_lifecycle.TryAcquireForCall(_owner, () => _session, out var raced))
                return new SessionLease(_lifecycle, raced);

            T created = _factory(cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                created.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }

            try
            {
                T acquired = _lifecycle.AcquireForCall(_owner, () =>
                {
                    Volatile.Write(ref _session, created);
                    Interlocked.Increment(ref _loadCount);
                    return created;
                });
                return new SessionLease(_lifecycle, acquired);
            }
            catch
            {
                created.Dispose();
                throw;
            }
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public bool TryUnloadWhenIdle(Func<bool>? canUnload = null)
    {
        T? detached;
        lock (_lifecycle.SyncRoot)
        {
            if (_lifecycle.IsDisposedLocked || _session is null || _lifecycle.HasInFlightLocked)
                return false;
            if (canUnload is not null && !canUnload())
                return false;

            detached = _session;
            Volatile.Write(ref _session, null);
        }

        try
        {
            _onUnloaded?.Invoke(detached);
        }
        finally
        {
            detached.Dispose();
            Interlocked.Increment(ref _unloadDisposals);
        }
        return true;
    }

    public void Dispose() =>
        _lifecycle.Dispose(_ =>
        {
            T? session = _session;
            Volatile.Write(ref _session, null);
            if (session is null)
                return null;

            return () =>
            {
                try { _onUnloaded?.Invoke(session); }
                finally { session.Dispose(); }
            };
        });

    internal readonly struct SessionLease : IDisposable
    {
        private readonly OrtDrainGate _gate;
        public T Session { get; }

        internal SessionLease(OrtDrainGate gate, T session)
        {
            _gate = gate;
            Session = session;
        }

        public void Dispose() => _gate.ReleaseAfterCall();
    }
}
