using System.Collections.Concurrent;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Central per-engine execution policy coordinator for the Linux daemon.
///
/// <para>Resolves the active provider and intra-op thread count for every engine
/// (Supertonic, Kokoro, Piper, Phonon, BlueTTS) without forcing CPU engines to
/// inherit Supertonic's GPU thread count, tracks per-engine GPU fallback latches,
/// and wraps GPU-eligible non-Supertonic engines in
/// <see cref="EngineGpuFallbackSynthesizer"/> so GPU build or runtime faults fall
/// back seamlessly to CPU.</para>
/// </summary>
public sealed class EngineExecutionCoordinator
{
    private readonly HostConfig _config;
    private readonly ProviderSwitchingSynthesizer? _supertonicSwitcher;
    private readonly string _gpuProvider;
    private readonly string? _startupGpuUnavailable;
    private readonly Action<string> _log;
    private readonly Func<int> _processorCount;
    private readonly Func<string> _powerState;
    private readonly string? _voiceOverride;
    private readonly string? _languageOverride;

    private readonly ConcurrentDictionary<VoiceEngine, string> _engineGpuFallbacks = new();
    private readonly object _profileGate = new();
    private readonly object _usageGate = new();
    private BenchmarkProfile? _cachedRawProfile;
    private long _profileMtime = long.MinValue;
    private bool _profileLoadedOnce;
    private UsageRecorder? _usage;

    public EngineExecutionCoordinator(
        HostConfig config,
        ProviderSwitchingSynthesizer? supertonicSwitcher,
        string gpuProvider,
        string? startupGpuUnavailable,
        Action<string> log,
        string? voiceOverride = null,
        string? languageOverride = null,
        Func<int>? processorCount = null,
        Func<string>? powerState = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _supertonicSwitcher = supertonicSwitcher;
        _gpuProvider = ExecutionProviders.IsGpu(gpuProvider) ? gpuProvider : ExecutionProviders.Cuda;
        _startupGpuUnavailable = startupGpuUnavailable;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _voiceOverride = voiceOverride;
        _languageOverride = languageOverride;
        _processorCount = processorCount ?? (() => Environment.ProcessorCount);
        _powerState = powerState ?? MachineFacts.PowerState;
    }

    /// <summary>Current ONNX inter-op thread count from <c>settings.json</c>.</summary>
    public int InterOpThreads => CpuBudget.InterOpThreads(_config.Settings.OnnxInterOpThreads);

    /// <summary>
    /// CPU intra-op thread count for auxiliary ONNX phonemizers (Phonikud, RenikudPlus),
    /// independent of Supertonic's GPU benchmark thread count.
    /// </summary>
    public int AuxiliaryCpuThreads =>
        CpuBudget.NonSupertonicIntraOpThreads(_config.Settings.MaxCpuPercent, _processorCount());

    /// <summary>Record a per-engine GPU build or runtime failure so subsequent loads stay on CPU.</summary>
    public void LatchEngineGpuOff(VoiceEngine engine, string reason)
    {
        if (engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified) return;
        _engineGpuFallbacks[engine] = string.IsNullOrWhiteSpace(reason) ? "GPU runtime failure" : reason;
    }

    /// <summary>Clear a per-engine GPU fallback latch (e.g. when CPU failed with the exact same error).</summary>
    public void UnlatchEngineGpu(VoiceEngine engine) =>
        _engineGpuFallbacks.TryRemove(engine, out _);

    /// <summary>Whether <paramref name="engine"/> has latched GPU off for the remainder of this process.</summary>
    public bool IsEngineGpuLatchedOff(VoiceEngine engine) =>
        _engineGpuFallbacks.ContainsKey(engine);

    /// <summary>
    /// True while both the Supertonic GPU path (if active) and every non-Supertonic
    /// engine slot have no startup unavailability or runtime GPU fallback latch.
    /// </summary>
    public bool IsGpuHealthy =>
        (_supertonicSwitcher is not null ? _supertonicSwitcher.GpuUnavailable : _startupGpuUnavailable) is null
        && _engineGpuFallbacks.IsEmpty;

    /// <summary>Write any buffered non-Supertonic render timings to <c>usage-stats.json</c>.</summary>
    public void FlushUsage()
    {
        UsageRecorder? usage;
        lock (_usageGate) usage = _usage;
        usage?.Flush();
    }

    private UsageRecorder GetUsageRecorder()
    {
        lock (_usageGate)
            return _usage ??= new UsageRecorder(LinuxDataPaths.UsageStatsFile(_config.DataDir), _log);
    }

