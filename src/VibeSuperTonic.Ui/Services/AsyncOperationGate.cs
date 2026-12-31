namespace VibeSuperTonic.Ui.Services;

/// <summary>
/// Serializes and cancels superseded async UI refresh/save operations using a
/// monotonic sequence ID paired with a linked <see cref="CancellationTokenSource"/>.
///
/// <para>Protected operations (such as <c>Save</c>, <c>Revert</c>, <c>Use</c>, or
/// <c>Remove</c>) block non-forced background refreshes while in flight so a tab
/// switch cannot overwrite a user-triggered status message.</para>
/// </summary>
public sealed class AsyncOperationGate : IDisposable
{
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private long _seq;
    private long _protectedSeq;
    private bool _disposed;

    public readonly record struct Lease(long Sequence, CancellationToken Token, bool IsProtected);

    /// <summary>
    /// Begin an operation. When <paramref name="force"/> is <c>false</c> and a
    /// protected operation is currently active, returns <c>false</c> without
    /// cancelling the active protected operation.
    /// </summary>
    public bool TryBegin(bool force, out Lease lease, bool protect = false)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                lease = default;
                return false;
            }

            if (!force && !protect && _protectedSeq != 0)
            {
                lease = default;
                return false;
            }

            _seq++;
            long seq = _seq;
            if (protect)
                _protectedSeq = seq;
            else if (force)
                _protectedSeq = 0;

            CancelCurrentLocked();
            _cts = new CancellationTokenSource();
            lease = new Lease(seq, _cts.Token, protect);
            return true;
        }
    }

    /// <summary>
    /// Begin an operation unconditionally, cancelling any prior operation.
    /// </summary>
    public Lease Begin(bool protect = false)
    {
        _ = TryBegin(force: true, out var lease, protect: protect);
        return lease;
    }

    /// <summary>
    /// True if <paramref name="sequence"/> is still the latest issued lease and
    /// the gate has not been disposed.
    /// </summary>
    public bool IsCurrent(long sequence)
    {
        lock (_lock)
            return !_disposed && sequence == _seq;
    }

    public long CurrentSequence
    {
        get
        {
            lock (_lock)
                return _seq;
        }
    }

    /// <summary>
    /// True if a protected operation is currently in flight.
    /// </summary>
    public bool HasActiveProtected
    {
        get
        {
            lock (_lock)
                return !_disposed && _protectedSeq != 0;
        }
    }

    /// <summary>
    /// Release protected status for <paramref name="sequence"/> when its work finishes.
    /// </summary>
    public void EndProtected(long sequence)
    {
        lock (_lock)
        {
            if (_protectedSeq == sequence)
                _protectedSeq = 0;
        }
    }

    /// <summary>
    /// Cancel any currently active operation without advancing to a new one.
    /// </summary>
    public void CancelCurrent()
    {
        lock (_lock)
        {
            _seq++;
            _protectedSeq = 0;
            CancelCurrentLocked();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _protectedSeq = 0;
            CancelCurrentLocked();
        }
    }

    private void CancelCurrentLocked()
    {
        if (_cts is null) return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { _cts.Dispose(); } catch (ObjectDisposedException) { }
        _cts = null;
    }
}
