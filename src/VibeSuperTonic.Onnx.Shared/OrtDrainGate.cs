using System.Diagnostics.CodeAnalysis;
using Microsoft.ML.OnnxRuntime;

namespace VibeSuperTonic.Onnx.Shared;

/// <summary>
/// Shared thread-safe lifecycle gate for ONNX Runtime synthesizers across both
/// Linux (<c>VibeSuperTonic.Onnx.Ort</c>) and Windows (<c>VibeSuperTonic.Engine</c>).
///
/// <para>Prevents native use-after-free by tracking in-flight inference calls
/// under a single lock and draining them before releasing native sessions on
/// <see cref="Dispose"/>. Also handles <see cref="RunOptions.Terminate"/>
/// cancellation wiring.</para>
/// </summary>
public sealed class OrtDrainGate
{
    public static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly ManualResetEventSlim _drained = new(initialState: true);
    private bool _disposed;
    private int _inFlight;
    private int _nativeDisposals;

    public object SyncRoot => _gate;
    public TimeSpan DrainTimeout { get; set; } = DefaultDrainTimeout;
    public int NativeDisposals => Volatile.Read(ref _nativeDisposals);
    public bool IsDisposed => Volatile.Read(ref _disposed);
    public bool IsDisposedLocked => _disposed;
    internal bool HasInFlightLocked => _inFlight > 0;

    public T AcquireForCall<T>(object owner, Func<T> acquireLocked)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(acquireLocked);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, owner);
            T state = acquireLocked();
            if (_inFlight++ == 0) _drained.Reset();
            return state;
        }
    }

    internal bool TryAcquireForCall<T>(
        object owner,
        Func<T?> tryAcquireLocked,
        [NotNullWhen(true)] out T? state) where T : class
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(tryAcquireLocked);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, owner);
            state = tryAcquireLocked();
            if (state is null) return false;
            if (_inFlight++ == 0) _drained.Reset();
            return true;
        }
    }

    public void ReleaseAfterCall()
    {
        lock (_gate)
        {
            if (--_inFlight == 0) _drained.Set();
        }
    }

    /// <summary>Optional test seam invoked inside <see cref="CreateRunOptions"/> to simulate failures.</summary>
    internal static Action? CreateRunOptionsHookForTest { get; set; }

    public static (RunOptions Options, CancellationTokenRegistration Registration) CreateRunOptions(
        CancellationToken cancellationToken)
    {
        CreateRunOptionsHookForTest?.Invoke();
        var runOptions = new RunOptions();
        try
        {
            var registration = cancellationToken.Register(() =>
            {
                try { runOptions.Terminate = true; } catch { /* already disposed; nothing to stop */ }
            });
            return (runOptions, registration);
        }
        catch
        {
            runOptions.Dispose();
            throw;
        }
    }

    public void Dispose(Func<bool, Action?> detachLocked)
    {
        ArgumentNullException.ThrowIfNull(detachLocked);

        lock (_gate)
        {
            if (_disposed) return;
            Volatile.Write(ref _disposed, true);
        }

        // Outside the lock: an in-flight render needs _gate to decrement.
        bool drained = _drained.Wait(DrainTimeout);

        Action? disposeNative;
        lock (_gate)
        {
            disposeNative = detachLocked(drained);
        }

        // Only safe to release once nothing can still run native inference or call
        // Set() on _drained. On the timeout path a straggler may yet touch both,
        // so they are deliberately leaked — leaking beats a native use-after-free.
        if (drained)
        {
            if (disposeNative is not null)
            {
                disposeNative();
                Interlocked.Increment(ref _nativeDisposals);
            }
            _drained.Dispose();
        }
    }
}
