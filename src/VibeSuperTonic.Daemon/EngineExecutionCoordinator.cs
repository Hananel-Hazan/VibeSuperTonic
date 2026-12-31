using System.Collections.Concurrent;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Central per-engine execution policy coordinator for the Linux daemon.
///
/// <para>Resolves the active provider and intra-op thread count uniformly across all
/// registered engines (<see cref="EngineCapabilities.All"/>) via
/// <see cref="EngineExecutionPolicy.DecideForEngine"/>, tracks per-engine GPU fallback
/// latches, and wraps engines in <see cref="ResilientSynthesizer"/> so GPU build or
/// runtime faults recover seamlessly on CPU.</para>
/// </summary>
public sealed class EngineExecutionCoordinator
{
    private readonly HostConfig _config;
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
        string gpuProvider,
        string? startupGpuUnavailable,
        Action<string> log,
        string? voiceOverride = null,
        string? languageOverride = null,
        Func<int>? processorCount = null,
        Func<string>? powerState = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _gpuProvider = ExecutionProviders.IsGpu(gpuProvider) ? gpuProvider : ExecutionProviders.Cuda;
        _startupGpuUnavailable = startupGpuUnavailable;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _voiceOverride = voiceOverride;
        _languageOverride = languageOverride;
        _processorCount = processorCount ?? (() => Environment.ProcessorCount);
        _powerState = powerState ?? MachineFacts.PowerState;
    }

    /// <summary>Installed GPU provider pack (<c>cuda</c>, <c>openvino</c>, <c>webgpu</c>).</summary>
    public string GpuProvider => _gpuProvider;

    /// <summary>Startup GPU unavailability reason, or <c>null</c> if GPU initialized cleanly.</summary>
    public string? StartupGpuUnavailable => _startupGpuUnavailable;

    /// <summary>Current ONNX inter-op thread count from <c>settings.json</c>.</summary>
    public int InterOpThreads => CpuBudget.InterOpThreads(_config.Settings.OnnxInterOpThreads);

    /// <summary>
    /// CPU intra-op thread count for auxiliary ONNX phonemizers (Phonikud, RenikudPlus),
    /// calculated via <see cref="CpuBudget.WorkerIntraOpThreads"/>.
    /// </summary>
    public int AuxiliaryCpuThreads =>
        CpuBudget.WorkerIntraOpThreads(_config.Settings.MaxCpuPercent, _processorCount());

    /// <summary>Record a per-engine GPU build or runtime failure so subsequent loads stay on CPU.</summary>
    public void LatchEngineGpuOff(VoiceEngine engine, string reason)
    {
        if (engine == VoiceEngine.Unspecified) return;
        _engineGpuFallbacks[engine] = string.IsNullOrWhiteSpace(reason) ? "GPU runtime failure" : reason;
    }

    /// <summary>Clear a per-engine GPU fallback latch (e.g. when CPU failed with the exact same error).</summary>
    public void UnlatchEngineGpu(VoiceEngine engine) =>
        _engineGpuFallbacks.TryRemove(engine, out _);

    /// <summary>Whether <paramref name="engine"/> has latched GPU off for the remainder of this process.</summary>
    public bool IsEngineGpuLatchedOff(VoiceEngine engine) =>
        _engineGpuFallbacks.ContainsKey(engine);

    /// <summary>Current GPU unavailability reason for <paramref name="engine"/> (runtime latch or startup failure).</summary>
    public string? GpuUnavailableFor(VoiceEngine engine) =>
        _engineGpuFallbacks.TryGetValue(engine, out string? latched)
            ? latched
            : _startupGpuUnavailable;

    /// <summary>Sweepable GPU providers for <paramref name="engine"/> (empty if unavailable or latched off).</summary>
    public IReadOnlyList<string> SweepableGpuProviders(VoiceEngine engine) =>
        _startupGpuUnavailable is null && !IsEngineGpuLatchedOff(engine)
            ? [_gpuProvider]
            : [];

    /// <summary>True while startup GPU checks passed and no engine slot has latched GPU off.</summary>
    public bool IsGpuHealthy =>
        _startupGpuUnavailable is null && _engineGpuFallbacks.IsEmpty;

    /// <summary>Write any buffered render timings to <c>usage-stats.json</c>.</summary>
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
        var descriptor = EngineCapabilities.For(engine);
        var settings = _config.Settings;
        string power = _powerState();
        _engineGpuFallbacks.TryGetValue(engine, out string? fallbackReason);

        int procCount = _processorCount();
        var (engineProfile, engineMachine) = LoadProfileAndMachine(
            descriptor, precision, procCount, power);

        return EngineExecutionPolicy.DecideForEngine(
            descriptor: descriptor,
            precision: precision,
            engineProfile: engineProfile,
            engineMachineNow: engineMachine,
            maxCpuPercent: settings.MaxCpuPercent,
            processorCount: procCount,
            preference: settings.Provider,
            gpuUnavailable: _startupGpuUnavailable,
            powerState: power,
            gpuOnBattery: settings.GpuOnBattery,
            gpuProvider: _gpuProvider,
            engineGpuFallbackReason: fallbackReason);
    }

    /// <summary>
    /// Build a resilient synthesizer for <paramref name="engine"/> according to
    /// <see cref="Decide"/>, wrapped in <see cref="ResilientSynthesizer"/> so GPU build
    /// or runtime inference faults seamlessly fall back to CPU.
    /// </summary>
    public ISynthesizer BuildWithFallback(
        VoiceEngine engine,
        string? precision,
        Func<string, int, int, ISynthesizer> factory,
        Func<SpeechStateProbe>? sessionIdle = null,
        bool enableIdleReevaluate = false)
    {
        ArgumentNullException.ThrowIfNull(factory);

        var decision = Decide(engine, precision);
        int interOp = InterOpThreads;
        string label = EngineCapabilities.For(engine).Key;

        return new ResilientSynthesizer(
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
            usage: GetUsageRecorder(),
            reevaluateDecision: enableIdleReevaluate ? () => Decide(engine, precision) : null,
            wantedInterOp: () => InterOpThreads,
            sessionIdle: sessionIdle,
            unlatchReevaluateDecision: () => Decide(engine, precision));
    }

    private (BenchmarkProfile? Profile, BenchmarkMachine? Machine) LoadProfileAndMachine(
        EngineDescriptor descriptor, string? precision, int processorCount, string powerState)
    {
        try
        {
            string resolvedPrecision = descriptor.ResolvePrecision(precision);
            string voiceForEngine = _config.ResolveVoiceForEngine(descriptor.Engine, _voiceOverride);
            var machine = MachineFacts.Current(
                _config.ModelsRoot,
                _config.TotalStepFor(voiceForEngine),
                voiceForEngine,
                _languageOverride ?? _config.Settings.Language,
                engine: descriptor.Key,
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
