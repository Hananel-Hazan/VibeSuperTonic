using System.Diagnostics;
using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Reports the live <see cref="ExecutionDecision"/> and inter-op thread count a
/// resident synthesizer slot is currently running on, plus optional access to the
/// inner synthesizer (e.g. for Phonon prefix warmup).
/// </summary>
internal interface IExecutionDecisionSource
{
    ExecutionDecision CurrentDecision { get; }
    int InterOpThreads { get; }
    ISynthesizer InnerSynthesizer { get; }
}

/// <summary>
/// Automatic GPU-to-CPU fallback decorator for non-Supertonic engines (Kokoro,
/// Piper, BlueTTS) on Linux.
///
/// <para>Mirrors the safety invariants of <see cref="ProviderSwitchingSynthesizer"/>:
/// if GPU session construction, <see cref="PreloadAsync"/>, <see cref="SampleRate"/>,
/// <see cref="SynthesizeDetailed"/>, or <see cref="SynthesizeStreamAsync"/> (before the
/// first yielded block) throws a provider-plausible exception
/// (<see cref="ProviderSwitchingSynthesizer.CouldBeTheProvider"/>), this wrapper builds
/// a CPU replacement, disposes the dead GPU session off-lock, latches the engine's GPU
/// off via <c>onGpuLatchedOff</c>, and retries the call once on CPU so the user still
/// hears audio instead of silence.</para>
///
/// <para>If the CPU retry fails with the exact same exception type (e.g. a corrupt model
/// file), <c>onGpuUnlatched</c> clears the false GPU latch before rethrowing.</para>
/// </summary>
public sealed class EngineGpuFallbackSynthesizer : IStreamingSynthesizer, IExecutionDecisionSource
{
    private readonly string _engineLabel;
    private readonly Func<string, int, int, ISynthesizer> _build;
    private readonly Func<ExecutionDecision> _cpuFallbackDecision;
    private readonly Action<string> _onGpuLatchedOff;
    private readonly Action _onGpuUnlatched;
    private readonly Action<string> _log;
    private readonly int _interOpThreads;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _rebuildGate = new(1, 1);
    private readonly BackgroundWorkTracker _backgroundDisposals = new();
    private readonly UsageRecorder? _usage;
    private readonly List<ISynthesizer> _retired = [];
    private ISynthesizer _current;
    private ExecutionDecision _decision;
    private int _activeCalls;
    private bool _disposed;

    internal TimeSpan DisposeDrainTimeout { get; set; } = BackgroundWorkTracker.DefaultDrainTimeout;

    public EngineGpuFallbackSynthesizer(
        string engineLabel,
        ExecutionDecision initialDecision,
        int interOpThreads,
        Func<string, int, int, ISynthesizer> build,
        Func<ExecutionDecision> cpuFallbackDecision,
        Action<string> onGpuLatchedOff,
        Action onGpuUnlatched,
        Action<string> log)
        : this(engineLabel, initialDecision, interOpThreads, build, cpuFallbackDecision,
            onGpuLatchedOff, onGpuUnlatched, log, usage: null)
    {
    }

    internal EngineGpuFallbackSynthesizer(
        string engineLabel,
        ExecutionDecision initialDecision,
        int interOpThreads,
        Func<string, int, int, ISynthesizer> build,
        Func<ExecutionDecision> cpuFallbackDecision,
        Action<string> onGpuLatchedOff,
        Action onGpuUnlatched,
        Action<string> log,
        UsageRecorder? usage = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineLabel);
        ArgumentNullException.ThrowIfNull(initialDecision);
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(cpuFallbackDecision);
        ArgumentNullException.ThrowIfNull(onGpuLatchedOff);
        ArgumentNullException.ThrowIfNull(onGpuUnlatched);
        ArgumentNullException.ThrowIfNull(log);

        _engineLabel = engineLabel;
        _interOpThreads = Math.Max(1, interOpThreads);
        _build = build;
        _cpuFallbackDecision = cpuFallbackDecision;
        _onGpuLatchedOff = onGpuLatchedOff;
        _onGpuUnlatched = onGpuUnlatched;
        _log = log;
        _usage = usage;

