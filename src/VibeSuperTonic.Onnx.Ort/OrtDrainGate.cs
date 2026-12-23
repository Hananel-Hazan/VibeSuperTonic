using Microsoft.ML.OnnxRuntime;

namespace VibeSuperTonic.Onnx.Ort;

/// <summary>
/// Shared thread-safe lifecycle gate for ONNX Runtime synthesizers
/// (<see cref="OrtSynthesizer"/> and <see cref="PiperSynthesizer"/>).
///
/// <para>Prevents native use-after-free by tracking in-flight inference calls
/// under a single lock and draining them before releasing native sessions on
/// <see cref="Dispose"/>. Also handles <see cref="RunOptions.Terminate"/>
/// cancellation wiring and ORT cancellation exception translation.</para>
/// </summary>
internal sealed class OrtDrainGate
{
    internal static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly ManualResetEventSlim _drained = new(initialState: true);
    private bool _disposed;
    private int _inFlight;
    private int _nativeDisposals;

    internal object SyncRoot => _gate;
    internal TimeSpan DrainTimeout { get; set; } = DefaultDrainTimeout;
    internal int NativeDisposals => Volatile.Read(ref _nativeDisposals);
    internal bool IsDisposed => Volatile.Read(ref _disposed);
    internal bool IsDisposedLocked => _disposed;

    internal T AcquireForCall<T>(object owner, Func<T> acquireLocked)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, owner);
            T state = acquireLocked();
            if (_inFlight++ == 0) _drained.Reset();
            return state;
        }
    }

    internal void ReleaseAfterCall()
    {
        lock (_gate)
        {
            if (--_inFlight == 0) _drained.Set();
        }
    }

    internal static (RunOptions Options, CancellationTokenRegistration Registration) CreateRunOptions(
        CancellationToken cancellationToken)
    {
        var runOptions = new RunOptions();
        var registration = cancellationToken.Register(() =>
        {
            try { runOptions.Terminate = true; } catch { /* already disposed; nothing to stop */ }
        });
        return (runOptions, registration);
    }

    internal void Dispose(Func<bool, Action?> detachLocked)
    {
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
