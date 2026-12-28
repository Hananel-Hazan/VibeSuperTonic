using System.Diagnostics;
using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// The synthesizer the session speaks through, which can change what it is
/// between utterances and never during one.
///
/// <para><b>Why a wrapper rather than a smarter backend.</b> ORT binds the
/// execution provider and sizes the intra-op thread pool when the session is
/// created, so "use the GPU now" means building another
/// <see cref="Core.Synthesis.ISynthesizer"/> and dropping the first — about a
/// second, and ~380 MB released and re-acquired. Putting that behind
/// <see cref="ISynthesizer"/> means <see cref="Core.Session.SpeechSession"/>,
/// the boundary planner and every test above it are unchanged: they hold one
/// synthesizer for the life of the daemon, exactly as before.</para>
///
/// <para><b>Between utterances, never inside one</b> — the same rule, and for the
/// same reason, as the audio-device reconnect in <c>LazyAudioSink</c>: a fresh
/// session has rendered nothing while the clock and every scheduled boundary are
/// counted against the old one. <see cref="ReevaluateWhenIdle"/> is called from
/// the daemon's one speak funnel and does nothing at all unless the session is
/// idle, so a switch cannot land underneath a render.</para>
///
/// <para><b>With exactly one exception</b>, added in 0.2.11: a GPU that fails
/// during a render is swapped out mid-utterance by <see cref="FallBackToCpu"/>,
/// because the choice there is not between a good clock and a bad one but
/// between audio and silence.</para>
///
/// <para><b>What it re-reads, and how often.</b> The power state on every check —
/// one file read, and always current, which is the whole reason the battery rule
/// does not need a D-Bus subscription. The stored profile only when
/// <c>benchmark.json</c> has changed, which is what lets <c>vst-ctl benchmark</c>
/// apply on the next utterance instead of the next daemon start.</para>
/// </summary>
public sealed class ProviderSwitchingSynthesizer : IStreamingSynthesizer
{
    private readonly HostConfig _config;
    private readonly Func<int, string, ISynthesizer> _build;
    private readonly Func<SpeechStateProbe> _sessionIdle;
    private readonly Action<string> _log;
    private readonly string? _voiceOverride;
    private readonly string? _languageOverride;

    private readonly object _gate = new();
    private readonly BackgroundWorkTracker _backgroundDisposals = new();
    private ISynthesizer _current;
    private ExecutionDecision _decision;
    private volatile bool _hasLoadedSession;
    private int _activeCalls;
    private bool _pendingUnlatchReevaluate;
    private bool _disposed;

    internal TimeSpan DisposeDrainTimeout { get; set; } = BackgroundWorkTracker.DefaultDrainTimeout;

    /// <summary>
    /// The inter-op thread count the CURRENT session was built with. Held so a
    /// change to <c>OnnxInterOpThreads</c> in settings.json rebuilds the session
    /// between utterances, the same way a new provider or thread decision does —
    /// ORT fixes it at construction, and a setting that silently waited for a
    /// daemon restart would look broken.
    /// </summary>
    private int _builtInterOp;

    private BenchmarkProfile? _profile;
    private long _profileMtime = long.MinValue;
    private string? _lastBadProvider;

    /// <summary>
    /// Where render timings go. Created lazily on the first render so a daemon
    /// that never speaks does not create the file.
    /// </summary>
    private UsageRecorder? _usage;

    /// <summary>
    /// Why CUDA cannot be used, or null while it can.
    ///
    /// <para><b>Latched, deliberately.</b> The startup probe answers "is the
    /// provider loadable"; a session build can still fail afterwards — out of
    /// VRAM, a driver reset between the two. Retrying that on every utterance
    /// would pay a failed session build, seconds long, before every single press.
    /// So the first build failure turns the GPU off for the life of the process
    /// and says so; restarting the daemon is what re-asks the question. This is
    /// the small, comprehensible half of the DirectML latch that
    /// <see cref="Onnx.Ort.OrtSynthesizer"/>'s header describes not carrying
    /// across.</para>
    ///
    /// <para><b>Set from two places, and the second is the one that matters.</b>
    /// A failed session BUILD is the easy case and <see cref="ReevaluateWhenIdle"/>
    /// has always handled it. A session that builds and then fails on its first
    /// Run is the case that reached a user: see <see cref="FallBackToCpu"/> for
    /// what that looked like and why no probe can catch it.</para>
    /// </summary>
    private string? _gpuUnavailable;

