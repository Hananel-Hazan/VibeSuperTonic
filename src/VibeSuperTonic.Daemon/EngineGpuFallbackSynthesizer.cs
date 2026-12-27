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
    private readonly BackgroundWorkTracker _backgroundDisposals = new();
    private ISynthesizer _current;
    private ExecutionDecision _decision;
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

    public int SampleRate => WithGpuFallback(static s => s.SampleRate, CancellationToken.None);

    public short[] Synthesize(
        string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
        SynthesizeDetailed(text, options, cancellationToken).Pcm;

    public SynthesisResult SynthesizeDetailed(
        string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
        WithGpuFallback(s => s.SynthesizeDetailed(text, options, cancellationToken), cancellationToken);

    public bool CanStream(SynthesisOptions options)
    {
        ISynthesizer current;
        lock (_gate) current = _current;
        return current is IStreamingSynthesizer s && s.CanStream(options);
    }

    public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
        string text,
        SynthesisOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ISynthesizer current;
        string provider;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            current = _current;
            provider = _decision.Provider;
        }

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
                    var cpu = FallBackToCpu(ex, provider);
                    if (cpu is null) throw;
                    fellBack = true;
                    gpuFailureType = ex.GetType();
                    current = cpu;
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
                        var cpu = FallBackToCpu(ex, provider);
                        if (cpu is null) throw;
                        fellBack = true;
                        gpuFailureType = ex.GetType();
                        current = cpu;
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
                        _ = FallBackToCpu(ex, provider);
                        throw;
                    }
                    catch (Exception again) when (!yieldedAny && fellBack && again.GetType() == gpuFailureType)
                    {
                        UnlatchFalseGpuFailure(again);
                        throw;
                    }

                    if (!hasNext) break;
                    yieldedAny = true;
                    yield return enumerator!.Current;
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

            if (!shouldRetry)
                yield break;
        }
    }

    public async Task PreloadAsync(CancellationToken cancellationToken = default)
    {
        ISynthesizer current;
        string provider;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            current = _current;
            provider = _decision.Provider;
        }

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
                var cpu = FallBackToCpu(ex, provider);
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

    private T WithGpuFallback<T>(Func<ISynthesizer, T> call, CancellationToken cancellationToken)
    {
        ISynthesizer current;
        string provider;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            current = _current;
            provider = _decision.Provider;
        }

        bool retriedReplacement = false;
        while (true)
        {
            try
            {
                return call(current);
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
                var cpu = FallBackToCpu(ex, provider);
                if (cpu is null) throw;

                try
                {
                    return call(cpu);
                }
                catch (Exception again) when (again.GetType() == ex.GetType())
                {
                    UnlatchFalseGpuFailure(again);
                    throw;
                }
            }
        }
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

    private ISynthesizer? FallBackToCpu(Exception cause, string failedProvider)
    {
        ISynthesizer? old = null;
        ISynthesizer built;
        ExecutionDecision previous;
        ExecutionDecision next;

        lock (_gate)
        {
            if (_disposed) return null;
            if (_decision.Provider == ExecutionProviders.Cpu) return _current;

            string summary = ProviderSwitchingSynthesizer.Summarize(cause);
            _onGpuLatchedOff(summary);
            previous = _decision;
            next = _cpuFallbackDecision();

            _log($"inference ({_engineLabel}): {ExecutionProviders.Display(failedProvider)} failed in use " +
                 $"({cause.GetType().Name}: {cause.Message.Split('\n')[0].Trim()}); " +
                 $"falling back to {next.Describe()}");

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

            old = _current;
            _current = built;
            _decision = next;

            // Track inside _gate so a concurrent Dispose() cannot return before the
            // failed GPU session's native teardown finishes.
            if (old is not null)
            {
                ISynthesizer doomed = old;
                _backgroundDisposals.Track(() =>
                {
                    try { doomed.Dispose(); }
                    catch (Exception ex) { _log($"inference ({_engineLabel}): releasing failed GPU session failed: {ex.Message}"); }
                });
            }
        }

        _log($"inference ({_engineLabel}): {previous.Describe()} -> {next.Describe()}");
        return built;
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
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            current = _current;
        }
        try { current.Dispose(); }
        finally { _backgroundDisposals.Drain(DisposeDrainTimeout); }
    }
}
