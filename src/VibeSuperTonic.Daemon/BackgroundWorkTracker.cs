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
    /// Wait until every tracked background task (including any follow-up task queued
    /// while waiting) finishes, or until <paramref name="timeout"/> elapses.
    /// </summary>
    public bool Drain(TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + Math.Max(0, (long)timeout.TotalMilliseconds);
        while (true)
        {
            Task[] snapshot;
            lock (_gate)
            {
                if (_pending.Count == 0) return true;
                snapshot = _pending.ToArray();
            }

            long remainingMs = deadline - Environment.TickCount64;
            if (remainingMs <= 0)
            {
                lock (_gate) return _pending.Count == 0;
            }

            try
            {
                if (!Task.WaitAll(snapshot, (int)Math.Min(remainingMs, int.MaxValue)))
                    return false;
            }
            catch (AggregateException)
            {
                // Callers catch/log inside their work delegate; keep draining any remaining tasks.
            }
        }
    }
}