    /// <summary>
    /// Which GPU provider the installed pack offers: what the <c>gpu</c>
    /// preference means here and what a sweep measures. Fixed for the life of the
    /// process, like the pack itself.
    /// </summary>
    private readonly string _gpuProvider;

    /// <param name="config">Settings and paths; re-read on its own mtime rules.</param>
    /// <param name="initial">The decision <c>Program</c> already made and built the first session from.</param>
    /// <param name="first">That session.</param>
    /// <param name="build">Builds a synthesizer for (threads, provider).</param>
    /// <param name="gpuUnavailable">The startup CUDA probe's answer: null when the GPU is usable.</param>
    /// <param name="sessionIdle">Whether it is safe to swap right now.</param>
    /// <param name="log">The daemon log. A switch nobody can see is a switch nobody can debug.</param>
    public ProviderSwitchingSynthesizer(
        HostConfig config,
        ExecutionDecision initial,
        ISynthesizer first,
        Func<int, string, ISynthesizer> build,
        string? gpuUnavailable,
        Func<SpeechStateProbe> sessionIdle,
        Action<string> log,
        string? voiceOverride = null,
        string? languageOverride = null,
        string gpuProvider = ExecutionProviders.Cuda)
    {
        _gpuProvider = ExecutionProviders.IsGpu(gpuProvider) ? gpuProvider : ExecutionProviders.Cuda;
        _config = config;
        _decision = initial;
        _current = first;
        _builtInterOp = WantedInterOp;
        _build = build;
        _gpuUnavailable = gpuUnavailable;
        _sessionIdle = sessionIdle;
        _log = log;
        _voiceOverride = voiceOverride;
        _languageOverride = languageOverride;
    }

    /// <summary>What is in force right now, for <c>status</c> and <c>config</c>.</summary>
    public ExecutionDecision Decision
    {
        get { lock (_gate) return _decision; }
    }

    /// <summary>The inter-op thread count the current session runs with, for <c>diagnostics</c>.</summary>
    public int InterOpThreads
    {
        get { lock (_gate) return _builtInterOp; }
    }

    /// <summary>Which GPU provider pack this daemon activated (e.g. <c>cuda</c>, <c>openvino</c>, <c>webgpu</c>).</summary>
    internal string GpuProvider => _gpuProvider;

    /// <summary>Current process-level GPU unavailability reason, or null while usable.</summary>
    internal string? GpuUnavailable
    {
        get { lock (_gate) return _gpuUnavailable; }
    }

    /// <summary>True once the underlying session has been loaded/rendered and not yet idle-unloaded.</summary>
    public bool IsSessionLoaded => _hasLoadedSession;

