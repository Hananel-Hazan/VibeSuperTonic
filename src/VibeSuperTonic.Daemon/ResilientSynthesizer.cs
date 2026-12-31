using System.Diagnostics;
using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Onnx.Shared.Supertonic;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Reports the live <see cref="ExecutionDecision"/> and inter-op thread count a
/// resident synthesizer slot is currently running on, plus access to the active
/// inner synthesizer.
/// </summary>
internal interface IExecutionDecisionSource
{
    ExecutionDecision CurrentDecision { get; }
    int InterOpThreads { get; }
    ISynthesizer InnerSynthesizer { get; }
}

/// <summary>
/// Whether the speech session can be interrupted for a provider or thread-count rebuild.
/// Deliberately two states rather than the session's full state enum: the only question
/// is whether anything is currently in flight.
/// </summary>
public enum SpeechStateProbe
{
    Idle,
    Busy,
}

/// <summary>
/// Unified resilient synthesizer decorator for all engines on Linux (Supertonic,
/// Piper, Kokoro, Phonon, BlueTTS).
///
/// <para>Combines off-gate CPU fallback, <c>_activeCalls</c> reference counting with
/// retired-session draining, streaming <c>yieldedAny</c> mid-stream fallback guard,
/// optional idle-time policy re-evaluation (<see cref="ReevaluateWhenIdle"/>), idle
/// session unloading (<see cref="TryUnloadWhenIdle()"/>), and shared
/// <see cref="UsageRecorder"/> telemetry behind one class.</para>
/// </summary>
public sealed class ResilientSynthesizer : IStreamingSynthesizer, IExecutionDecisionSource
{
    private readonly string _engineLabel;
    private readonly Func<string, int, int, ISynthesizer> _build;
    private readonly Func<ExecutionDecision> _cpuFallbackDecision;
    private readonly ExecutionDecision _initialDecision;
    private readonly Func<ExecutionDecision>? _reevaluateDecision;
    private readonly Func<ExecutionDecision>? _unlatchReevaluateDecision;
    private readonly Func<int>? _wantedInterOp;
    private readonly Func<SpeechStateProbe> _sessionIdle;
    private readonly Action<string> _onGpuLatchedOff;
    private readonly Action _onGpuUnlatched;
    private readonly Action<string> _log;
    private readonly UsageRecorder? _usage;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _rebuildGate = new(1, 1);
    private readonly BackgroundWorkTracker _backgroundDisposals = new();
    private readonly List<ISynthesizer> _retired = [];

    private ISynthesizer _current;
    private ExecutionDecision _decision;
    private int _builtInterOp;
    private volatile bool _hasLoadedSession;
    private int _activeCalls;
    private volatile bool _pendingUnlatchReevaluate;
    private bool _disposed;

    internal TimeSpan DisposeDrainTimeout { get; set; } = BackgroundWorkTracker.DefaultDrainTimeout;

    public ResilientSynthesizer(
        string engineLabel,
        ExecutionDecision initialDecision,
        int interOpThreads,
        Func<string, int, int, ISynthesizer> build,
        Func<ExecutionDecision> cpuFallbackDecision,
        Action<string> onGpuLatchedOff,
        Action onGpuUnlatched,
        Action<string> log)
        : this(
            engineLabel,
            initialDecision,
            interOpThreads,
            build,
            cpuFallbackDecision,
            onGpuLatchedOff,
            onGpuUnlatched,
            log,
            usage: null)
    {
    }

    internal ResilientSynthesizer(
        string engineLabel,
        ExecutionDecision initialDecision,
        int interOpThreads,
        Func<string, int, int, ISynthesizer> build,
        Func<ExecutionDecision> cpuFallbackDecision,
        Action<string> onGpuLatchedOff,
        Action onGpuUnlatched,
        Action<string> log,
        UsageRecorder? usage = null,
        Func<ExecutionDecision>? reevaluateDecision = null,
        Func<int>? wantedInterOp = null,
        Func<SpeechStateProbe>? sessionIdle = null,
        ISynthesizer? initialSynth = null,
        Func<ExecutionDecision>? unlatchReevaluateDecision = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineLabel);
        ArgumentNullException.ThrowIfNull(initialDecision);
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(cpuFallbackDecision);
        ArgumentNullException.ThrowIfNull(onGpuLatchedOff);
        ArgumentNullException.ThrowIfNull(onGpuUnlatched);
        ArgumentNullException.ThrowIfNull(log);