        _decision = initialDecision;
        try
        {
            _current = _build(initialDecision.Provider, initialDecision.Threads, _interOpThreads);
        }
        catch (Exception ex) when (
            initialDecision.Provider != ExecutionProviders.Cpu
            && ProviderSwitchingSynthesizer.CouldBeTheProvider(ex))
        {
            string summary = ProviderSwitchingSynthesizer.Summarize(ex);
            _onGpuLatchedOff(summary);
            var cpuDecision = _cpuFallbackDecision();
            _log($"inference ({_engineLabel}): {ExecutionProviders.Display(initialDecision.Provider)} " +
                 $"session failed to build ({summary}); falling back to {cpuDecision.Describe()}");
            try
            {
                _current = _build(ExecutionProviders.Cpu, cpuDecision.Threads, _interOpThreads);
                _decision = cpuDecision;
            }
            catch (Exception again) when (again.GetType() == ex.GetType())
            {
                _onGpuUnlatched();
                throw;
            }
        }
    }

    public ExecutionDecision CurrentDecision
    {
        get { lock (_gate) return _decision; }
    }

    public int InterOpThreads => _interOpThreads;

    public ISynthesizer InnerSynthesizer
    {
        get { lock (_gate) return _current; }
    }

    public int SampleRate => WithGpuFallback(static (s, _) => s.SampleRate, CancellationToken.None);

    public short[] Synthesize(
        string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
        SynthesizeDetailed(text, options, cancellationToken).Pcm;

    public SynthesisResult SynthesizeDetailed(
        string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
        SynthesizeDetailedCore(text, options, recordUsage: true, cancellationToken);

    /// <summary>
    /// Run a minimal synthetic warmup inference through <see cref="WithGpuFallback{T}"/>
    /// (so GPU kernel JIT and any broken-GPU CPU fallback happen before the first hotkey press)
    /// without recording cold warmup timings into <c>usage-stats.json</c>.
    /// </summary>
    internal void Warmup(
        string text, SynthesisOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        _ = SynthesizeDetailedCore(text, options, recordUsage: false, cancellationToken);
    }

    private SynthesisResult SynthesizeDetailedCore(
        string text, SynthesisOptions options, bool recordUsage, CancellationToken cancellationToken)
    {
        long started = recordUsage ? Stopwatch.GetTimestamp() : 0;
        bool fellBack = false;
        ExecutionDecision? usedDecision = null;

        var result = WithGpuFallback(
            (s, dec) =>
            {
                usedDecision = dec;
                return s.SynthesizeDetailed(text, options, cancellationToken);
            },
            cancellationToken,
            onFallback: () => fellBack = true);

        if (recordUsage && !fellBack && !cancellationToken.IsCancellationRequested && usedDecision is not null
            && result.SampleRate > 0 && result.Pcm.Length > 0)
        {
            Record(Stopwatch.GetElapsedTime(started), result.Pcm.Length, result.SampleRate, usedDecision);
        }

        return result;
    }

    public bool CanStream(SynthesisOptions options)
    {
        ISynthesizer current;
        lock (_gate)
        {
            if (_disposed) return false;
            _activeCalls++;
            current = _current;
        }
        try
        {
            return current is IStreamingSynthesizer s && s.CanStream(options);
        }
        finally
        {
            EndActiveCall();
        }
    }

    public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
        string text,
        SynthesisOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        BeginActiveCall(out ISynthesizer current, out ExecutionDecision activeDecision);
        string provider = activeDecision.Provider;

        try
        {
            bool fellBack = false;
            Type? gpuFailureType = null;
            bool retriedReplacement = false;

            while (true)
            {
                if (current is not IStreamingSynthesizer streaming || !streaming.CanStream(options))
                {
                    SynthesisResult result;
                    if (!fellBack)
                    {
                        result = SynthesizeDetailed(text, options, cancellationToken);
                    }
                    else
                    {
                        try
                        {
                            result = current.SynthesizeDetailed(text, options, cancellationToken);
                        }
                        catch (Exception again) when (again.GetType() == gpuFailureType)
                        {
                            UnlatchFalseGpuFailure(again);
                            throw;
                        }
                    }
                    yield return new StreamingAudioBlock(result.Pcm, result.SampleRate, IsFinal: true, result.WordTimings);
                    yield break;
                }

                long started = Stopwatch.GetTimestamp();
                long totalSamples = 0;
                int rate = 0;
                bool yieldedAny = false;
                bool shouldRetry = false;
                IAsyncEnumerator<StreamingAudioBlock>? enumerator = null;

                try
                {
                    try
                    {
                        enumerator = streaming.SynthesizeStreamAsync(text, options, cancellationToken)
                            .GetAsyncEnumerator(cancellationToken);
                    }
                    catch (ObjectDisposedException) when (!retriedReplacement && TryGetReplacement(current, out var repl, out var newDec))
                    {
                        current = repl;
                        activeDecision = newDec;
                        provider = newDec.Provider;
                        retriedReplacement = true;
                        shouldRetry = true;
                    }
                    catch (Exception ex) when (
                        !fellBack
                        && provider != ExecutionProviders.Cpu
                        && ex is not OperationCanceledException
                        && !cancellationToken.IsCancellationRequested
                        && ProviderSwitchingSynthesizer.CouldBeTheProvider(ex))
                    {
                        var cpu = FallBackToCpu(ex, provider, out var cpuDecision);
                        if (cpu is null) throw;
                        fellBack = true;
                        gpuFailureType = ex.GetType();
                        current = cpu;
                        if (cpuDecision is not null) activeDecision = cpuDecision;
                        provider = ExecutionProviders.Cpu;
                        shouldRetry = true;
                    }
                    catch (Exception again) when (fellBack && again.GetType() == gpuFailureType)
                    {
                        UnlatchFalseGpuFailure(again);
                        throw;
                    }

                    if (shouldRetry) continue;

                    while (true)
                    {
                        bool hasNext;
                        try
                        {
                            hasNext = await enumerator!.MoveNextAsync().ConfigureAwait(false);
                        }
                        catch (ObjectDisposedException) when (
                            !yieldedAny && !retriedReplacement && TryGetReplacement(current, out var repl, out var newDec))
                        {
                            current = repl;
                            activeDecision = newDec;
                            provider = newDec.Provider;
                            retriedReplacement = true;
                            shouldRetry = true;
                            break;
                        }
                        catch (Exception ex) when (
                            !yieldedAny
                            && !fellBack
                            && provider != ExecutionProviders.Cpu
                            && ex is not OperationCanceledException
                            && !cancellationToken.IsCancellationRequested
                            && ProviderSwitchingSynthesizer.CouldBeTheProvider(ex))
                        {
                            var cpu = FallBackToCpu(ex, provider, out var cpuDecision);
                            if (cpu is null) throw;
                            fellBack = true;
                            gpuFailureType = ex.GetType();
                            current = cpu;
                            if (cpuDecision is not null) activeDecision = cpuDecision;
                            provider = ExecutionProviders.Cpu;
                            shouldRetry = true;
                            break;
                        }
                        catch (Exception ex) when (
                            yieldedAny
                            && !fellBack
                            && provider != ExecutionProviders.Cpu
                            && ex is not OperationCanceledException
                            && !cancellationToken.IsCancellationRequested
                            && ProviderSwitchingSynthesizer.CouldBeTheProvider(ex))
                        {
                            // Already yielded audio for this utterance: do NOT replay from the
                            // beginning (no double audio), but still latch GPU off and swap the
                            // resident synthesizer to CPU so subsequent utterances recover cleanly.
                            _ = FallBackToCpu(ex, provider, out _);
                            throw;
                        }
                        catch (Exception again) when (!yieldedAny && fellBack && again.GetType() == gpuFailureType)
                        {
                            UnlatchFalseGpuFailure(again);
                            throw;
                        }

                        if (!hasNext) break;
                        var block = enumerator!.Current;
                        yieldedAny = true;
                        if (block.SampleRate > 0) rate = block.SampleRate;
                        totalSamples += block.Pcm.Length;
                        yield return block;
                    }
                }
                finally
                {
                    if (enumerator is not null)
                    {
                        try { await enumerator.DisposeAsync().ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                    }
                }

                if (shouldRetry) continue;

                if (!fellBack && !cancellationToken.IsCancellationRequested && totalSamples > 0 && rate > 0)
                {
                    Record(
                        Stopwatch.GetElapsedTime(started),
                        (int)Math.Min(totalSamples, int.MaxValue),
                        rate,
                        activeDecision);
                }
                yield break;
            }
        }
        finally
        {
            EndActiveCall();
        }
    }

    public async Task PreloadAsync(CancellationToken cancellationToken = default)
    {
        BeginActiveCall(out ISynthesizer current, out ExecutionDecision decision);
        string provider = decision.Provider;

        try
        {
            bool retriedReplacement = false;
            while (true)
            {
                try
                {
                    await current.PreloadAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (ObjectDisposedException) when (!retriedReplacement && TryGetReplacement(current, out var repl, out var newDec))
                {
                    current = repl;
                    provider = newDec.Provider;
                    retriedReplacement = true;
                }
                catch (Exception ex) when (
                    provider != ExecutionProviders.Cpu
                    && ex is not OperationCanceledException
                    && !cancellationToken.IsCancellationRequested
                    && ProviderSwitchingSynthesizer.CouldBeTheProvider(ex))
                {
                    var cpu = FallBackToCpu(ex, provider, out _);
                    if (cpu is null) throw;
                    try
                    {
                        await cpu.PreloadAsync(cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception again) when (again.GetType() == ex.GetType())
                    {
                        UnlatchFalseGpuFailure(again);
                        throw;
                    }
                }
            }
        }
        finally
        {
            EndActiveCall();
        }
    }

    private T WithGpuFallback<T>(
        Func<ISynthesizer, ExecutionDecision, T> call,
        CancellationToken cancellationToken,
        Action? onFallback = null)
    {
        BeginActiveCall(out ISynthesizer current, out ExecutionDecision decision);
        string provider = decision.Provider;

        try
        {
            bool retriedReplacement = false;
            while (true)
            {
                try
                {
                    return call(current, decision);
                }
                catch (ObjectDisposedException) when (!retriedReplacement && TryGetReplacement(current, out var repl, out var newDec))
                {
                    current = repl;
                    decision = newDec;
                    provider = newDec.Provider;
                    retriedReplacement = true;
                }
                catch (Exception ex) when (
                    provider != ExecutionProviders.Cpu
                    && ex is not OperationCanceledException
                    && !cancellationToken.IsCancellationRequested
                    && ProviderSwitchingSynthesizer.CouldBeTheProvider(ex))
                {
                    var cpu = FallBackToCpu(ex, provider, out var cpuDecision);
                    if (cpu is null) throw;
                    onFallback?.Invoke();

                    try
                    {
                        return call(cpu, cpuDecision ?? decision);
                    }
                    catch (Exception again) when (again.GetType() == ex.GetType())
                    {
                        UnlatchFalseGpuFailure(again);
                        throw;
                    }
                }
            }
        }
        finally
        {
            EndActiveCall();
        }
    }

    private void BeginActiveCall(out ISynthesizer current, out ExecutionDecision decision)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeCalls++;
            current = _current;
            decision = _decision;
        }
    }

    private void EndActiveCall()
    {
        lock (_gate)
        {
            _activeCalls--;
            if (_activeCalls == 0)
            {
                if (_retired.Count > 0)
                {
                    var toDispose = _retired.ToArray();
                    _retired.Clear();
                    foreach (var old in toDispose)
                        TrackDisposeLocked(old, "retired GPU session");
                }
                Monitor.PulseAll(_gate);
            }
        }
    }

    private void Record(TimeSpan wall, int samples, int sampleRate, ExecutionDecision decision)
    {
        if (_usage is null) return;
        try
        {
            double audioSeconds = samples / (double)sampleRate;
            if (audioSeconds <= 0) return;

            _usage.Add(decision.Provider, decision.Threads, wall.TotalSeconds / audioSeconds);
        }
        catch
        {
            // Bookkeeping must never fail an utterance that has already produced audio.
        }
    }

    /// <summary>Write any buffered timings to <c>usage-stats.json</c>.</summary>
    public void FlushUsage() => _usage?.Flush();

    private void TrackDisposeLocked(ISynthesizer doomed, string what)
    {
        _backgroundDisposals.Track(() =>
        {
            try { doomed.Dispose(); }
            catch (Exception ex) { _log($"inference ({_engineLabel}): releasing {what} failed: {ex.Message}"); }
        });
    }

    private bool TryGetReplacement(ISynthesizer captured, out ISynthesizer replacement, out ExecutionDecision decision)
    {
        lock (_gate)
        {
            if (_disposed || ReferenceEquals(_current, captured))
            {
                replacement = null!;
                decision = null!;
                return false;
            }
            replacement = _current;
            decision = _decision;
            return true;
        }
    }

    private ISynthesizer? FallBackToCpu(Exception cause, string failedProvider, out ExecutionDecision? builtDecision)
    {
        builtDecision = null;
        lock (_gate)
        {
            if (_disposed) return null;
            if (_decision.Provider == ExecutionProviders.Cpu)
            {
                builtDecision = _decision;
                return _current;
            }
        }

        bool enteredRebuild = false;
        try
        {
            _rebuildGate.Wait();
            enteredRebuild = true;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        try
        {
            ExecutionDecision previous;
            ExecutionDecision next;
            lock (_gate)
            {
                if (_disposed) return null;
                if (_decision.Provider == ExecutionProviders.Cpu)
                {
                    builtDecision = _decision;
                    return _current;
                }

                string summary = ProviderSwitchingSynthesizer.Summarize(cause);
                _onGpuLatchedOff(summary);
                previous = _decision;
                next = _cpuFallbackDecision();
            }

            _log($"inference ({_engineLabel}): {ExecutionProviders.Display(failedProvider)} failed in use " +
                 $"({cause.GetType().Name}: {cause.Message.Split('\n')[0].Trim()}); " +
                 $"falling back to {next.Describe()}");

            ISynthesizer built;
            try
            {
                built = _build(ExecutionProviders.Cpu, next.Threads, _interOpThreads);
            }
            catch (Exception ex)
            {
                if (ex.GetType() == cause.GetType())
                {
                    _onGpuUnlatched();
                    _log($"inference ({_engineLabel}): CPU fallback session failed the same way " +
                         $"({ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}) — clearing GPU fallback latch");
                }
                else
                {
                    _log($"inference ({_engineLabel}): CPU fallback session failed to build too " +
                         $"({ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()})");
                }
                return null;
            }

            bool disposedDuringBuild = false;
            lock (_gate)
            {
                if (_disposed)
                {
                    disposedDuringBuild = true;
                }
                else
                {
                    ISynthesizer old = _current;
                    _current = built;
                    _decision = next;
                    builtDecision = next;

                    // Retire while any active call (including the current caller's
                    // stream enumerator disposal in finally) is still in flight;
                    // EndActiveCall() disposes it once the last active call exits.
                    if (old is not null)
                    {
                        if (_activeCalls >= 1)
                            _retired.Add(old);
                        else
                            TrackDisposeLocked(old, "failed GPU session");
                    }
                }
            }

            if (disposedDuringBuild)
            {
                try { built.Dispose(); }
                catch (Exception ex) { _log($"inference ({_engineLabel}): releasing unused CPU fallback session failed: {ex.Message}"); }
                return null;
            }

            _log($"inference ({_engineLabel}): {previous.Describe()} -> {next.Describe()}");
            return built;
        }
        finally
        {
            if (enteredRebuild)
            {
                try { _rebuildGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void UnlatchFalseGpuFailure(Exception proof)
    {
        lock (_gate)
        {
            if (!_disposed && _decision.Provider == ExecutionProviders.Cpu)
            {
                // Keep Provider = Cpu so EngineRegistry sees the signature mismatch against
                // the unlatched GPU policy and rebuilds on the next idle Select, while
                // removing the false "GPU fallback" blame from CurrentDecision immediately.
                _decision = _decision with { Reason = $"CPU retry failed ({proof.GetType().Name}; GPU unlatched)" };
            }
        }
        _onGpuUnlatched();
        _log($"inference ({_engineLabel}): CPU failed the same way ({proof.GetType().Name}), " +
             "so the GPU was not the problem — clearing GPU fallback latch");
    }

    public void Dispose()
    {
        ISynthesizer current;
        List<ISynthesizer> retired;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;

            if (_activeCalls > 0)
            {
                long deadline = Environment.TickCount64 + (long)Math.Max(0, DisposeDrainTimeout.TotalMilliseconds);
                while (_activeCalls > 0)
                {
                    int remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
                    if (remaining == 0 || !Monitor.Wait(_gate, remaining))
                        break;
                }
            }

            current = _current;
            retired = [.. _retired];
            _retired.Clear();
        }

        FlushUsage();

        foreach (var old in retired)
        {
            try { old.Dispose(); } catch { }
        }
        try { current.Dispose(); }
        finally
        {
            _backgroundDisposals.Drain(DisposeDrainTimeout);
            _rebuildGate.Dispose();
        }
    }
}
