namespace VibeSuperTonic.Daemon;

/// <summary>
/// Tracks off-gate background tasks (native ORT session disposals, external-model
/// unloads, calibrations, and idle memory trims) so owner <see cref="IDisposable.Dispose"/>
/// calls can drain them with a bounded timeout instead of letting background native
/// teardown outlive shutdown and race process exit handlers.
///
/// <para><b>Lock discipline:</b> uses its own leaf-level <c>_gate</c> that is never held
/// while running user work or waiting, so callers may safely invoke <see cref="Track"/>
/// while holding their own state lock to close any register-vs-dispose race window.</para>
/// </summary>
internal sealed class BackgroundWorkTracker
{
    internal static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly HashSet<Task> _pending = new();

    public int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    public Task Track(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        Task? task = null;
        lock (_gate)
        {
            task = Task.Run(() =>
            {
                try
                {
                    work();
                }
                finally
                {
                    lock (_gate)
                    {
                        if (task is not null)
                            _pending.Remove(task);
                    }
                }
            });
            _pending.Add(task);
        }
        return task;
    }

    /// <summary>
    /// Register an in-flight off-gate operation running on the caller's thread (such as a
    /// cold ONNX session build, startup preload/warmup, or synchronous external unload) so
    /// <see cref="Drain"/> waits for it to finish before owner teardown returns.
    /// </summary>
    public IDisposable EnterScope()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
            _pending.Add(tcs.Task);
        return new Scope(this, tcs);
    }

    private void ExitScope(TaskCompletionSource tcs)
    {
        lock (_gate)
            _pending.Remove(tcs.Task);
        tcs.TrySetResult();
    }

    private sealed class Scope(BackgroundWorkTracker owner, TaskCompletionSource tcs) : IDisposable
    {
        private TaskCompletionSource? _tcs = tcs;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _tcs, null) is { } pending)
                owner.ExitScope(pending);
        }
    }

    /// <summary>
    /// Wait until every tracked background task and active scope (including any follow-up
    /// work queued while waiting) finishes, or until <paramref name="timeout"/> elapses.
    /// </summary>
    public bool Drain(TimeSpan timeout)
    {
        bool infinite = timeout == Timeout.InfiniteTimeSpan;
        long deadline = infinite
            ? long.MaxValue
            : Environment.TickCount64 + Math.Max(0, (long)timeout.TotalMilliseconds);
        while (true)
        {
            Task[] snapshot;
            lock (_gate)
            {
                if (_pending.Count == 0) return true;
                snapshot = _pending.ToArray();
            }

            int waitMs;
            if (infinite)
            {
                waitMs = Timeout.Infinite;
            }
            else
            {
                long remainingMs = deadline - Environment.TickCount64;
                if (remainingMs <= 0)
                {
                    lock (_gate) return _pending.Count == 0;
                }
                waitMs = (int)Math.Min(remainingMs, int.MaxValue);
            }

            try
            {
                if (!Task.WaitAll(snapshot, waitMs))
                    return false;
            }
            catch (AggregateException)
            {
                // Callers catch/log inside their work delegate; keep draining any remaining tasks.
            }
        }
    }
}