        _engineLabel = engineLabel;
        _builtInterOp = Math.Max(1, interOpThreads);
        _build = build;
        _cpuFallbackDecision = cpuFallbackDecision;
        _initialDecision = initialDecision;
        _reevaluateDecision = reevaluateDecision;
        _unlatchReevaluateDecision = unlatchReevaluateDecision;
        _wantedInterOp = wantedInterOp;
        _sessionIdle = sessionIdle ?? (() => SpeechStateProbe.Idle);
        _onGpuLatchedOff = onGpuLatchedOff;
        _onGpuUnlatched = onGpuUnlatched;
        _log = log;
        _usage = usage;

        _decision = initialDecision;
        if (initialSynth is not null)
        {
            _current = initialSynth;
            return;
        }

        try
        {
            _current = _build(initialDecision.Provider, initialDecision.Threads, _builtInterOp);
        }
        catch (Exception ex) when (
            initialDecision.Provider != ExecutionProviders.Cpu
            && CouldBeTheProvider(ex))
        {
            string summary = Summarize(ex);
            _onGpuLatchedOff(summary);
            var cpuDecision = _cpuFallbackDecision();
            _log($"inference ({_engineLabel}): {ExecutionProviders.Display(initialDecision.Provider)} " +
                 $"session failed to build ({summary}); falling back to {cpuDecision.Describe()}");
            try
            {
                _current = _build(ExecutionProviders.Cpu, cpuDecision.Threads, _builtInterOp);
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

    public int InterOpThreads
    {
        get { lock (_gate) return _builtInterOp; }
    }

    public ISynthesizer InnerSynthesizer
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>True once the underlying session has been loaded/rendered and not yet idle-unloaded.</summary>
    public bool IsSessionLoaded => _hasLoadedSession;

    /// <summary>Evict one cached Supertonic style from the active synthesizer, if applicable.</summary>
    internal bool DropStyle(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        lock (_gate)
        {
            if (_disposed) return false;
            return _current is SupertonicSynthesizer st && st.DropStyle(voiceId);
        }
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
                var detailed = s.SynthesizeDetailed(text, options, cancellationToken);
                int rate = detailed.SampleRate > 0 ? detailed.SampleRate : s.SampleRate;
                lock (_gate)
                {
                    if (ReferenceEquals(_current, s))
                        _hasLoadedSession = true;
                }
                return detailed.SampleRate == rate ? detailed : detailed with { SampleRate = rate };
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
        if (_pendingUnlatchReevaluate)
            ReevaluateWhenIdle();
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
                            var detailed = current.SynthesizeDetailed(text, options, cancellationToken);
                            int fallbackRate = detailed.SampleRate > 0 ? detailed.SampleRate : current.SampleRate;
                            lock (_gate)
                            {
                                if (ReferenceEquals(_current, current))
                                    _hasLoadedSession = true;
                            }
                            result = detailed.SampleRate == fallbackRate
                                ? detailed
                                : detailed with { SampleRate = fallbackRate };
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
                        && CouldBeTheProvider(ex))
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
                            && CouldBeTheProvider(ex))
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
                            && CouldBeTheProvider(ex))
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
                        lock (_gate)
                        {
                            if (ReferenceEquals(_current, current))
                                _hasLoadedSession = true;
                        }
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
        if (_pendingUnlatchReevaluate)
            ReevaluateWhenIdle();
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
                    lock (_gate)
                    {
                        if (ReferenceEquals(_current, current))
                            _hasLoadedSession = true;
                    }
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
                    && CouldBeTheProvider(ex))
                {
                    var cpu = FallBackToCpu(ex, provider, out _);
                    if (cpu is null) throw;
                    try
                    {
                        await cpu.PreloadAsync(cancellationToken).ConfigureAwait(false);
                        lock (_gate)
                        {
                            if (ReferenceEquals(_current, cpu))
                                _hasLoadedSession = true;
                        }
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

    /// <summary>
    /// Release the loaded underlying ONNX session while idle by swapping in a fresh
    /// unloaded lazy instance and disposing the previous one off-gate. Returns false
    /// when already unloaded or busy.
    /// </summary>
    public bool TryUnloadWhenIdle() => TryUnloadWhenIdle(canUnload: null);

    /// <summary>
    /// Release the loaded underlying ONNX session while idle, verifying an optional
    /// caller guard <paramref name="canUnload"/> before and after preparing the replacement
    /// instance so concurrent pins or activity atomically abort the unload.
    /// </summary>
    public bool TryUnloadWhenIdle(Func<bool>? canUnload)
    {
        if (_sessionIdle() != SpeechStateProbe.Idle) return false;
        if (canUnload is not null && !canUnload()) return false;

        bool enteredRebuild;
        try
        {
            enteredRebuild = _rebuildGate.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        if (!enteredRebuild) return false;

        try
        {
            ExecutionDecision decision;
            int interOp;
            lock (_gate)
            {
                if (_disposed || !_hasLoadedSession || _activeCalls > 0 || _sessionIdle() != SpeechStateProbe.Idle)
                    return false;
                if (canUnload is not null && !canUnload())
                    return false;
                decision = _decision;
                interOp = _builtInterOp;
            }

            ISynthesizer fresh;
            try
            {
                fresh = _build(decision.Provider, decision.Threads, interOp);
            }
            catch (Exception ex)
            {
                _log($"inference ({_engineLabel}): could not prepare unloaded session " +
                     $"({ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}); keeping resident session");
                return false;
            }

            ISynthesizer? old = null;
            ISynthesizer? abortedFresh = null;
            lock (_gate)
            {
                if (_disposed || !_hasLoadedSession || _activeCalls > 0 || _sessionIdle() != SpeechStateProbe.Idle
                    || (canUnload is not null && !canUnload()))
                {
                    abortedFresh = fresh;
                    TrackDisposeLocked(abortedFresh, "unused unloaded session");
                }
                else
                {
                    old = _current;
                    _current = fresh;
                    _hasLoadedSession = false;
                    TrackDisposeLocked(old, "idle session");
                }
            }

            if (abortedFresh is not null || old is null)
                return false;

            _log($"inference ({_engineLabel}): unloaded idle session");
            return true;
        }
        finally
        {
            try { _rebuildGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    internal static bool NeedsRebuild(
        ExecutionDecision current, ExecutionDecision next, int builtInterOp, int wantedInterOp) =>
        next.Provider != current.Provider
        || next.Threads != current.Threads
        || wantedInterOp != builtInterOp;

    /// <summary>
    /// Re-evaluate the policy when idle (when a re-evaluator was supplied) and rebuild
    /// off-gate if provider, intra-op threads, or inter-op threads changed.
    /// </summary>
    public bool ReevaluateWhenIdle() => ReevaluateCore(ignoreActiveCalls: false);

    /// <summary>
    /// Internal test seam for verifying defense-in-depth <see cref="ObjectDisposedException"/>
    /// replacement-retry paths while an active call holds a captured synthesizer reference.
    /// </summary>
    internal bool ReevaluateForReplacementTest() => ReevaluateCore(ignoreActiveCalls: true);

    private bool ReevaluateCore(bool ignoreActiveCalls)
    {
        if (_reevaluateDecision is null && !_pendingUnlatchReevaluate) return false;
        if (_sessionIdle() != SpeechStateProbe.Idle) return false;

        bool enteredRebuild;
        try
        {
            _rebuildGate.Wait();
            enteredRebuild = true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            ExecutionDecision previous;
            ExecutionDecision next;
            int currentInterOp;
            int wantedInterOp;
            Func<ExecutionDecision>? decide;
            lock (_gate)
            {
                if (_disposed || _sessionIdle() != SpeechStateProbe.Idle || (!ignoreActiveCalls && _activeCalls > 0))
                    return false;

                decide = _reevaluateDecision
                    ?? (_pendingUnlatchReevaluate ? (_unlatchReevaluateDecision ?? (() => _initialDecision)) : null);
                if (decide is null)
                    return false;

                previous = _decision;
                currentInterOp = _builtInterOp;
            }

            next = decide();
            wantedInterOp = Math.Max(1, _wantedInterOp?.Invoke() ?? currentInterOp);
            if (!NeedsRebuild(previous, next, currentInterOp, wantedInterOp))
            {
                lock (_gate)
                {
                    if (!_disposed && ReferenceEquals(_decision, previous))
                        _decision = next;
                    _pendingUnlatchReevaluate = false;
                }
                return false;
            }

            ISynthesizer built;
            try
            {
                built = _build(next.Provider, next.Threads, wantedInterOp);
            }
            catch (Exception ex) when (next.Provider != ExecutionProviders.Cpu)
            {
                string summary = Summarize(ex);
                _onGpuLatchedOff(summary);
                lock (_gate) { _pendingUnlatchReevaluate = false; }
                _log($"inference ({_engineLabel}): {ExecutionProviders.Display(next.Provider)} session failed to build " +
                     $"({summary}); staying on {previous.Describe()} and not retrying until restart");

                var fallback = decide();
                if (!NeedsRebuild(previous, fallback, currentInterOp, wantedInterOp))
                {
                    lock (_gate)
                    {
                        if (!_disposed) _decision = fallback;
                    }
                    return false;
                }

                try
                {
                    built = _build(fallback.Provider, fallback.Threads, wantedInterOp);
                    next = fallback;
                }
                catch (Exception second)
                {
                    _log($"inference ({_engineLabel}): CPU session failed to build too ({second.GetType().Name}: " +
                         $"{second.Message.Split('\n')[0].Trim()}); keeping {previous.Describe()}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                lock (_gate) { _pendingUnlatchReevaluate = false; }
                _log($"inference ({_engineLabel}): could not rebuild as {next.Describe()} " +
                     $"({ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}); keeping {previous.Describe()}");
                return false;
            }

            bool swapped = false;
            lock (_gate)
            {
                if (_disposed || (!ignoreActiveCalls && _activeCalls > 0) || _sessionIdle() != SpeechStateProbe.Idle)
                {
                    TrackDisposeLocked(built, "aborted rebuild session");
                }
                else
                {
                    var old = _current;
                    _current = built;
                    _decision = next;
                    _builtInterOp = wantedInterOp;
                    _hasLoadedSession = false;
                    _pendingUnlatchReevaluate = false;

                    if (old is not null)
                    {
                        if (_activeCalls > 0)
                            _retired.Add(old);
                        else
                            TrackDisposeLocked(old, "the previous session");
                    }
                    swapped = true;
                }
            }

            if (!swapped) return false;
            _log($"inference ({_engineLabel}): {previous.Describe()} -> {next.Describe()}");
            return true;
        }
        finally
        {
            if (enteredRebuild)
            {
                try { _rebuildGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private T WithGpuFallback<T>(
        Func<ISynthesizer, ExecutionDecision, T> call,
        CancellationToken cancellationToken,
        Action? onFallback = null)
    {
        if (_pendingUnlatchReevaluate)
            ReevaluateWhenIdle();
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
                    && CouldBeTheProvider(ex))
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
        bool shouldReevaluate = false;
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
                if (_pendingUnlatchReevaluate
                    && (_reevaluateDecision is not null || _unlatchReevaluateDecision is not null)
                    && !_disposed
                    && _sessionIdle() == SpeechStateProbe.Idle)
                {
                    shouldReevaluate = true;
                }
                Monitor.PulseAll(_gate);
            }
        }

        if (shouldReevaluate)
        {
            try { ReevaluateWhenIdle(); }
            catch { /* never mask an unwinding failure */ }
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
            int interOp;
            lock (_gate)
            {
                if (_disposed) return null;
                if (_decision.Provider == ExecutionProviders.Cpu)
                {
                    builtDecision = _decision;
                    return _current;
                }

                string summary = Summarize(cause);
                _onGpuLatchedOff(summary);
                previous = _decision;
                interOp = Math.Max(1, _wantedInterOp?.Invoke() ?? _builtInterOp);
                next = _cpuFallbackDecision();
            }

            _log($"inference ({_engineLabel}): {ExecutionProviders.Display(failedProvider)} failed in use " +
                 $"({cause.GetType().Name}: {cause.Message.Split('\n')[0].Trim()}); " +
                 $"falling back to {next.Describe()}");

            ISynthesizer built;
            try
            {
                built = _build(ExecutionProviders.Cpu, next.Threads, interOp);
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
                    _log($"inference ({_engineLabel}): CPU session failed to build too " +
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
                    _builtInterOp = interOp;
                    _hasLoadedSession = false;
                    builtDecision = next;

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
                _decision = _decision with { Reason = $"CPU retry failed ({proof.GetType().Name}; GPU unlatched)" };
                _pendingUnlatchReevaluate = true;
            }
        }
        _onGpuUnlatched();
        _log($"inference ({_engineLabel}): CPU failed the same way ({proof.GetType().Name}), " +
             "so the GPU was not the problem — clearing GPU fallback latch");
    }

    internal static bool CouldBeTheProvider(Exception ex) => ex switch
    {
        FileNotFoundException => false,
        DirectoryNotFoundException => false,
        ArgumentException => false,
        _ => true,
    };

    internal static string Summarize(Exception ex)
    {
        string first = ex.Message.Split('\n')[0].Trim();

        int at = first.IndexOf("CUDA failure", StringComparison.Ordinal);
        if (at >= 0)
        {
            string tail = first[at..];
            int end = tail.IndexOf(';');
            if (end > 0) tail = tail[..end];
            return $"{ex.GetType().Name}: {tail.Trim()}";
        }

        const int Max = 160;
        return first.Length <= Max
            ? $"{ex.GetType().Name}: {first}"
            : $"{ex.GetType().Name}: {first[..Max].TrimEnd()}…";
    }

    public void Dispose()
    {
        ISynthesizer current;
        List<ISynthesizer> retired;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _hasLoadedSession = false;
            _pendingUnlatchReevaluate = false;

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