    /// <summary>Evict one cached Supertonic style from the active synthesizer, if loaded.</summary>
    public bool DropStyle(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        lock (_gate)
        {
            if (_disposed) return false;
            return _current is Onnx.Ort.OrtSynthesizer ort && ort.DropStyle(voiceId);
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
    /// instance so a concurrent pin or SpeechD activity in <see cref="EngineRegistry"/>
    /// atomically aborts the unload.
    /// </summary>
    public bool TryUnloadWhenIdle(Func<bool>? canUnload)
    {
        if (_sessionIdle() != SpeechStateProbe.Idle) return false;
        if (canUnload is not null && !canUnload()) return false;

        ISynthesizer? old = null;
        ISynthesizer? abortedFresh = null;
        lock (_gate)
        {
            if (_disposed || !_hasLoadedSession || _activeCalls > 0 || _sessionIdle() != SpeechStateProbe.Idle)
                return false;
            if (canUnload is not null && !canUnload())
                return false;

            ISynthesizer fresh;
            try
            {
                fresh = _build(_decision.Threads, _decision.Provider);
            }
            catch (Exception ex)
            {
                _log($"inference: could not prepare unloaded session ({ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}); keeping resident session");
                return false;
            }

            // Re-check after _build (which may have taken measurable time or yielded) so a
            // concurrent pin cannot lose its session right before entering Synthesize.
            if (canUnload is not null && !canUnload())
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

        if (abortedFresh is not null)
            return false;

        if (old is not null)
        {
            _log("inference: unloaded idle Supertonic session");
            return true;
        }

        return false;
    }

    /// <summary>What settings.json asks for now, as ORT should be given it.</summary>
    private int WantedInterOp => CpuBudget.InterOpThreads(_config.Settings.OnnxInterOpThreads);

    /// <summary>
    /// Whether the session in force differs from the one now wanted in any way
    /// that needs it rebuilt. The provider and the intra-op thread count were the
    /// whole answer until inter-op became a setting; it is a function so that
    /// "one more reason to rebuild" is a line in a test rather than a condition
    /// copied into three places.
    /// </summary>
    internal static bool NeedsRebuild(
        ExecutionDecision current, ExecutionDecision next, int builtInterOp, int wantedInterOp) =>
        next.Provider != current.Provider
        || next.Threads != current.Threads
        || wantedInterOp != builtInterOp;

    /// <summary>
    /// The providers a sweep should include beyond the CPU. Empty on the ordinary
    /// install, where the provider pack is absent — and a sweep that measured a
    /// provider this daemon cannot use would write a profile it then has to
    /// ignore, which is worse than not measuring it.
    /// </summary>
    public IReadOnlyList<string> SweepableGpuProviders
    {
        get { lock (_gate) return _gpuUnavailable is null ? [_gpuProvider] : []; }
    }

    /// <summary>
    /// Decide again, and rebuild if the answer changed. Called from the speak
    /// path before the session is asked to speak.
    /// </summary>
    /// <returns>True when the provider or thread count actually changed.</returns>
    public bool ReevaluateWhenIdle() => ReevaluateCore(ignoreActiveCalls: false);

    /// <summary>
    /// Internal test seam for verifying defense-in-depth <see cref="ObjectDisposedException"/>
    /// replacement-retry paths while an active call holds a captured synthesizer reference.
    /// </summary>
    internal bool ReevaluateForReplacementTest() => ReevaluateCore(ignoreActiveCalls: true);

    private bool ReevaluateCore(bool ignoreActiveCalls)
    {
        if (_sessionIdle() != SpeechStateProbe.Idle) return false;

        lock (_gate)
        {
            if (_disposed || _sessionIdle() != SpeechStateProbe.Idle || (!ignoreActiveCalls && _activeCalls > 0))
                return false;

            var next = Decide();
            int interOp = WantedInterOp;
            if (!NeedsRebuild(_decision, next, _builtInterOp, interOp))
            {
                // The reason can move while the answer does not — "on battery"
                // becoming "on battery, benchmark 2026-08-24" after a sweep. Keep
                // the newer sentence; there is nothing to rebuild for it.
                _decision = next;
                return false;
            }

            var previous = _decision;
            ISynthesizer built;
            try
            {
                built = _build(next.Threads, next.Provider);
            }
            catch (Exception ex) when (next.Provider != ExecutionProviders.Cpu)
            {
                _gpuUnavailable = Summarize(ex);
                _log($"inference: {ExecutionProviders.Display(next.Provider)} session failed to build " +
                     $"({_gpuUnavailable}); staying on {previous.Describe()} and not retrying until restart");

                // Ask again with the GPU now known-unavailable, so the decision
                // and the sentence it carries agree with what actually happened.
                var fallback = Decide();
                if (!NeedsRebuild(_decision, fallback, _builtInterOp, interOp))
                {
                    _decision = fallback;
                    return false;
                }

                try
                {
                    built = _build(fallback.Threads, fallback.Provider);
                    next = fallback;
                }
                catch (Exception second)
                {
                    // The CPU provider failing is not a provider problem, it is a
                    // broken install. Keep the working session rather than
                    // replacing it with nothing.
                    _log($"inference: CPU session failed to build too ({second.GetType().Name}: " +
                         $"{second.Message.Split('\n')[0].Trim()}); keeping {previous.Describe()}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                _log($"inference: could not rebuild as {next.Describe()} " +
                     $"({ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}); keeping {previous.Describe()}");
                return false;
            }

            var old = _current;
            _current = built;
            _decision = next;
            _builtInterOp = interOp;
            _hasLoadedSession = false;

            // After the swap: the old session has no callers left — the session is
            // idle and every render goes through _current — and disposing it is
            // seconds of native teardown we should not hold the gate for.
            TrackDisposeLocked(old, "the previous session");

            _log($"inference: {previous.Describe()} -> {next.Describe()}");
            return true;
        }
    }

    /// <summary>
    /// The decision, from what is true at this moment: the settings file, the
    /// stored profile, the probe, and the power lead.
    /// </summary>
    private ExecutionDecision Decide()
    {
        var settings = _config.Settings;

        string preference = settings.Provider?.Trim().ToLowerInvariant() ?? ProviderPreference.Auto;
        if (!ProviderPreference.IsKnown(preference))
        {
            // A typo in settings.json must not silently mean "auto" — say it once per change.
            if (!string.Equals(_lastBadProvider, settings.Provider, StringComparison.Ordinal))
            {
                _lastBadProvider = settings.Provider;
                _log($"inference: settings.json Provider is '{settings.Provider}', which is not " +
                     $"auto, cpu or gpu — using auto");
            }
            preference = ProviderPreference.Auto;
        }
        else
        {
            _lastBadProvider = null;
        }

        // The facts a stored profile is compared against, built exactly as
        // Program builds the startup decision's: the benchmark voice (always a
        // Supertonic one) and the steps THAT voice runs at. This read the
        // file's top-level TotalStep until 2026-11-09, so with
        // PerEngine.supertonic.TotalStep 6 under a global 12 the first press
        // called a fresh profile stale, dropped its thread count and GPU pick,
        // and rebuilt the session. HostConfig.TotalStepFor lists the four
        // places this was fixed before; this was the fifth.
        string benchmarkVoice = _config.BenchmarkVoiceFor(_voiceOverride);
        var machine = MachineFacts.Current(
            _config.ModelsRoot, _config.TotalStepFor(benchmarkVoice),
            benchmarkVoice,
            _languageOverride ?? settings.Language,
            engine: EngineCapabilities.Supertonic.Key,
            precision: EngineCapabilities.Supertonic.DefaultPrecision);

        return ExecutionDecision.Decide(
            LoadProfileIfChanged(),
            machine,
            settings.MaxCpuPercent,
            Environment.ProcessorCount,
            preference,
            _gpuUnavailable,
            machine.PowerState,
            settings.GpuOnBattery,
            _gpuProvider);
    }

    /// <summary>
    /// The stored profile, re-parsed only when the file has actually changed.
    ///
    /// <para>Costs one <c>stat</c> per utterance, which is the same bargain
    /// <see cref="HostConfig"/> already makes for settings.json — and it is what
    /// makes <c>vst-ctl benchmark</c> take effect on the next press rather than
    /// the next daemon start, which is what everybody expects it to do.</para>
    /// </summary>
    private BenchmarkProfile? LoadProfileIfChanged()
    {
        try
        {
            string path = LinuxDataPaths.BenchmarkFile(_config.DataDir);
            long mtime = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : long.MinValue;
            if (mtime == _profileMtime) return _profile;

            _profileMtime = mtime;
            // The PATH, not the directory. BenchmarkStore moved into Core on
            // 2026-08-19 and took the file path instead of the data directory
            // with it; this call auto-merged through that change because both
            // are strings, and a directory simply reads back as no profile —
            // so the GPU, the battery rule and every benchmark stopped applying
            // after the first utterance, with a green build behind it.
            string benchmarkVoice = _config.BenchmarkVoiceFor(_voiceOverride);
            _profile = BenchmarkStore.LoadFor(path, MachineFacts.Current(
                _config.ModelsRoot, _config.TotalStepFor(benchmarkVoice),
                benchmarkVoice, _languageOverride ?? _config.Settings.Language,
                engine: EngineCapabilities.Supertonic.Key,
                precision: EngineCapabilities.Supertonic.DefaultPrecision));
            return _profile;
        }
        catch
        {
            // BenchmarkStore.Load already swallows a malformed file; this catch is
            // for the stat itself, on a data directory that has gone away under a
            // running daemon. The last profile read is a better answer than none.
            return _profile;
        }
    }

    // ------------------------------------------------------- ISynthesizer, delegated

    /// <summary>
    /// Output sample rate in Hz of the active synthesizer, wrapped in
    /// <see cref="WithGpuFallback{T}"/> so any backend whose <c>SampleRate</c>
    /// touches a lazily initialized GPU session still falls back to CPU cleanly.
    /// (<c>OrtSynthesizer.SampleRate</c> itself reads <c>tts.json</c> without
    /// loading ONNX weights.)
    /// </summary>
    public int SampleRate
    {
        get
        {
            lock (_gate) _activeCalls++;
            try { return WithGpuFallback(static s => s.SampleRate); }
            finally { EndActiveCall(); }
        }
    }

    public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
        SynthesizeDetailed(text, options, cancellationToken).Pcm;

    public SynthesisResult SynthesizeDetailed(
        string text,
        SynthesisOptions options,
        CancellationToken cancellationToken = default)
    {
        long started = Stopwatch.GetTimestamp();
        bool fellBack = false;

        lock (_gate) _activeCalls++;
        SynthesisResult result;
        try
        {
            result = WithGpuFallback(
                s =>
                {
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
        }
        finally
        {
            EndActiveCall();
        }

        // A render that had to rebuild the session mid-flight measures the
        // rebuild, not the provider: seconds of session construction attributed
        // to the CPU would make the CPU look catastrophically slow in exactly the
        // window where the routing script is trying to judge it. Dropped.
        if (!fellBack && result.SampleRate > 0 && result.Pcm.Length > 0)
            Record(Stopwatch.GetElapsedTime(started), result.Pcm.Length, result.SampleRate);

        return result;
    }

    /// <summary>
    /// Run a minimal synthetic warmup inference through <see cref="WithGpuFallback{T}"/>
    /// (so GPU kernel JIT and any broken-GPU CPU fallback happen before the first hotkey press)
    /// without recording cold warmup timings into <c>usage-stats.json</c>.
    /// </summary>
    internal void Warmup(
        string text,
        SupertonicOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeCalls++;
        }

        try
        {
            _ = WithGpuFallback(
                s =>
                {
                    var detailed = s.SynthesizeDetailed(text, options, cancellationToken);
                    lock (_gate)
                    {
                        if (ReferenceEquals(_current, s))
                            _hasLoadedSession = true;
                    }
                    return detailed;
                },
                cancellationToken);
        }
        finally
        {
            EndActiveCall();
        }
    }

    public bool CanStream(SynthesisOptions options)
    {
        ISynthesizer current;
        lock (_gate) current = _current;
        return current is IStreamingSynthesizer streaming && streaming.CanStream(options);
    }

    public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
        string text,
        SynthesisOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ISynthesizer current;
        ExecutionDecision previous;
        string provider;
        lock (_gate)
        {
            current = _current;
            previous = _decision;
            provider = previous.Provider;
            _activeCalls++;
        }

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
                            Unlatch(previous, again);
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
                    catch (ObjectDisposedException) when (
                        !retriedReplacement && TryGetReplacement(current, out var replacement, out var newDecision))
                    {
                        current = replacement;
                        previous = newDecision;
                        provider = newDecision.Provider;
                        retriedReplacement = true;
                        shouldRetry = true;
                    }
                    catch (Exception ex) when (
                        !fellBack &&
                        provider != ExecutionProviders.Cpu &&
                        ex is not OperationCanceledException &&
                        !cancellationToken.IsCancellationRequested &&
                        CouldBeTheProvider(ex))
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
                        Unlatch(previous, again);
                        throw;
                    }

                    if (shouldRetry)
                        continue;

                    while (true)
                    {
                        bool hasNext;
                        try
                        {
                            hasNext = await enumerator!.MoveNextAsync().ConfigureAwait(false);
                        }
                        catch (ObjectDisposedException) when (
                            !yieldedAny && !retriedReplacement && TryGetReplacement(current, out var replacement, out var newDecision))
                        {
                            current = replacement;
                            previous = newDecision;
                            provider = newDecision.Provider;
                            retriedReplacement = true;
                            shouldRetry = true;
                            break;
                        }
                        catch (Exception ex) when (
                            !yieldedAny &&
                            !fellBack &&
                            provider != ExecutionProviders.Cpu &&
                            ex is not OperationCanceledException &&
                            !cancellationToken.IsCancellationRequested &&
                            CouldBeTheProvider(ex))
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
                        catch (Exception again) when (!yieldedAny && fellBack && again.GetType() == gpuFailureType)
                        {
                            Unlatch(previous, again);
                            throw;
                        }

                        if (!hasNext)
                            break;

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

                if (shouldRetry)
                    continue;

                if (!fellBack && !cancellationToken.IsCancellationRequested && totalSamples > 0 && rate > 0)
                    Record(Stopwatch.GetElapsedTime(started), (int)Math.Min(totalSamples, int.MaxValue), rate);
                yield break;
            }
        }
        finally
        {
            EndActiveCall();
        }
    }

    /// <summary>
    /// File one render against whichever provider produced it, as wall time over
    /// the duration of the audio it made — the same quantity the benchmark calls
    /// <c>Rtf</c>, so the two files can be compared directly.
    /// </summary>
    private void Record(TimeSpan wall, int samples, int sampleRate)
    {
        try
        {
            string provider;
            int threads;
            lock (_gate)
            {
                provider = _decision.Provider;
                threads = _decision.Threads;
                _usage ??= new UsageRecorder(
                    LinuxDataPaths.UsageStatsFile(_config.DataDir), _log);
            }

            double audioSeconds = samples / (double)sampleRate;
            if (audioSeconds <= 0) return;

            _usage.Add(provider, threads, wall.TotalSeconds / audioSeconds);
        }
        catch
        {
            // Bookkeeping must never be able to fail an utterance that has
            // already produced its audio.
        }
    }

    /// <summary>Write any buffered timings. Called when the daemon stops cleanly.</summary>
    public void FlushUsage()
    {
        UsageRecorder? usage;
        lock (_gate) usage = _usage;
        usage?.Flush();
    }

    /// <summary>
    /// Run one call against the current session and, if the GPU is what failed,
    /// rebuild on the CPU and run it again.
    ///
    /// <para><b>Why every entry point goes through here.</b> A GPU that has gone
    /// away fails at whichever call first touches the device, and which call that
    /// is depends on when it went away and on ORT's laziness — the session build
    /// (<see cref="ReevaluateWhenIdle"/>), the model load behind
    /// <see cref="SampleRate"/> or <see cref="PreloadAsync"/>, or the first
    /// <c>Run</c> inside <see cref="Synthesize"/>. 0.2.10 handled exactly the
    /// first of those. Both of the others were observed on one afternoon on one
    /// broken card, with two different and equally bad symptoms, so the rule is
    /// the surface and not the site.</para>
    ///
    /// <para><b>What went wrong on 2026-08-26.</b> An RTX A2000 entered "GPU
    /// requires reset" (nvidia-smi: ERR! across the board, Channel Repair
    /// Pending). The provider library still loaded, so
    /// <c>OrtSynthesizer.ProbeCuda</c> answered "available" — it asks whether the
    /// library loads, which is a different question from whether the device
    /// answers, and the device can leave at any time after it is asked anyway.
    /// The daemon reported <c>ModelLoaded: true</c> and "CUDA, 2 threads", and
    /// every hotkey press died on "CUDA failure 100: no CUDA-capable device is
    /// detected". No sound, no change, and the next press did the same thing.
    /// The user's report was that the hotkeys had stopped working.</para>
    ///
    /// <para><b>Latching on any non-cancellation exception is deliberate</b> and
    /// slightly over-broad. A fault that is really the text or the model will
    /// fail on the CPU too and propagate from the retry, with the GPU switched
    /// off until restart as the only side effect — a performance cost paid to
    /// keep this path simple. A recovery path with its own bugs is worse than a
    /// blunt one that works.</para>
    /// </summary>
    private T WithGpuFallback<T>(
        Func<ISynthesizer, T> call,
        CancellationToken cancellationToken = default,
        Action? onFallback = null)
    {
        // Captured under the gate and used outside it. An idle-time swap cannot
        // land under a render already inside Synthesize — the dispose that
        // follows one waits for in-flight renders (OrtSynthesizer.Dispose) — and
        // one that lands between this capture and the call is the
        // ObjectDisposedException case below. The mid-render swap replaces
        // _current only after the call it is recovering from has thrown.
        ISynthesizer current;
        ExecutionDecision previous;
        string provider;
        lock (_gate)
        {
            current = _current;
            previous = _decision;
            provider = previous.Provider;
        }

        bool retriedReplacement = false;
        while (true)
        {
            try
            {
                return call(current);
            }
            catch (ObjectDisposedException) when (
                !retriedReplacement && TryGetReplacement(current, out var replacement, out var newDecision))
            {
                // Not the GPU: a swap replaced the session between capture and use.
                current = replacement;
                previous = newDecision;
                provider = newDecision.Provider;
                retriedReplacement = true;
            }
            catch (Exception ex) when (
                provider != ExecutionProviders.Cpu &&
                ex is not OperationCanceledException &&
                !cancellationToken.IsCancellationRequested &&
                CouldBeTheProvider(ex))
            {
                var cpu = FallBackToCpu(ex, provider);
                if (cpu is null) throw;
                onFallback?.Invoke();

                try
                {
                    return call(cpu);
                }
                catch (Exception again) when (again.GetType() == ex.GetType())
                {
                    Unlatch(previous, again);
                    throw;
                }
            }
        }
    }

    private bool TryGetReplacement(
        ISynthesizer captured, out ISynthesizer replacement, out ExecutionDecision decision)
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

    /// <summary>
    /// Could this exception plausibly BE the execution provider failing?
    ///
    /// <para><b>Reported 2026-09-01, from a real log.</b> A
    /// <c>FileNotFoundException: Voice style not found for
    /// 'en_US-hfc_female-medium'</c> — a voice that was not where it was looked
    /// for, nothing whatever to do with CUDA — was caught by the bare
    /// <c>catch (Exception)</c> here and turned the GPU off for the rest of the
    /// session. The daemon then reported its provider as
    /// <c>"no GPU available — FileNotFoundException: Voice style not found"</c>,
    /// which is not a sentence about a GPU.</para>
    ///
    /// <para><b>A deny-list, not an allow-list, and deliberately.</b> The whole
    /// point of the fallback is to survive faults nobody predicted — a driver
    /// reset, an out-of-memory, a provider that throws something ORT has never
    /// documented. Naming what a GPU failure looks like would re-introduce the
    /// silence it exists to prevent. So the default stays "assume it might be the
    /// GPU", and only the kinds that CANNOT be are excluded: a file that is not
    /// there, a directory that is not there, and a caller passing something
    /// invalid. Those are the ones observed being misread.</para>
    /// </summary>
    internal static bool CouldBeTheProvider(Exception ex) => ex switch
    {
        FileNotFoundException => false,
        DirectoryNotFoundException => false,
        ArgumentException => false,
        _ => true,
    };

    /// <summary>
    /// Undo a fallback that the evidence has just refuted, and say so where the
    /// last line said the opposite.
    /// </summary>
    private void Unlatch(ExecutionDecision previous, Exception proof)
    {
        lock (_gate)
        {
            _gpuUnavailable = null;
            _pendingUnlatchReevaluate = true;
            _log($"inference: the CPU failed the same way ({proof.GetType().Name}), so " +
                 $"{ExecutionProviders.Display(previous.Provider)} was not the problem — " +
                 "it stays available and the error below is the real one");
        }
        // Rebuild is deferred to EndActiveCall() once the last active call unwinds
        // (_activeCalls == 0) and only if the session is idle, so we never dispose
        // _current underneath a concurrent call or mid-utterance.
    }

    private void EndActiveCall()
    {
        bool shouldReevaluate = false;
        lock (_gate)
        {
            _activeCalls--;
            if (_activeCalls == 0 && _pendingUnlatchReevaluate && !_disposed)
            {
                _pendingUnlatchReevaluate = false;
                shouldReevaluate = true;
            }
        }

        if (shouldReevaluate)
        {
            try { ReevaluateWhenIdle(); }
            catch { /* never mask an unwinding failure */ }
        }
    }

    /// <summary>
    /// One short phrase naming why the GPU is out, for the reason string that
    /// <c>status</c>, <c>config</c> and the tray tooltip all render.
    ///
    /// <para><b>Why this is not just the message.</b> ORT reports a CUDA fault as
    /// a single ~900-character line: two full C++ signatures, a source path, a
    /// line number and the expression that failed, with the one sentence a person
    /// needs — "CUDA failure 100: no CUDA-capable device is detected" — buried in
    /// the middle. <see cref="ExecutionDecision.Describe"/> puts this inside
    /// brackets after "CPU, 2 threads", so pasting the raw message there makes
    /// every status line unreadable and the tooltip useless.</para>
    ///
    /// <para>The full text still reaches the daemon log, which is where a fault
    /// is actually diagnosed. This is the version for the sentence.</para>
    /// </summary>
    internal static string Summarize(Exception ex)
    {
        string first = ex.Message.Split('\n')[0].Trim();

        // The informative fragment of an ORT CUDA failure, when there is one.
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

    /// <summary>
    /// Turn the GPU off for the life of the process and rebuild on the CPU, from
    /// inside a render rather than between them.
    /// </summary>
    /// <remarks>
    /// The class rule is "between utterances, never inside one", and this is the
    /// one deliberate exception. That rule protects the audio clock and the
    /// scheduled word boundaries, which are counted against a session that has
    /// already rendered; here the alternative is not a slightly wrong clock but
    /// no audio at all, and every chunk is an independent text-to-PCM call
    /// against the same model, so a chunk rendered on the CPU sounds like the
    /// chunk before it rendered on the GPU.
    /// </remarks>
    /// <returns>The CPU synthesizer to retry on, or null when even that failed.</returns>
    private ISynthesizer? FallBackToCpu(Exception cause, string failedProvider)
    {
        lock (_gate)
        {
            if (_disposed) return null;

            // A multi-chunk utterance can arrive here more than once — one render
            // per chunk was already in flight when the first one failed. The first
            // caller through does the work; the rest take the session it left.
            if (_decision.Provider == ExecutionProviders.Cpu) return _current;

            _gpuUnavailable = Summarize(cause);

            // The log gets the whole thing — it is the only place the C++ frames
            // and the failing expression are of any use, and a field report is
            // written from here.
            _log($"inference: {ExecutionProviders.Display(failedProvider)} failed in use " +
                 $"({cause.GetType().Name}: {cause.Message.Split('\n')[0].Trim()}); " +
                 $"falling back to the CPU and not retrying until restart");

            var previous = _decision;

            // Decide() has just been told the GPU is unavailable, so it returns a
            // CPU answer with the right thread count and an honest reason.
            var next = Decide();

            ISynthesizer built;
            try
            {
                built = _build(next.Threads, next.Provider);
            }
            catch (Exception ex)
            {
                // The CPU provider failing is a broken install, not a provider
                // problem. There is nothing left to speak with.
                _log($"inference: the CPU session failed to build too ({ex.GetType().Name}: " +
                     $"{ex.Message.Split('\n')[0].Trim()}); there is nothing left to speak with");
                return null;
            }

            var old = _current;
            _current = built;
            _decision = next;
            _builtInterOp = WantedInterOp;
            _hasLoadedSession = false;

            // Off the gate: tearing down a session on a wedged GPU can block, and
            // this one is by definition on a GPU that has just failed. Tracked under
            // _gate so Dispose() drains native teardown before process exit.
            TrackDisposeLocked(old, "the previous session");

            _log($"inference: {previous.Describe()} -> {next.Describe()}");
            return built;
        }
    }

    /// <summary>
    /// The other lazy-load site, and the one the daemon calls deliberately so the
    /// model is warm before the first press. <c>await</c> rather than returning
    /// the task, because <c>OrtSynthesizer</c> loads inside a <c>Task.Run</c> and
    /// a failure there surfaces on the await — returning the task unwrapped would
    /// hand the exception to a caller that is not the one holding the fallback.
    /// </summary>
    public async Task PreloadAsync(CancellationToken cancellationToken = default)
    {
        ISynthesizer current;
        ExecutionDecision previous;
        string provider;
        lock (_gate)
        {
            current = _current;
            previous = _decision;
            provider = previous.Provider;
            _activeCalls++;
        }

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
                catch (ObjectDisposedException) when (
                    !retriedReplacement && TryGetReplacement(current, out var replacement, out var newDecision))
                {
                    current = replacement;
                    previous = newDecision;
                    provider = newDecision.Provider;
                    retriedReplacement = true;
                }
                catch (Exception ex) when (
                    provider != ExecutionProviders.Cpu &&
                    ex is not OperationCanceledException &&
                    !cancellationToken.IsCancellationRequested &&
                    CouldBeTheProvider(ex))
                {
                    var cpu = FallBackToCpu(ex, provider);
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
                        Unlatch(previous, again);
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

    private void TrackDisposeLocked(ISynthesizer doomed, string what)
    {
        _backgroundDisposals.Track(() =>
        {
            try { doomed.Dispose(); }
            catch (Exception ex) { _log($"inference: releasing {what} failed: {ex.Message}"); }
        });
    }

    public void Dispose()
    {
        ISynthesizer current;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pendingUnlatchReevaluate = false;
            current = _current;
        }
        try { current.Dispose(); }
        finally { _backgroundDisposals.Drain(DisposeDrainTimeout); }
    }
}

/// <summary>
/// Whether the session can be interrupted for a provider switch. Deliberately
/// two states rather than the session's full state enum: the only question here
/// is "is anything in flight", and giving the switcher the whole enum invites it
/// to develop opinions about pausing.
/// </summary>
public enum SpeechStateProbe
{
    Idle,
    Busy,
}