    /// <summary>Resolve the current <see cref="ExecutionDecision"/> for <paramref name="engine"/> at <paramref name="precision"/>.</summary>
    public ExecutionDecision Decide(VoiceEngine engine, string? precision = null)
    {
        if (engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified && _supertonicSwitcher is not null)
            return _supertonicSwitcher.Decision;

        var settings = _config.Settings;
        string? gpuUnavailable = _supertonicSwitcher is not null
            ? _supertonicSwitcher.GpuUnavailable
            : _startupGpuUnavailable;
        string power = _powerState();
        _engineGpuFallbacks.TryGetValue(engine, out string? fallbackReason);

        int procCount = _processorCount();
        var (supertonicProfile, supertonicMachine) = LoadProfileAndMachine(
            VoiceEngine.Supertonic, EngineCapabilities.Supertonic.DefaultPrecision, procCount, power);
        var (engineProfile, engineMachine) = LoadProfileAndMachine(
            engine, precision, procCount, power);

        return EngineExecutionPolicy.DecideForEngine(
            engine: engine,
            precision: precision,
            storedSupertonicProfile: supertonicProfile,
            supertonicMachineNow: supertonicMachine,
            maxCpuPercent: settings.MaxCpuPercent,
            processorCount: procCount,
            preference: settings.Provider,
            gpuUnavailable: gpuUnavailable,
            powerState: power,
            gpuOnBattery: settings.GpuOnBattery,
            gpuProvider: _gpuProvider,
            engineGpuFallbackReason: fallbackReason,
            engineProfile: engineProfile,
            engineMachineNow: engineMachine);
    }

    /// <summary>
    /// Build a non-Supertonic synthesizer according to <see cref="Decide"/>, automatically
    /// wrapping GPU-eligible engines in <see cref="EngineGpuFallbackSynthesizer"/> so any
    /// GPU session-build or runtime inference failure seamlessly recovers on CPU.
    /// </summary>
    public ISynthesizer BuildWithFallback(
        VoiceEngine engine,
        string? precision,
        Func<string, int, int, ISynthesizer> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        var decision = Decide(engine, precision);
        int interOp = InterOpThreads;
        string label = EngineCapabilities.For(engine).Key;

        // CPU-only decisions need no fallback decorator unless this engine is GPU-eligible,
        // yet wrapping all non-Supertonic engines with EngineGpuFallbackSynthesizer gives
        // uniform IExecutionDecisionSource telemetry for status/config/diagnostics.
        return new EngineGpuFallbackSynthesizer(
            engineLabel: label,
            initialDecision: decision,
            interOpThreads: interOp,
            build: factory,
            cpuFallbackDecision: () => Decide(engine, precision) switch
            {
                { Provider: ExecutionProviders.Cpu } cpu => cpu,
                var other => new ExecutionDecision(
                    other.Threads,
                    ExecutionProviders.Cpu,
                    _engineGpuFallbacks.TryGetValue(engine, out var why)
                        ? $"GPU fallback — {why}"
                        : "GPU fallback",
                    FromProfile: false),
            },
            onGpuLatchedOff: reason => LatchEngineGpuOff(engine, reason),
            onGpuUnlatched: () => UnlatchEngineGpu(engine),
            log: _log,
            usage: GetUsageRecorder());
    }

    private (BenchmarkProfile? Profile, BenchmarkMachine? Machine) LoadProfileAndMachine(
        VoiceEngine engine, string? precision, int processorCount, string powerState)
    {
        try
        {
            string engineKey = EngineCapabilities.KeyFor(engine);
            string resolvedPrecision = EngineCapabilities.For(engine).ResolvePrecision(precision);
            string voiceForEngine = _config.ResolveVoiceForEngine(engine, _voiceOverride);
            var machine = MachineFacts.Current(
                _config.ModelsRoot,
                _config.TotalStepFor(voiceForEngine),
                voiceForEngine,
                _languageOverride ?? _config.Settings.Language,
                engine: engineKey,
                precision: resolvedPrecision) with
            {
                LogicalProcessors = Math.Max(1, processorCount),
                PowerState = powerState,
            };

            string path = LinuxDataPaths.BenchmarkFile(_config.DataDir);
            long mtime = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : long.MinValue;
            BenchmarkProfile? raw;
            lock (_profileGate)
            {
                if (!_profileLoadedOnce || mtime != _profileMtime)
                {
                    _profileMtime = mtime;
                    _profileLoadedOnce = true;
                    _cachedRawProfile = mtime == long.MinValue ? null : BenchmarkStore.Load(path);
                }
                raw = _cachedRawProfile;
            }

            BenchmarkProfile? matched = raw is null ? null : BenchmarkStore.SelectFor(raw, machine);
            return (matched, machine);
        }
        catch
        {
            return (null, null);
        }
    }
}
