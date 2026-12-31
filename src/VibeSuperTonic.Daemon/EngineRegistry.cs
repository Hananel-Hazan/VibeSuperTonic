using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Piper;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// One lightweight synthetic warmup pass executed at the end of
/// <see cref="EngineRegistry.PreloadAsync"/> while idle to eliminate first-press
/// GPU kernel JIT, voice-style, and phonemizer cold stalls.
/// </summary>
public readonly record struct PreloadWarmupStep(
    string Text,
    SynthesisOptions Options,
    bool GpuOnly = true);

/// <summary>
/// Pluggable backend factory registered with <see cref="EngineRegistry"/> for one
/// <see cref="VoiceEngine"/>.
///
/// <para>Adding Kokoro, Phonon, BlueTTS, or a future engine implements this
/// interface and registers it with <see cref="EngineRegistry.RegisterProvider"/>
/// without touching routing, pinning, LRU eviction, or idle-unload logic.</para>
/// </summary>
public interface IEngineProvider
{
    VoiceEngine Engine { get; }
    string Key { get; }

    /// <summary>True when <paramref name="voice"/> is installed and served by this provider.</summary>
    bool OwnsVoice(VoiceId voice);

    /// <summary>
    /// Canonical resident-slot key for <paramref name="voice"/> at <paramref name="precision"/>
    /// (e.g. <c>"piper:en_US-lessac-medium"</c>, <c>"kokoro:fp32"</c>, <c>"phonon:int8"</c>).
    /// </summary>
    string SlotKey(VoiceId voice, string? precision);

    /// <summary>Estimated resident RAM in MiB for the slot, used by LRU eviction.</summary>
    int EstimatedRamMb(VoiceId voice, string? precision);

    /// <summary>Known native sample rate in Hz without loading the ONNX model, or 0 if unknown.</summary>
    int KnownSampleRate(VoiceId voice);

    /// <summary>Whether instances built by this provider can stream blocks incrementally.</summary>
    bool SupportsStreaming => EngineCapabilities.For(Engine).SupportsStreaming;

    /// <summary>
    /// Whether <see cref="EngineRegistry"/> owns and should dispose instances built by
    /// <see cref="Create"/>. False for caller-owned singletons such as Supertonic's
    /// <see cref="ProviderSwitchingSynthesizer"/>.
    /// </summary>
    bool OwnsInstances => true;

    /// <summary>
    /// Build a synthesizer for <paramref name="voice"/>. Invoked <b>outside</b>
    /// <see cref="EngineRegistry"/>'s state lock (serialized per slot key via a
    /// <see cref="SemaphoreSlim"/>), so multi-second ONNX session loads never block
    /// other engines or IPC status queries.
    /// </summary>
    ISynthesizer Create(VoiceId voice, string? precision);

    /// <summary>Release an externally owned singleton or shared auxiliary model when idle (e.g. Supertonic, Phonikud).</summary>
    bool TryUnloadExternal() => false;

    /// <summary>
    /// Release an externally owned singleton or shared auxiliary model when idle, verifying
    /// an optional caller predicate <paramref name="canUnload"/> before committing the unload.
    /// </summary>
    bool TryUnloadExternal(Func<bool>? canUnload) =>
        (canUnload is null || canUnload()) && TryUnloadExternal();

    /// <summary>True when an externally owned singleton or shared auxiliary model currently holds resident weights.</summary>
    bool IsExternalResident() => false;

    /// <summary>Estimated resident RAM in MiB for the external/shared resource when loaded.</summary>
    int ExternalResidentRamMb => IsExternalResident() ? ExternalEstimatedRamMb : 0;

    /// <summary>Expected RAM in MiB of the external/shared resource once lazily loaded (used to reserve LRU headroom).</summary>
    int ExternalEstimatedRamMb => EstimatedRamMb(new VoiceId(Engine, ""), null);

    /// <summary>Display/telemetry label for the external/shared resource (e.g. <c>"supertonic"</c>, <c>"phonikud"</c>).</summary>
    string ExternalResidentName => Key;

    /// <summary>True when <paramref name="voice"/> relies on this provider's external/shared resource.</summary>
    bool UsesExternalResource(VoiceId voice) => !OwnsInstances;

    /// <summary>Invalidate any cached on-disk voice discovery for this provider.</summary>
    void InvalidateStore() { }

    /// <summary>Desired execution decision (provider, threads, reason) for this engine right now, or null if unmanaged.</summary>
    ExecutionDecision? ResolveExecution(string? precision) => null;

    /// <summary>Desired ONNX inter-op thread count right now, or 0 if unmanaged.</summary>
    int ResolveInterOpThreads() => 0;

    /// <summary>True when this provider can construct isolated benchmark sessions pinned to a requested provider and thread count.</summary>
    bool SupportsBenchmark => false;

    /// <summary>
    /// Construct an isolated <see cref="ISynthesizer"/> pinned to exact <paramref name="intraOpThreads"/>
    /// and <paramref name="provider"/> (with no silent GPU-to-CPU fallback) for machine benchmarking.
    /// </summary>
    ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider) =>
        throw new NotSupportedException($"{Key} provider does not support isolated benchmark sessions.");
}

/// <summary>Provider adapter for the caller-owned Supertonic synthesizer.</summary>
public sealed class SupertonicEngineProvider : IEngineProvider
{
    private readonly ISynthesizer _supertonic;
    private readonly ProviderSwitchingSynthesizer? _switcher;
    private readonly Func<int, string, ISynthesizer>? _buildForBenchmark;

    public SupertonicEngineProvider(
        ISynthesizer supertonic,
        ProviderSwitchingSynthesizer? switcher = null,
        Func<int, string, ISynthesizer>? buildForBenchmark = null)
    {
        _supertonic = supertonic ?? throw new ArgumentNullException(nameof(supertonic));
        _switcher = switcher ?? supertonic as ProviderSwitchingSynthesizer;
        _buildForBenchmark = buildForBenchmark;
    }

    public VoiceEngine Engine => VoiceEngine.Supertonic;
    public string Key => EngineCapabilities.Supertonic.Key;
    public bool OwnsInstances => false;

    public bool OwnsVoice(VoiceId voice) => voice.Engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified;
    public string SlotKey(VoiceId voice, string? precision) => Key;
    public int EstimatedRamMb(VoiceId voice, string? precision) => EngineCapabilities.Supertonic.EstimatedRamMb(precision);
    public int KnownSampleRate(VoiceId voice) => 0;
    public ISynthesizer Create(VoiceId voice, string? precision) => _supertonic;
    public bool TryUnloadExternal() => _switcher?.TryUnloadWhenIdle() ?? false;
    public bool TryUnloadExternal(Func<bool>? canUnload) => _switcher?.TryUnloadWhenIdle(canUnload) ?? false;
    public bool IsExternalResident() => _switcher?.IsSessionLoaded ?? false;
    internal bool DropStyle(string voiceId) =>
        _switcher?.DropStyle(voiceId)
        ?? (_supertonic as Onnx.Ort.OrtSynthesizer)?.DropStyle(voiceId)
        ?? false;
    public ExecutionDecision? ResolveExecution(string? precision) => _switcher?.Decision;
    public int ResolveInterOpThreads() => _switcher?.InterOpThreads ?? 0;
    public bool SupportsBenchmark => _buildForBenchmark is not null;
    public ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider) =>
        _buildForBenchmark is not null
            ? _buildForBenchmark(intraOpThreads, provider)
            : throw new NotSupportedException("Supertonic benchmark backend is not configured.");
}

/// <summary>Provider adapter for installed Piper (espeak-ng or Phonikud) voices.</summary>
public sealed class PiperEngineProvider : IEngineProvider
{
    private readonly PiperVoiceStore _store;
    private readonly Func<string, ISynthesizer> _buildPiper;
    private readonly Func<string, string, int, int, ISynthesizer>? _buildPiperForBenchmark;
    private readonly Func<bool>? _isPhonikudResident;
    private readonly Func<bool>? _tryUnloadPhonikud;
    private readonly Func<Func<bool>?, bool>? _tryUnloadPhonikudGuarded;
    private readonly Func<int>? _phonikudRamMb;
    private readonly Func<string?, ExecutionDecision>? _resolveExecution;
    private readonly Func<int>? _resolveInterOp;

    public PiperEngineProvider(
        PiperVoiceStore store,
        Func<string, ISynthesizer> buildPiper,
        Func<bool>? isPhonikudResident = null,
        Func<bool>? tryUnloadPhonikud = null,
        Func<int>? phonikudRamMb = null,
        Func<Func<bool>?, bool>? tryUnloadPhonikudGuarded = null,
        Func<string?, ExecutionDecision>? resolveExecution = null,
        Func<int>? resolveInterOp = null,
        Func<string, string, int, int, ISynthesizer>? buildPiperForBenchmark = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _buildPiper = buildPiper ?? throw new ArgumentNullException(nameof(buildPiper));
        _buildPiperForBenchmark = buildPiperForBenchmark;
        _isPhonikudResident = isPhonikudResident;
        _tryUnloadPhonikud = tryUnloadPhonikud;
        _tryUnloadPhonikudGuarded = tryUnloadPhonikudGuarded;
        _phonikudRamMb = phonikudRamMb;
        _resolveExecution = resolveExecution;
        _resolveInterOp = resolveInterOp;
    }

    public PiperVoiceStore Store => _store;
    public VoiceEngine Engine => VoiceEngine.Piper;
    public string Key => EngineCapabilities.Piper.Key;

    public bool OwnsVoice(VoiceId voice) =>
        voice.MayBePiper && _store.ModelPath(voice.Bare) is not null;

    public string SlotKey(VoiceId voice, string? precision) =>
        $"piper:{voice.Bare.ToLowerInvariant()}";

    public int EstimatedRamMb(VoiceId voice, string? precision) =>
        EngineCapabilities.Piper.EstimatedRamMb(precision);

    public int KnownSampleRate(VoiceId voice) =>
        _store.Config(voice.Bare)?.SampleRate ?? 0;

    public bool IsExternalResident() => _isPhonikudResident?.Invoke() ?? false;

    public int ExternalEstimatedRamMb =>
        _phonikudRamMb?.Invoke() is > 0 and var mb ? mb : PhonikudAssets.DefaultEstimatedRamMb;

    public int ExternalResidentRamMb =>
        IsExternalResident() ? ExternalEstimatedRamMb : 0;

    public string ExternalResidentName => PhonikudAssets.DependencyId;

    public bool TryUnloadExternal() =>
        _tryUnloadPhonikudGuarded?.Invoke(null) ?? _tryUnloadPhonikud?.Invoke() ?? false;

    public bool TryUnloadExternal(Func<bool>? canUnload)
    {
        if (_tryUnloadPhonikudGuarded is not null)
            return _tryUnloadPhonikudGuarded(canUnload);
        if (canUnload is not null && !canUnload())
            return false;
        return _tryUnloadPhonikud?.Invoke() ?? false;
    }

    public bool UsesExternalResource(VoiceId voice) =>
        !string.IsNullOrWhiteSpace(voice.Bare) && _store.Config(voice.Bare)?.IsPhonikud == true;

    public ISynthesizer Create(VoiceId voice, string? precision)
    {
        string? modelPath = _store.ModelPath(voice.Bare);
        if (modelPath is null)
            throw new InvalidOperationException($"Piper voice '{voice.Bare}' is not installed.");
        return _buildPiper(modelPath);
    }

    public void InvalidateStore() => _store.Invalidate();
    public ExecutionDecision? ResolveExecution(string? precision) => _resolveExecution?.Invoke(precision);
    public int ResolveInterOpThreads() => _resolveInterOp?.Invoke() ?? 0;
    public bool SupportsBenchmark => _buildPiperForBenchmark is not null;

    public ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider)
    {
        if (_buildPiperForBenchmark is null)
            throw new NotSupportedException("Piper benchmark backend is not configured.");
        string? modelPath = _store.ModelPath(voice.Bare);
        if (modelPath is null)
            throw new InvalidOperationException($"Piper voice '{voice.Bare}' is not installed.");
        int interOp = _resolveInterOp?.Invoke() is > 0 and var v ? v : 1;
        return _buildPiperForBenchmark(modelPath, provider, intraOpThreads, interOp);
    }
}

/// <summary>
/// Pluggable multi-engine synthesizer registry with:
/// <list type="bullet">
///   <item><b>Lock-free ONNX session loading</b> outside <c>_gate</c> with per-slot
///   <see cref="SemaphoreSlim"/> deduplication so slow cold loads never block IPC or
///   other engines.</item>
///   <item><b>RAM-budgeted LRU eviction</b> (<c>MaxResidentModelMb</c>: default 2560 MB
///   on 64-bit, 750 MB on 32-bit) that never evicts pinned or active sessions.</item>
///   <item><b>Context-aware idle unload</b> (<c>IdleUnloadSeconds</c>: default 300 s,
///   automatically suppressed for 10 minutes after any Speech Dispatcher render so
///   Orca never pays a cold reload).</item>
///   <item><b>Exact <see cref="EngineLease"/> pin/retire/off-gate disposal</b> semantics
///   and full <see cref="IStreamingSynthesizer"/> + <see cref="ISynthesizer.SynthesizeDetailed"/>
///   forwarding.</item>
/// </list>
/// </summary>
public class EngineRegistry : IStreamingSynthesizer
{
    public const int DefaultMaxResidentModelMb64 = 2560;
    public const int DefaultMaxResidentModelMb32 = 750;
    public const int DefaultIdleUnloadSeconds = 300;
    public static readonly TimeSpan SpeechdSuppressionWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan IdleSweepInterval = TimeSpan.FromSeconds(30);
    private const int MaxCommitStoreRetries = 8;

    public static int DefaultMaxResidentModelMb =>
        Environment.Is64BitProcess ? DefaultMaxResidentModelMb64 : DefaultMaxResidentModelMb32;

    private sealed class LoadedSlot
    {
        public required string SlotKey { get; init; }
        public required VoiceEngine Engine { get; init; }
        public required string? BareVoice { get; init; }
        public required ISynthesizer Synth { get; init; }
        public required int SampleRate { get; init; }
        public required int EstimatedRamMb { get; init; }
        public required bool OwnedByRegistry { get; init; }
        public required bool UsesExternalResource { get; set; }
        public required string Precision { get; init; }
        public string? InitialExecutionSignature { get; init; }
        public long LastUsedMs;

        public string? CurrentExecutionSignature =>
            Synth is IExecutionDecisionSource src
                ? FormatExecutionSignature(src.CurrentDecision, src.InterOpThreads)
                : InitialExecutionSignature;
    }

    private static string? FormatExecutionSignature(ExecutionDecision? decision, int interOp) =>
        decision is null ? null : $"{decision.Provider}|{decision.Threads}|{interOp}";

    private static string? ComputeExecutionSignature(IEngineProvider provider, string? precision)
    {
        var dec = provider.ResolveExecution(precision);
        return dec is null ? null : FormatExecutionSignature(dec, provider.ResolveInterOpThreads());
    }

    /// <summary>Caller holds <c>_gate</c>. Retires an unpinned slot whose execution policy moved (e.g. AC <-> battery or settings change).</summary>
    private bool TryRetireStaleSlotLocked(LoadedSlot slot, string? wantedExecSig)
    {
        if (wantedExecSig is null) return false;
        string? curSig = slot.CurrentExecutionSignature;
        if (curSig is null || string.Equals(curSig, wantedExecSig, StringComparison.Ordinal))
            return false;
        // Never retire a pinned slot, and never retire the currently active slot while
        // SpeechSession is speaking. Unpinned non-current auxiliary slots (e.g. a secondary
        // language slot during mixed-language reading after unplugging AC) can safely retire.
        if (_pins.ContainsKey(slot.Synth))
            return false;
        if (ReferenceEquals(_current, slot.Synth) && _sessionIdle() != SpeechStateProbe.Idle)
            return false;

        _slots.Remove(slot.SlotKey);
        if (ReferenceEquals(_current, slot.Synth))
        {
            _current = _supertonic;
            _currentEngine = VoiceEngine.Supertonic;
            _currentVoiceBare = null;
            _currentSlotKey = null;
            _currentSampleRate = 0;
        }
        if (slot.OwnedByRegistry)
            DisposeOffGate(slot.Synth, $"rebuilding {slot.SlotKey} for new execution policy");
        _log($"engine: rebuilding '{slot.SlotKey}' ({curSig} -> {wantedExecSig})");
        return true;
    }

    private readonly ISynthesizer _supertonic;
    private readonly PiperVoiceStore _piperStore;
    private readonly Func<string, ISynthesizer> _buildPiper;
    private readonly Func<SpeechStateProbe> _sessionIdle;
    private readonly Action<string> _log;
    private readonly Func<long> _nowMs;
    private readonly Func<int> _maxResidentModelMb;
    private readonly Func<int> _idleUnloadSeconds;
    private readonly Func<string, string?> _precisionForVoice;
    private readonly Func<VoiceEngine, string?, IReadOnlyList<PreloadWarmupStep>>? _resolveWarmupSteps;
    private readonly bool _evictPreviousPiperOnSelect;

    private readonly object _gate = new();
    private readonly BackgroundWorkTracker _backgroundWork = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<VoiceEngine, IEngineProvider> _providers = new();
    private readonly Dictionary<string, LoadedSlot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _slotLoadGates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Engines currently held by an active render or calibration, and their refcount.</summary>
    private readonly Dictionary<ISynthesizer, int> _pins = new(ReferenceEqualityComparer.Instance);

    /// <summary>Swapped/evicted while pinned: disposed off-gate when the last pin releases.</summary>
    private readonly HashSet<ISynthesizer> _retired = new(ReferenceEqualityComparer.Instance);

    private sealed class PinnedVoiceKeyComparer : IEqualityComparer<(VoiceEngine Engine, string Bare)>
    {
        public static readonly PinnedVoiceKeyComparer Instance = new();
        public bool Equals((VoiceEngine Engine, string Bare) x, (VoiceEngine Engine, string Bare) y) =>
            x.Engine == y.Engine && string.Equals(x.Bare, y.Bare, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((VoiceEngine Engine, string Bare) obj) =>
            HashCode.Combine(obj.Engine, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Bare));
    }

    /// <summary>Voices a render is currently speaking through, for <see cref="IsRendering"/>.</summary>
    private readonly Dictionary<(VoiceEngine Engine, string Bare), int> _pinnedVoices = new(PinnedVoiceKeyComparer.Instance);

    /// <summary>Active render-lease refcount per engine, for <see cref="IsEngineRendering"/>.</summary>
    private readonly Dictionary<VoiceEngine, int> _pinnedEngineRenders = new();

    /// <summary>Refcount of pinned leases relying on each engine's shared external resource (e.g. Phonikud).</summary>
    private readonly Dictionary<VoiceEngine, int> _pinnedExternals = new();

    /// <summary>External shared resources requested for unload while pinned; unloaded off-gate on last release.</summary>
    private readonly HashSet<VoiceEngine> _retiredExternals = new();

    /// <summary>Voices whose Piper calibration has been attempted, so failures do not retry per press.</summary>
    private readonly HashSet<string> _calibrationAttempted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _calibrationTokens = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct ExternalUnloadRequest(
        IEngineProvider Provider,
        long Generation,
        bool FromIdleSweep,
        bool ExplicitUnload = false);

    private ISynthesizer _current;
    private VoiceEngine _currentEngine = VoiceEngine.Supertonic;
    private string? _currentVoiceBare;
    private string? _currentSlotKey;
    private int _currentSampleRate;
    private long _storeMutationGeneration;
    private long _anyActivityGeneration;
    private readonly Dictionary<VoiceEngine, long> _externalUseGeneration = new();
    private long _lastActivityMs;
    private long _lastSpeechdActivityMs = long.MinValue;
    private readonly Timer? _idleTimer;
    private bool _disposed;

    /// <summary>Installed Piper voices store, exposed for install/remove invalidation.</summary>
    public PiperVoiceStore Voices => _piperStore;

    /// <summary>Deterministic test hook invoked right after <see cref="MaySaveCalibration"/> and before <c>TrySave</c>.</summary>
    internal Action<string>? BeforeCalibrationSaveForTest { get; set; }

    /// <summary>Deterministic test hook invoked inside calibration kickoff after path resolution and before mutating registry state.</summary>
    internal Action<string>? BeforeCalibrationKickoffForTest { get; set; }

    /// <summary>Bounded wait used by <see cref="Dispose"/> to drain off-gate background disposals and unloads.</summary>
    internal TimeSpan BackgroundDisposeDrainTimeout { get; set; } = BackgroundWorkTracker.DefaultDrainTimeout;

    public EngineRegistry(
        ISynthesizer supertonic,
        PiperVoiceStore piperStore,
        Func<string, ISynthesizer> buildPiper,
        Func<SpeechStateProbe> sessionIdle,
        Action<string> log,
        Func<int>? maxResidentModelMb = null,
        Func<int>? idleUnloadSeconds = null,
        Func<string, string?>? precisionForVoice = null,
        Func<long>? nowMs = null,
        bool evictPreviousPiperOnSelect = false,
        bool startIdleTimer = true,
        ProviderSwitchingSynthesizer? supertonicSwitcher = null,
        Func<bool>? isPhonikudResident = null,
        Func<bool>? tryUnloadPhonikud = null,
        Func<int>? phonikudRamMb = null,
        Func<Func<bool>?, bool>? tryUnloadPhonikudGuarded = null,
        Func<string?, ExecutionDecision>? resolvePiperExecution = null,
        Func<int>? resolvePiperInterOp = null,
        Func<VoiceEngine, string?, IReadOnlyList<PreloadWarmupStep>>? resolveWarmupSteps = null,
        Func<int, string, ISynthesizer>? buildSupertonicForBenchmark = null,
        Func<string, string, int, int, ISynthesizer>? buildPiperForBenchmark = null)
    {
        _supertonic = supertonic ?? throw new ArgumentNullException(nameof(supertonic));
        _piperStore = piperStore ?? throw new ArgumentNullException(nameof(piperStore));
        _buildPiper = buildPiper ?? throw new ArgumentNullException(nameof(buildPiper));
        _sessionIdle = sessionIdle ?? throw new ArgumentNullException(nameof(sessionIdle));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _maxResidentModelMb = maxResidentModelMb ?? (() => DefaultMaxResidentModelMb);
        _idleUnloadSeconds = idleUnloadSeconds ?? (() => DefaultIdleUnloadSeconds);
        _precisionForVoice = precisionForVoice ?? (_ => null);
        _resolveWarmupSteps = resolveWarmupSteps;
        _evictPreviousPiperOnSelect = evictPreviousPiperOnSelect;
        _current = supertonic;
        _lastActivityMs = _nowMs();

        RegisterProvider(new SupertonicEngineProvider(supertonic, supertonicSwitcher, buildSupertonicForBenchmark));
        RegisterProvider(new PiperEngineProvider(
            piperStore, buildPiper, isPhonikudResident, tryUnloadPhonikud, phonikudRamMb,
            tryUnloadPhonikudGuarded, resolvePiperExecution, resolvePiperInterOp, buildPiperForBenchmark));

        if (startIdleTimer)
        {
            _idleTimer = new Timer(_ =>
            {
                try { SweepIdleNow(); }
                catch { /* background sweep must never throw unobserved */ }
            }, null, IdleSweepInterval, IdleSweepInterval);
        }
    }

    /// <summary>Register or replace an <see cref="IEngineProvider"/> for its <see cref="VoiceEngine"/>.</summary>
    public void RegisterProvider(IEngineProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _providers[provider.Engine] = provider;
        }
    }

    /// <summary>Try to fetch a registered provider for <paramref name="engine"/>.</summary>
    public bool TryGetProvider(VoiceEngine engine, out IEngineProvider provider)
    {
        lock (_gate) return _providers.TryGetValue(engine, out provider!);
    }

    /// <summary>True when <paramref name="engine"/> has a registered provider that can build isolated benchmark sessions.</summary>
    public bool SupportsBenchmark(VoiceEngine engine) =>
        TryGetProvider(engine, out var provider) && provider.SupportsBenchmark;

    /// <summary>Build an isolated benchmark session for <paramref name="voice"/> pinned to exact provider and thread count.</summary>
    public ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider)
    {
        var (engProvider, error) = ResolveProvider(voice);
        if (engProvider is null)
            throw new InvalidOperationException(error ?? $"No engine provider found for '{voice}'.");
        return engProvider.CreateForBenchmark(voice, precision, intraOpThreads, provider);
    }

    /// <summary>
    /// Retire any unpinned resident engine slots whose execution policy (provider or threads)
    /// changed while idle — e.g. immediately after saving a new benchmark profile so the next
    /// utterance rebuilds with the measured configuration.
    /// </summary>
    public bool RetireStaleSlotsWhenIdle()
    {
        if (_sessionIdle() != SpeechStateProbe.Idle) return false;

        (LoadedSlot Slot, IEngineProvider Provider)[] snapshot;
        lock (_gate)
        {
            if (_disposed || _slots.Count == 0) return false;
            var list = new List<(LoadedSlot, IEngineProvider)>(_slots.Count);
            foreach (var slot in _slots.Values)
            {
                if (_providers.TryGetValue(slot.Engine, out var prov))
                    list.Add((slot, prov));
            }
            snapshot = list.ToArray();
        }

        // Resolve desired execution signatures outside _gate (may read benchmark.json mtime).
        var wanted = new (LoadedSlot Slot, string? Sig)[snapshot.Length];
        for (int i = 0; i < snapshot.Length; i++)
            wanted[i] = (snapshot[i].Slot, ComputeExecutionSignature(snapshot[i].Provider, snapshot[i].Slot.Precision));

        bool retiredAny = false;
        lock (_gate)
        {
            if (_disposed || _sessionIdle() != SpeechStateProbe.Idle) return false;
            foreach (var (slot, sig) in wanted)
            {
                if (_slots.TryGetValue(slot.SlotKey, out var live) && ReferenceEquals(live, slot)
                    && TryRetireStaleSlotLocked(slot, sig))
                {
                    retiredAny = true;
                }
            }
        }
        return retiredAny;
    }

    /// <summary>
    /// Resolve the active <see cref="ExecutionDecision"/> and ONNX inter-op thread count
    /// for <paramref name="engine"/> at <paramref name="precision"/> so status, config, and
    /// diagnostics truthfully report each engine's actual provider and thread count.
    /// </summary>
    public (ExecutionDecision? Decision, int InterOpThreads) ResolveExecutionFor(
        VoiceEngine engine, string? precision = null)
    {
        IEngineProvider? provider;
        lock (_gate) _providers.TryGetValue(engine, out provider);

        if (provider is not null)
        {
            var dec = provider.ResolveExecution(precision);
            if (dec is not null)
                return (dec, provider.ResolveInterOpThreads());
        }

        // Fallback when a custom/test provider didn't override ResolveExecution:
        // inspect any resident slot implementing IExecutionDecisionSource.
        lock (_gate)
        {
            foreach (var slot in _slots.Values)
            {
                if (slot.Engine == engine && slot.Synth is IExecutionDecisionSource src)
                    return (src.CurrentDecision, src.InterOpThreads);
            }
        }

        return (null, 0);
    }

    /// <summary>Invalidate cached filesystem voice discovery across all registered providers.</summary>
    public void InvalidateStores()
    {
        IEngineProvider[] providers;
        (string SlotKey, VoiceEngine Engine, string? BareVoice)[] slotSnapshots;
        lock (_gate)
        {
            providers = _providers.Values.ToArray();
            slotSnapshots = _slots.Values
                .Select(s => (s.SlotKey, s.Engine, s.BareVoice))
                .ToArray();
        }
        foreach (var p in providers) p.InvalidateStore();

        // Refresh UsesExternalResource off-gate (e.g. bluetts:hebrew installed while
        // bluetts:int8 is already warm) and apply atomically under _gate.
        var refreshed = new List<(string SlotKey, bool UsesExternal)>(slotSnapshots.Length);
        foreach (var snap in slotSnapshots)
        {
            IEngineProvider? prov = null;
            foreach (var p in providers)
            {
                if (p.Engine == snap.Engine) { prov = p; break; }
            }
            if (prov is not null)
                refreshed.Add((snap.SlotKey, prov.UsesExternalResource(new VoiceId(snap.Engine, snap.BareVoice ?? ""))));
        }

        // Bump generation INSIDE _gate AFTER invalidation so any concurrent cold load
        // committing under _gate sees the mutation atomically and re-checks OwnsVoice off-gate.
        lock (_gate)
        {
            foreach (var (slotKey, usesExt) in refreshed)
            {
                if (_slots.TryGetValue(slotKey, out var slot))
                    slot.UsesExternalResource = usesExt;
            }
            Interlocked.Increment(ref _storeMutationGeneration);
        }
    }

    /// <summary>Which engine is currently active, as its canonical lowercase key.</summary>
    public string Engine
    {
        get { lock (_gate) return EngineCapabilities.KeyFor(_currentEngine); }
    }

    /// <summary>Currently active <see cref="VoiceEngine"/>.</summary>
    public VoiceEngine ActiveEngine
    {
        get { lock (_gate) return _currentEngine; }
    }

    /// <summary>Active non-Supertonic bare voice id, or null while Supertonic is active.</summary>
    public string? ActiveVoice
    {
        get { lock (_gate) return _currentEngine == VoiceEngine.Supertonic ? null : _currentVoiceBare; }
    }

    /// <summary>Active Piper bare voice id, or null while any other engine is active.</summary>
    public string? PiperVoice
    {
        get { lock (_gate) return _currentEngine == VoiceEngine.Piper ? _currentVoiceBare : null; }
    }

    /// <summary>Configured resident model memory budget in MiB.</summary>
    public int MaxResidentModelMb => Math.Max(0, _maxResidentModelMb());

    /// <summary>Estimated resident RAM in MiB across all loaded slots and external engines.</summary>
    public int ResidentModelMb
    {
        get
        {
            lock (_gate) return ComputeResidentModelMbLocked();
        }
    }

    /// <summary>Snapshot of currently resident loaded engine slots for status/diagnostics.</summary>
    public IReadOnlyList<string> LoadedEnginesSnapshot
    {
        get
        {
            lock (_gate)
            {
                var list = new List<string>(_slots.Count + 2);
                foreach (var p in _providers.Values.OrderBy(x => x.ExternalResidentName, StringComparer.OrdinalIgnoreCase))
                {
                    if (p.IsExternalResident())
                        list.Add(p.ExternalResidentName);
                }
                foreach (var slot in _slots.Values.OrderBy(s => s.SlotKey, StringComparer.OrdinalIgnoreCase))
                    list.Add(slot.SlotKey);
                return list;
            }
        }
    }

    /// <summary>
    /// Record Speech Dispatcher render activity, suppressing automatic idle unload
    /// for <see cref="SpeechdSuppressionWindow"/> (10 minutes) so screen-reader
    /// utterances never pay cold-reload latency.
    /// </summary>
    public void NotifySpeechdActivity()
    {
        lock (_gate)
        {
            BumpActivityLocked(isSpeechd: true);
        }
    }

    /// <summary>Under <c>_gate</c>. Records activity timestamps and monotonic generations.</summary>
    private long BumpActivityLocked(VoiceEngine? externalEngine = null, bool isSpeechd = false)
    {
        long now = _nowMs();
        Volatile.Write(ref _lastActivityMs, now);
        _anyActivityGeneration++;
        if (isSpeechd)
            Volatile.Write(ref _lastSpeechdActivityMs, now);
        if (externalEngine is { } eng)
            _externalUseGeneration[eng] = _externalUseGeneration.GetValueOrDefault(eng) + 1;
        return now;
    }

    private void TouchLeaseActivity(string? slotKey, VoiceEngine engineKind, bool pinsExternal)
    {
        lock (_gate)
        {
            if (_disposed) return;
            VoiceEngine? ext = engineKind == VoiceEngine.Supertonic || pinsExternal ? engineKind : null;
            long now = BumpActivityLocked(externalEngine: ext);
            if (slotKey is not null && _slots.TryGetValue(slotKey, out var slot))
                slot.LastUsedMs = now;
        }
    }

    /// <summary>What <see cref="Select"/> decided.</summary>
    public readonly record struct Selection(
        bool Changed, int SampleRate, string? Error, bool NeedsIdle = false);

    /// <summary>The voice the daemon points itself at on startup.</summary>
    public static string StartupVoice(string? voiceOverride, HostConfig config) =>
        string.IsNullOrWhiteSpace(voiceOverride) ? config.ConfiguredVoice : voiceOverride.Trim();

    /// <summary>Point the registry at <paramref name="requestedId"/>'s engine.</summary>
    public Selection Select(string? requestedId) => SelectCore(requestedId, pin: false, out _);

    /// <summary>
    /// <see cref="Select"/>, and hold a pinned <see cref="EngineLease"/> on the chosen
    /// engine until disposed. For <c>render</c>.
    /// </summary>
    public Selection Select(string? requestedId, out EngineLease? lease) =>
        SelectCore(requestedId, pin: true, out lease);

    /// <summary>
    /// Startup selection: points at <paramref name="voiceId"/> without eagerly loading
    /// Supertonic's weights. Non-Supertonic voices installed on disk are loaded now.
    /// </summary>
    public Selection SelectAtStartup(string? voiceId)
    {
        VoiceId? requested = VoiceId.TryParse(voiceId, out var parsed) ? parsed : null;
        if (requested is null)
        {
            lock (_gate)
            {
                if (_currentEngine == VoiceEngine.Supertonic)
                {
                    _log($"engine: supertonic for '{voiceId ?? "(default)"}', loaded on first use");
                    return new Selection(false, 0, null);
                }
            }
            return Select(voiceId);
        }

        var (provider, _) = ResolveProvider(requested.Value);
        if (provider is null || provider.Engine == VoiceEngine.Supertonic)
        {
            lock (_gate)
            {
                if (_currentEngine == VoiceEngine.Supertonic)
                {
                    _log(requested.Value.Engine != VoiceEngine.Supertonic && requested.Value.Engine != VoiceEngine.Unspecified
                        ? $"engine: '{voiceId}' is not installed; supertonic instead, loaded on first use"
                        : $"engine: supertonic for '{voiceId ?? "(default)"}', loaded on first use");
                    return new Selection(false, 0, null);
                }
            }
        }

        return Select(voiceId);
    }

    /// <summary>
    /// Verify that <paramref name="requestedId"/> resolves to a registered engine
    /// provider that owns the voice, without switching <c>_current</c> or loading weights.
    /// Returns null when available, or a user-facing error message otherwise.
    /// </summary>
    public string? ValidateVoice(string? requestedId)
    {
        lock (_gate)
        {
            if (_disposed)
                return "the engine registry has been shut down";
        }

        VoiceId? requested = VoiceId.TryParse(requestedId, out var parsed) ? parsed : null;
        if (requested is null)
        {
            lock (_gate)
                return _providers.ContainsKey(VoiceEngine.Supertonic)
                    ? null
                    : "Supertonic engine is not registered.";
        }

        var (provider, error) = ResolveProvider(requested.Value);
        if (error is not null) return error;
        return provider is null ? $"voice '{requestedId}' is not installed." : null;
    }

    /// <summary>
    /// Pin an auxiliary engine for <paramref name="requestedId"/> (e.g. a secondary
    /// voice in a multi-run mixed-language render) without changing <c>_current</c>.
    /// Returns null if the voice cannot be resolved or loaded.
    /// </summary>
    public EngineLease? PinVoice(string requestedId) => PinVoice(requestedId, out _);

    /// <summary>
    /// Pin an auxiliary engine for <paramref name="requestedId"/> without changing
    /// <c>_current</c>, reporting the reason in <paramref name="error"/> when null is returned.
    /// </summary>
    public EngineLease? PinVoice(string requestedId, out string? error)
    {
        error = null;
        if (!VoiceId.TryParse(requestedId, out var parsed))
        {
            error = $"voice '{requestedId}' is not installed.";
            return null;
        }
        var (provider, resolveError) = ResolveProvider(parsed);
        if (provider is null || resolveError is not null)
        {
            error = resolveError ?? $"voice '{requestedId}' is not installed.";
            return null;
        }

        try
        {
            string? precision = _precisionForVoice(requestedId);
            if (provider.Engine == VoiceEngine.Supertonic)
            {
                lock (_gate)
                    ObjectDisposedException.ThrowIf(_disposed, this);

                int rate = _supertonic.SampleRate;
                List<ExternalUnloadRequest>? externalsToUnload = null;
                IDisposable? extScope = null;
                EngineLease? stLease = null;
                try
                {
                    lock (_gate)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        BumpActivityLocked(externalEngine: VoiceEngine.Supertonic);
                        stLease = PinSpecificLocked(_supertonic, VoiceEngine.Supertonic, null, rate, slotKey: null, usesExternal: true);
                        EnforceRamBudgetLocked(protectedSlotKey: null, out externalsToUnload, protectedEngine: VoiceEngine.Supertonic);
                        extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                    }
                    UnloadExternals(externalsToUnload, extScope);
                    extScope = null;
                    return stLease;
                }
                catch
                {
                    extScope?.Dispose();
                    if (stLease is not null)
                        try { stLease.Dispose(); } catch { }
                    throw;
                }
            }

            return GetOrLoadSlotAndPin(provider, parsed, precision, startCalibration: true, pinVoice: true);
        }
        catch (Exception ex)
        {
            string why = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
            error = $"the voice '{requestedId}' could not be loaded — {why}";
            return null;
        }
    }

    private (IEngineProvider? Provider, string? Error) ResolveProvider(VoiceId voice)
    {
        lock (_gate)
        {
            if (voice.Engine != VoiceEngine.Unspecified)
            {
                if (!_providers.TryGetValue(voice.Engine, out var explicitProvider))
                    return (null, $"{EngineCapabilities.For(voice.Engine).DisplayName} engine is not available.");

                if (voice.Engine != VoiceEngine.Supertonic && !explicitProvider.OwnsVoice(voice))
                    return (null, $"{EngineCapabilities.For(voice.Engine).DisplayName} voice '{voice.Bare}' is not installed.");

                return (explicitProvider, null);
            }

            // Unqualified id: check Piper first (legacy bare Piper voice compatibility),
            // then any other non-Supertonic provider claiming ownership, else Supertonic.
            if (_providers.TryGetValue(VoiceEngine.Piper, out var piper) && piper.OwnsVoice(voice))
                return (piper, null);

            foreach (var p in _providers.Values)
            {
                if (p.Engine is VoiceEngine.Supertonic or VoiceEngine.Piper) continue;
                if (p.OwnsVoice(voice)) return (p, null);
            }

            return _providers.TryGetValue(VoiceEngine.Supertonic, out var st)
                ? (st, null)
                : (null, "Supertonic engine is not registered.");
        }
    }

    private Selection SelectCore(string? requestedId, bool pin, out EngineLease? lease)
    {
        lease = null;
        VoiceId? requested = VoiceId.TryParse(requestedId, out var parsed) ? parsed : null;

        IEngineProvider? provider;
        string? resolveError;
        if (requested is null)
        {
            lock (_gate)
                _providers.TryGetValue(VoiceEngine.Supertonic, out provider);
            resolveError = provider is null ? "Supertonic engine is not registered." : null;
        }
        else
        {
            (provider, resolveError) = ResolveProvider(requested.Value);
        }

        if (resolveError is not null || provider is null)
        {
            string msg = resolveError ?? $"voice '{requestedId ?? "(default)"}' is not installed.";
            _log($"engine: {msg}");
            return new Selection(false, 0, msg);
        }

        VoiceId effectiveId = requested ?? new VoiceId(VoiceEngine.Supertonic, "");
        string? precision = requestedId is null ? null : _precisionForVoice(requestedId);
        string targetSlotKey = provider.SlotKey(effectiveId, precision);

        // Step 1: fast-path check under _gate.
        // Because every LoadedSlot caches its SampleRate at creation time, warm
        // hits (same slot OR switching to an already-resident slot) commit and
        // pin atomically inside this single critical section with zero lock gap.
        bool targetIsSupertonic = provider.Engine == VoiceEngine.Supertonic;
        if (targetIsSupertonic)
        {
            return SelectSupertonic(requestedId, pin, out lease);
        }

        bool hasWarm;
        lock (_gate)
        {
            if (_disposed)
                return new Selection(false, 0, "the engine registry has been shut down");
            hasWarm = _slots.ContainsKey(targetSlotKey);
        }

        ISynthesizer? busyCurrent = null;
        int busyCachedRate = 0;
        List<ExternalUnloadRequest>? externalsToUnload = null;
        IDisposable? extScope = null;
        CancellationTokenSource? prevCalToCancel = null;
        Selection? fastResult = null;
        try
        {
            bool? dynamicUsesExternal = hasWarm ? provider.UsesExternalResource(effectiveId) : null;
            string? wantedExecSig = hasWarm ? ComputeExecutionSignature(provider, precision) : null;
            lock (_gate)
            {
                if (_disposed)
                    return new Selection(false, 0, "the engine registry has been shut down");

                if (_slots.TryGetValue(targetSlotKey, out var warm)
                    && !TryRetireStaleSlotLocked(warm, wantedExecSig))
                {
                    bool warmOwns = false;
                    fastResult = ActivateSlotLocked(
                        warm, provider, effectiveId, pin, out lease,
                        out busyCurrent, out busyCachedRate, out externalsToUnload,
                        out prevCalToCancel, ref warmOwns,
                        usesExternalOverride: dynamicUsesExternal);
                    extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                }
                else if (_sessionIdle() != SpeechStateProbe.Idle)
                {
                    busyCurrent = _current;
                    busyCachedRate = _currentSampleRate;
                }
            }

            CancelCalibrationOffGate(prevCalToCancel);
            if (busyCurrent is not null)
            {
                extScope?.Dispose();
                extScope = null;
                return NeedsIdleSelection(busyCurrent, busyCachedRate, requestedId);
            }
            if (fastResult is { } done)
            {
                UnloadExternals(externalsToUnload, extScope);
                extScope = null;
                return done;
            }
        }
        catch (Exception ex)
        {
            extScope?.Dispose();
            CancelCalibrationOffGate(prevCalToCancel);
            if (lease is not null)
            {
                try { lease.Dispose(); } catch { }
                lease = null;
            }
            return SelectError(requestedId, ex);
        }

        // Step 2: cold load OUTSIDE _gate (per-slot SemaphoreSlim deduplicated),
        // then single atomic commit + pin inside _gate.
        var loadGate = _slotLoadGates.GetOrAdd(targetSlotKey, static _ => new SemaphoreSlim(1, 1));
        loadGate.Wait();
        IDisposable? coldLoadScope = null;
        try
        {
            busyCurrent = null;
            busyCachedRate = 0;
            externalsToUnload = null;
            extScope = null;
            prevCalToCancel = null;
            Selection? racedResult = null;
            long genBeforeLoad;
            bool hasRacedWarm;
            lock (_gate)
            {
                if (_disposed)
                    return new Selection(false, 0, "the engine registry has been shut down");
                hasRacedWarm = _slots.ContainsKey(targetSlotKey);
            }
            try
            {
                bool? racedUsesExternal = hasRacedWarm ? provider.UsesExternalResource(effectiveId) : null;
                string? racedExecSig = hasRacedWarm ? ComputeExecutionSignature(provider, precision) : null;
                lock (_gate)
                {
                    if (_disposed)
                        return new Selection(false, 0, "the engine registry has been shut down");

                    genBeforeLoad = Volatile.Read(ref _storeMutationGeneration);

                    if (_slots.TryGetValue(targetSlotKey, out var raced)
                        && !TryRetireStaleSlotLocked(raced, racedExecSig))
                    {
                        bool racedOwns = false;
                        racedResult = ActivateSlotLocked(
                            raced, provider, effectiveId, pin, out lease,
                            out busyCurrent, out busyCachedRate, out externalsToUnload,
                            out prevCalToCancel, ref racedOwns,
                            usesExternalOverride: racedUsesExternal);
                        extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                    }
                    else if (_sessionIdle() != SpeechStateProbe.Idle)
                    {
                        busyCurrent = _current;
                        busyCachedRate = _currentSampleRate;
                    }
                    else
                    {
                        // Track the off-gate provider.Create() + commit/disposal inside _gate so
                        // Dispose() drains any in-flight cold load before returning.
                        coldLoadScope = _backgroundWork.EnterScope();
                    }
                }

                CancelCalibrationOffGate(prevCalToCancel);
                if (busyCurrent is not null)
                {
                    extScope?.Dispose();
                    extScope = null;
                    return NeedsIdleSelection(busyCurrent, busyCachedRate, requestedId);
                }
                if (racedResult is { } racedDone)
                {
                    UnloadExternals(externalsToUnload, extScope);
                    extScope = null;
                    return racedDone;
                }
            }
            catch (Exception ex)
            {
                extScope?.Dispose();
                CancelCalibrationOffGate(prevCalToCancel);
                if (lease is not null)
                {
                    try { lease.Dispose(); } catch { }
                    lease = null;
                }
                return SelectError(requestedId, ex);
            }

            ISynthesizer built;
            try
            {
                built = provider.Create(effectiveId, precision);
            }
            catch (Exception ex)
            {
                string why = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
                string label = EngineCapabilities.For(provider.Engine).DisplayName;
                _log($"engine: could not load the {label} voice '{effectiveId.Bare}' ({why})");
                return new Selection(false, 0,
                    $"the voice '{effectiveId.Bare}' could not be loaded — {why}");
            }

            bool ownsBuilt = provider.OwnsInstances;
            try
            {
                // If VoiceRemove deleted this voice from disk while provider.Create ran
                // outside _gate, discard the newly created instance instead of resurrecting it.
                if (Volatile.Read(ref _storeMutationGeneration) != genBeforeLoad && !provider.OwnsVoice(effectiveId))
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeOutsideGate(built, $"removed {targetSlotKey}");
                    }
                    return new Selection(false, 0,
                        $"{EngineCapabilities.For(provider.Engine).DisplayName} voice '{effectiveId.Bare}' is no longer installed.");
                }

                int builtRate = built.SampleRate;
                var desc = EngineCapabilities.For(provider.Engine);
                bool usesExternal = provider.UsesExternalResource(effectiveId);
                string? builtExecSig = built is IExecutionDecisionSource srcExec
                    ? FormatExecutionSignature(srcExec.CurrentDecision, srcExec.InterOpThreads)
                    : ComputeExecutionSignature(provider, precision);
                var slot = new LoadedSlot
                {
                    SlotKey = targetSlotKey,
                    Engine = provider.Engine,
                    BareVoice = effectiveId.Bare,
                    Synth = built,
                    SampleRate = builtRate,
                    EstimatedRamMb = provider.EstimatedRamMb(effectiveId, precision),
                    OwnedByRegistry = provider.OwnsInstances,
                    UsesExternalResource = usesExternal,
                    Precision = desc.ResolvePrecision(precision),
                    InitialExecutionSignature = builtExecSig,
                    LastUsedMs = _nowMs(),
                };

                busyCurrent = null;
                busyCachedRate = 0;
                externalsToUnload = null;
                prevCalToCancel = null;
                bool disposedDuringLoad = false;
                bool exhaustedRetries = false;
                Selection committed = default;

                for (int attempt = 0; attempt < MaxCommitStoreRetries; attempt++)
                {
                    long currentGen = Volatile.Read(ref _storeMutationGeneration);
                    if (currentGen != genBeforeLoad)
                    {
                        if (!provider.OwnsVoice(effectiveId))
                        {
                            if (ownsBuilt)
                            {
                                ownsBuilt = false;
                                DisposeOutsideGate(built, $"removed {targetSlotKey}");
                            }
                            return new Selection(false, 0,
                                $"{EngineCapabilities.For(provider.Engine).DisplayName} voice '{effectiveId.Bare}' is no longer installed.");
                        }
                        genBeforeLoad = currentGen;
                    }

                    bool mutatedBeforeCommit = false;
                    lock (_gate)
                    {
                        if (_disposed)
                        {
                            disposedDuringLoad = true;
                        }
                        else if (Volatile.Read(ref _storeMutationGeneration) != genBeforeLoad)
                        {
                            mutatedBeforeCommit = true;
                        }
                        else
                        {
                            // Insert into _slots ONLY inside ActivateSlotLocked after its single
                            // _sessionIdle() check passes; ownsBuilt is cleared immediately on
                            // _slots insertion so a post-commit failure can never dispose a cached slot.
                            committed = ActivateSlotLocked(
                                slot, provider, effectiveId, pin, out lease,
                                out busyCurrent, out busyCachedRate, out externalsToUnload,
                                out prevCalToCancel, ref ownsBuilt, insertOnCommit: true);
                        }
                    }

                    if (!mutatedBeforeCommit)
                        break;
                    if (attempt + 1 == MaxCommitStoreRetries)
                        exhaustedRetries = true;
                }

                CancelCalibrationOffGate(prevCalToCancel);
                if (disposedDuringLoad)
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeSyncOffGate(built, $"disposed {slot.SlotKey}");
                    }
                    return new Selection(false, 0, "the engine registry has been shut down");
                }

                if (exhaustedRetries)
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeOutsideGate(built, $"retry-exhausted {slot.SlotKey}");
                    }
                    return new Selection(false, 0,
                        $"the voice store kept changing while loading '{effectiveId.Bare}'; please retry.");
                }

                if (busyCurrent is not null)
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeOutsideGate(built, $"unused {slot.SlotKey}");
                    }
                    return NeedsIdleSelection(busyCurrent, busyCachedRate, requestedId);
                }

                UnloadExternals(externalsToUnload);
                return committed;
            }
            catch (Exception ex)
            {
                CancelCalibrationOffGate(prevCalToCancel);
                if (lease is not null)
                {
                    try { lease.Dispose(); } catch { }
                    lease = null;
                }
                if (ownsBuilt)
                {
                    ownsBuilt = false;
                    try { built.Dispose(); } catch { }
                }
                return SelectError(requestedId, ex);
            }
        }
        finally
        {
            coldLoadScope?.Dispose();
            loadGate.Release();
        }
    }

    private Selection SelectSupertonic(string? requestedId, bool pin, out EngineLease? lease)
    {
        lease = null;
        ISynthesizer? busyCurrent = null;
        int busyCachedRate = 0;
        lock (_gate)
        {
            if (_disposed)
                return new Selection(false, 0, "the engine registry has been shut down");
            if (_currentEngine != VoiceEngine.Supertonic && _sessionIdle() != SpeechStateProbe.Idle)
            {
                busyCurrent = _current;
                busyCachedRate = _currentSampleRate;
            }
        }
        if (busyCurrent is not null)
            return NeedsIdleSelection(busyCurrent, busyCachedRate, requestedId);

        int supertonicRate;
        try { supertonicRate = _supertonic.SampleRate; }
        catch (Exception ex) { return SelectError(requestedId, ex); }

        List<ExternalUnloadRequest>? externalsToUnload = null;
        IDisposable? extScope = null;
        Selection result = default;
        try
        {
            lock (_gate)
            {
                if (_disposed)
                    return new Selection(false, 0, "the engine registry has been shut down");

                if (_currentEngine == VoiceEngine.Supertonic)
                {
                    BumpActivityLocked(externalEngine: VoiceEngine.Supertonic);
                    if (pin) lease = PinSpecificLocked(_supertonic, VoiceEngine.Supertonic, null, supertonicRate, slotKey: null, usesExternal: true);
                    EnforceRamBudgetLocked(protectedSlotKey: null, out externalsToUnload, protectedEngine: VoiceEngine.Supertonic);
                    extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                    result = new Selection(false, supertonicRate, null);
                }
                else if (_sessionIdle() != SpeechStateProbe.Idle)
                {
                    busyCurrent = _current;
                    busyCachedRate = _currentSampleRate;
                }
                else
                {
                    string prevEngineKey = EngineCapabilities.KeyFor(_currentEngine);
                    string? prevSlotKey = _currentSlotKey;

                    _current = _supertonic;
                    _currentEngine = VoiceEngine.Supertonic;
                    _currentVoiceBare = null;
                    _currentSlotKey = null;
                    _currentSampleRate = 0;
                    BumpActivityLocked(externalEngine: VoiceEngine.Supertonic);

                    if (_evictPreviousPiperOnSelect && prevSlotKey is not null
                        && _slots.Remove(prevSlotKey, out var prevSlot))
                    {
                        if (prevSlot.OwnedByRegistry)
                            DisposeOffGate(prevSlot.Synth, "the previous Piper voice");
                        if (prevSlot.UsesExternalResource
                            && _providers.TryGetValue(prevSlot.Engine, out var prevProv)
                            && prevProv.IsExternalResident()
                            && !IsExternalResourceInUseLocked(prevSlot.Engine, protectedSlotKey: null, busy: false, protectedEngine: VoiceEngine.Supertonic))
                        {
                            externalsToUnload ??= new List<ExternalUnloadRequest>(1);
                            externalsToUnload.Add(CreateEvictionUnloadRequestLocked(prevProv));
                        }
                    }

                    EnforceRamBudgetLocked(protectedSlotKey: null, out var budgetExternals, protectedEngine: VoiceEngine.Supertonic);
                    MergeExternalUnloads(ref externalsToUnload, budgetExternals);
                    extScope = EnterExternalUnloadScopeLocked(externalsToUnload);

                    if (pin) lease = PinSpecificLocked(_supertonic, VoiceEngine.Supertonic, null, supertonicRate, slotKey: null, usesExternal: true);
                    _log($"engine: {prevEngineKey} -> supertonic, {supertonicRate} Hz");
                    result = new Selection(true, supertonicRate, null);
                }
            }

            if (busyCurrent is not null)
            {
                extScope?.Dispose();
                extScope = null;
                return NeedsIdleSelection(busyCurrent, busyCachedRate, requestedId);
            }

            UnloadExternals(externalsToUnload, extScope);
            extScope = null;
            return result;
        }
        catch (Exception ex)
        {
            extScope?.Dispose();
            if (lease is not null)
            {
                try { lease.Dispose(); } catch { }
                lease = null;
            }
            return SelectError(requestedId, ex);
        }
    }

    /// <summary>Caller holds <c>_gate</c>. Never invokes external <see cref="ISynthesizer"/> members.</summary>
    private Selection ActivateSlotLocked(
        LoadedSlot slot,
        IEngineProvider provider,
        VoiceId effectiveId,
        bool pin,
        out EngineLease? lease,
        out ISynthesizer? busyCurrent,
        out int busyCachedRate,
        out List<ExternalUnloadRequest>? externalsToUnload,
        out CancellationTokenSource? prevCalibrationToCancel,
        ref bool ownsBuilt,
        bool insertOnCommit = false,
        bool? usesExternalOverride = null)
    {
        lease = null;
        busyCurrent = null;
        busyCachedRate = 0;
        externalsToUnload = null;
        prevCalibrationToCancel = null;

        if (usesExternalOverride is { } refreshedExt)
            slot.UsesExternalResource = refreshedExt;

        bool alreadyCurrent = string.Equals(_currentSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase)
                              && ReferenceEquals(_current, slot.Synth);
        if (alreadyCurrent)
        {
            if (_sessionIdle() == SpeechStateProbe.Idle)
                _currentVoiceBare = effectiveId.Bare;
            slot.LastUsedMs = BumpActivityLocked(externalEngine: slot.UsesExternalResource ? slot.Engine : null);
            if (slot.UsesExternalResource)
                _retiredExternals.Remove(slot.Engine);
            if (pin) lease = PinSpecificLocked(slot.Synth, slot.Engine, effectiveId.Bare, slot.SampleRate, slot.SlotKey, slot.UsesExternalResource);
            EnforceRamBudgetLocked(protectedSlotKey: slot.SlotKey, out externalsToUnload);
            return new Selection(false, slot.SampleRate, null);
        }

        if (_sessionIdle() != SpeechStateProbe.Idle)
        {
            busyCurrent = _current;
            busyCachedRate = _currentSampleRate;
            return default;
        }

        if (insertOnCommit)
        {
            _slots[slot.SlotKey] = slot;
            ownsBuilt = false;
        }

        string prevEngineKey = EngineCapabilities.KeyFor(_currentEngine);
        string? prevSlotKey = _currentSlotKey;

        _current = slot.Synth;
        _currentEngine = slot.Engine;
        _currentVoiceBare = effectiveId.Bare;
        _currentSlotKey = slot.SlotKey;
        _currentSampleRate = slot.SampleRate;
        slot.LastUsedMs = BumpActivityLocked(externalEngine: slot.UsesExternalResource ? slot.Engine : null);

        if (slot.UsesExternalResource)
            _retiredExternals.Remove(slot.Engine);

        if (_evictPreviousPiperOnSelect && prevSlotKey is not null
            && !string.Equals(prevSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase)
            && _slots.Remove(prevSlotKey, out var evicted))
        {
            if (evicted.OwnedByRegistry)
                DisposeOffGate(evicted.Synth, "the previous Piper voice");
            if (evicted.UsesExternalResource
                && _providers.TryGetValue(evicted.Engine, out var evictedProv)
                && evictedProv.IsExternalResident()
                && !IsExternalResourceInUseLocked(evicted.Engine, protectedSlotKey: slot.SlotKey, busy: false))
            {
                externalsToUnload ??= new List<ExternalUnloadRequest>(1);
                externalsToUnload.Add(CreateEvictionUnloadRequestLocked(evictedProv));
            }
        }

        EnforceRamBudgetLocked(protectedSlotKey: slot.SlotKey, out var budgetExternals);
        MergeExternalUnloads(ref externalsToUnload, budgetExternals);

        if (pin)
            lease = PinSpecificLocked(slot.Synth, slot.Engine, effectiveId.Bare, slot.SampleRate, slot.SlotKey, slot.UsesExternalResource);

        _log($"engine: {prevEngineKey} -> {provider.Key} '{effectiveId.Bare}', {slot.SampleRate} Hz");

        if (slot.Engine == VoiceEngine.Piper && slot.BareVoice is not null)
            TryStartCalibrationIfNeededLocked(slot.BareVoice, slot.Synth, out prevCalibrationToCancel);

        return new Selection(true, slot.SampleRate, null);
    }

    private Selection NeedsIdleSelection(ISynthesizer current, int cachedRate, string? requestedId)
    {
        if (cachedRate > 0)
            return new Selection(false, cachedRate, null, NeedsIdle: true);
        try
        {
            return new Selection(false, current.SampleRate, null, NeedsIdle: true);
        }
        catch (Exception ex)
        {
            return SelectError(requestedId, ex);
        }
    }

    private Selection SelectError(string? requestedId, Exception ex)
    {
        string why = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
        _log($"engine: could not select '{requestedId ?? "(default)"}' ({why})");
        return new Selection(false, 0, $"the voice '{requestedId ?? "(default)"}' is not ready — {why}");
    }

    /// <summary>
    /// Fetch or lazily build the slot for <paramref name="voice"/> OUTSIDE <c>_gate</c>
    /// and return a pinned <see cref="EngineLease"/> atomically inside a single
    /// <c>_gate</c> acquisition so no concurrent eviction or unload can race with it.
    /// </summary>
    private EngineLease GetOrLoadSlotAndPin(
        IEngineProvider provider, VoiceId voice, string? precision, bool startCalibration, bool pinVoice)
    {
        string slotKey = provider.SlotKey(voice, precision);

        bool hasWarmSlot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            hasWarmSlot = _slots.ContainsKey(slotKey);
        }

        // Refresh dynamic external-resource dependency off-gate ONLY when a warm slot exists
        // (so cold loads only invoke UsesExternalResource after Create()).
        bool? dynamicUsesExternal = hasWarmSlot ? provider.UsesExternalResource(voice) : null;
        string? wantedExecSig = hasWarmSlot ? ComputeExecutionSignature(provider, precision) : null;
        EngineLease? warmLease = null;
        List<ExternalUnloadRequest>? warmExternals = null;
        IDisposable? warmExtScope = null;
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_slots.TryGetValue(slotKey, out var existing)
                    && !TryRetireStaleSlotLocked(existing, wantedExecSig))
                {
                    if (dynamicUsesExternal is { } refreshedExt)
                        existing.UsesExternalResource = refreshedExt;
                    existing.LastUsedMs = BumpActivityLocked(externalEngine: existing.UsesExternalResource ? existing.Engine : null);
                    if (existing.UsesExternalResource)
                        _retiredExternals.Remove(existing.Engine);
                    warmLease = PinSpecificLocked(existing.Synth, existing.Engine, pinVoice ? voice.Bare : null, existing.SampleRate, existing.SlotKey, existing.UsesExternalResource);
                    EnforceRamBudgetLocked(protectedSlotKey: existing.SlotKey, out warmExternals);
                    warmExtScope = EnterExternalUnloadScopeLocked(warmExternals);
                }
            }
            if (warmLease is not null)
            {
                UnloadExternals(warmExternals, warmExtScope);
                warmExtScope = null;
                return warmLease;
            }
        }
        catch
        {
            warmExtScope?.Dispose();
            if (warmLease is not null)
                try { warmLease.Dispose(); } catch { }
            throw;
        }

        if (!provider.OwnsVoice(voice))
            throw new InvalidOperationException(
                $"{EngineCapabilities.For(provider.Engine).DisplayName} voice '{voice.Bare}' is not installed.");

        var loadGate = _slotLoadGates.GetOrAdd(slotKey, static _ => new SemaphoreSlim(1, 1));
        loadGate.Wait();
        IDisposable? coldLoadScope = null;
        try
        {
            long genBeforeLoad;
            EngineLease? racedLease = null;
            List<ExternalUnloadRequest>? racedExternals = null;
            IDisposable? racedExtScope = null;
            bool hasRacedWarm;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                hasRacedWarm = _slots.ContainsKey(slotKey);
            }
            string? racedExecSig = hasRacedWarm ? ComputeExecutionSignature(provider, precision) : null;
            try
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    genBeforeLoad = Volatile.Read(ref _storeMutationGeneration);
                    if (_slots.TryGetValue(slotKey, out var raced)
                        && !TryRetireStaleSlotLocked(raced, racedExecSig))
                    {
                        raced.LastUsedMs = BumpActivityLocked(externalEngine: raced.UsesExternalResource ? raced.Engine : null);
                        if (raced.UsesExternalResource)
                            _retiredExternals.Remove(raced.Engine);
                        racedLease = PinSpecificLocked(raced.Synth, raced.Engine, pinVoice ? voice.Bare : null, raced.SampleRate, raced.SlotKey, raced.UsesExternalResource);
                        EnforceRamBudgetLocked(protectedSlotKey: raced.SlotKey, out racedExternals);
                        racedExtScope = EnterExternalUnloadScopeLocked(racedExternals);
                    }
                    else
                    {
                        // Track the off-gate provider.Create() + commit/disposal inside _gate so
                        // Dispose() drains any in-flight cold load before returning.
                        coldLoadScope = _backgroundWork.EnterScope();
                    }
                }
                if (racedLease is not null)
                {
                    UnloadExternals(racedExternals, racedExtScope);
                    racedExtScope = null;
                    return racedLease;
                }
            }
            catch
            {
                racedExtScope?.Dispose();
                if (racedLease is not null)
                    try { racedLease.Dispose(); } catch { }
                throw;
            }

            ISynthesizer built = provider.Create(voice, precision);
            bool ownsBuilt = provider.OwnsInstances;
            CancellationTokenSource? prevCalToCancel = null;
            EngineLease? lease = null;
            try
            {
                if (Volatile.Read(ref _storeMutationGeneration) != genBeforeLoad && !provider.OwnsVoice(voice))
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeOutsideGate(built, $"removed {slotKey}");
                    }
                    throw new InvalidOperationException(
                        $"{EngineCapabilities.For(provider.Engine).DisplayName} voice '{voice.Bare}' is no longer installed.");
                }

                int builtRate = built.SampleRate;
                var desc = EngineCapabilities.For(provider.Engine);
                bool usesExternal = provider.UsesExternalResource(voice);
                string? builtExecSig = built is IExecutionDecisionSource srcExec
                    ? FormatExecutionSignature(srcExec.CurrentDecision, srcExec.InterOpThreads)
                    : ComputeExecutionSignature(provider, precision);
                var slot = new LoadedSlot
                {
                    SlotKey = slotKey,
                    Engine = provider.Engine,
                    BareVoice = voice.Bare,
                    Synth = built,
                    SampleRate = builtRate,
                    EstimatedRamMb = provider.EstimatedRamMb(voice, precision),
                    OwnedByRegistry = provider.OwnsInstances,
                    UsesExternalResource = usesExternal,
                    Precision = desc.ResolvePrecision(precision),
                    InitialExecutionSignature = builtExecSig,
                    LastUsedMs = _nowMs(),
                };

                bool disposedDuringLoad = false;
                bool exhaustedRetries = false;
                List<ExternalUnloadRequest>? externalsToUnload = null;

                for (int attempt = 0; attempt < MaxCommitStoreRetries; attempt++)
                {
                    long currentGen = Volatile.Read(ref _storeMutationGeneration);
                    if (currentGen != genBeforeLoad)
                    {
                        if (!provider.OwnsVoice(voice))
                        {
                            if (ownsBuilt)
                            {
                                ownsBuilt = false;
                                DisposeOutsideGate(built, $"removed {slotKey}");
                            }
                            throw new InvalidOperationException(
                                $"{EngineCapabilities.For(provider.Engine).DisplayName} voice '{voice.Bare}' is no longer installed.");
                        }
                        genBeforeLoad = currentGen;
                    }

                    bool mutatedBeforeCommit = false;
                    lock (_gate)
                    {
                        if (_disposed)
                        {
                            disposedDuringLoad = true;
                        }
                        else if (Volatile.Read(ref _storeMutationGeneration) != genBeforeLoad)
                        {
                            mutatedBeforeCommit = true;
                        }
                        else
                        {
                            _slots[slotKey] = slot;
                            ownsBuilt = false;
                            if (slot.UsesExternalResource)
                                _retiredExternals.Remove(slot.Engine);
                            slot.LastUsedMs = BumpActivityLocked(externalEngine: slot.UsesExternalResource ? slot.Engine : null);
                            lease = PinSpecificLocked(slot.Synth, slot.Engine, pinVoice ? voice.Bare : null, slot.SampleRate, slot.SlotKey, slot.UsesExternalResource);
                            EnforceRamBudgetLocked(protectedSlotKey: slotKey, out externalsToUnload);
                            if (startCalibration && slot.Engine == VoiceEngine.Piper && slot.BareVoice is not null)
                                TryStartCalibrationIfNeededLocked(slot.BareVoice, slot.Synth, out prevCalToCancel);
                        }
                    }

                    if (!mutatedBeforeCommit)
                        break;
                    if (attempt + 1 == MaxCommitStoreRetries)
                        exhaustedRetries = true;
                }

                CancelCalibrationOffGate(prevCalToCancel);
                if (disposedDuringLoad)
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeSyncOffGate(built, $"disposed {slot.SlotKey}");
                    }
                    throw new ObjectDisposedException(nameof(EngineRegistry));
                }

                if (exhaustedRetries)
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeOutsideGate(built, $"retry-exhausted {slot.SlotKey}");
                    }
                    throw new InvalidOperationException(
                        $"The voice store kept changing while loading '{voice.Bare}'; please retry.");
                }

                UnloadExternals(externalsToUnload);
                return lease!;
            }
            catch
            {
                CancelCalibrationOffGate(prevCalToCancel);
                if (lease is not null)
                {
                    try { lease.Dispose(); } catch { }
                    lease = null;
                }
                if (ownsBuilt)
                {
                    ownsBuilt = false;
                    try { built.Dispose(); } catch { }
                }
                throw;
            }
        }
        finally
        {
            coldLoadScope?.Dispose();
            loadGate.Release();
        }
    }

    // ------------------------------------------------- RAM budget & idle unload

    /// <summary>Under <c>_gate</c>.</summary>
    private int ComputeResidentModelMbLocked()
    {
        int total = 0;
        foreach (var p in _providers.Values)
            if (p.IsExternalResident())
                total += Math.Max(0, p.ExternalResidentRamMb);
        foreach (var slot in _slots.Values)
            total += Math.Max(0, slot.EstimatedRamMb);
        return total;
    }

    /// <summary>Under <c>_gate</c>. True when any resident slot relies on <paramref name="engine"/>'s external resource.</summary>
    private bool HasSlotUsingExternalLocked(VoiceEngine engine, string? protectedSlotKey = null)
    {
        foreach (var slot in _slots.Values)
        {
            if (slot.Engine == engine && slot.UsesExternalResource)
                return true;
        }

        if (protectedSlotKey is not null
            && _slots.TryGetValue(protectedSlotKey, out var prot)
            && prot.Engine == engine
            && prot.UsesExternalResource)
        {
            return true;
        }

        return false;
    }

    /// <summary>Under <c>_gate</c>. True when any resident slot or active pin relies on <paramref name="engine"/>'s external resource.</summary>
    private bool IsExternalResourceInUseLocked(
        VoiceEngine engine, string? protectedSlotKey, bool busy, VoiceEngine? protectedEngine = null)
    {
        if (engine == VoiceEngine.Supertonic)
            return busy || protectedEngine == VoiceEngine.Supertonic || _currentEngine == VoiceEngine.Supertonic || _pins.ContainsKey(_supertonic);

        if (_pinnedExternals.GetValueOrDefault(engine) > 0)
            return true;

        return HasSlotUsingExternalLocked(engine, protectedSlotKey);
    }

    /// <summary>Under <c>_gate</c>.</summary>
    private ExternalUnloadRequest CreateEvictionUnloadRequestLocked(IEngineProvider provider) =>
        new(provider, _externalUseGeneration.GetValueOrDefault(provider.Engine), FromIdleSweep: false);

    private bool CanStillUnloadExternal(ExternalUnloadRequest req)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (req.FromIdleSweep)
            {
                if (_anyActivityGeneration != req.Generation) return false;
                if (_sessionIdle() != SpeechStateProbe.Idle) return false;
                if (req.Provider.Engine == VoiceEngine.Supertonic)
                    return !_pins.ContainsKey(_supertonic);
                return !IsExternalResourceInUseLocked(req.Provider.Engine, protectedSlotKey: null, busy: false);
            }

            if (_externalUseGeneration.GetValueOrDefault(req.Provider.Engine) != req.Generation)
                return false;
            bool busy = _sessionIdle() != SpeechStateProbe.Idle;
            if (req.ExplicitUnload && req.Provider.Engine == VoiceEngine.Supertonic)
                return !busy && !_pins.ContainsKey(_supertonic);
            return !IsExternalResourceInUseLocked(req.Provider.Engine, protectedSlotKey: null, busy: busy);
        }
    }

    private bool TryUnloadExternalGuarded(ExternalUnloadRequest req) =>
        req.Provider.TryUnloadExternal(() => CanStillUnloadExternal(req));

    private static void MergeExternalUnloads(
        ref List<ExternalUnloadRequest>? target,
        List<ExternalUnloadRequest>? extra)
    {
        if (extra is null || extra.Count == 0) return;
        if (target is null)
        {
            target = extra;
            return;
        }
        foreach (var req in extra)
        {
            bool exists = false;
            for (int i = 0; i < target.Count; i++)
            {
                if (target[i].Provider.Engine == req.Provider.Engine)
                {
                    exists = true;
                    break;
                }
            }
            if (!exists) target.Add(req);
        }
    }

    /// <summary>Caller holds <c>_gate</c> and has verified <c>!_disposed</c>.</summary>
    private IDisposable? EnterExternalUnloadScopeLocked(List<ExternalUnloadRequest>? externals) =>
        externals is { Count: > 0 } ? _backgroundWork.EnterScope() : null;

    private void UnloadExternals(List<ExternalUnloadRequest>? externals, IDisposable? scope = null)
    {
        try
        {
            if (externals is null) return;
            foreach (var req in externals)
                TryUnloadExternalGuarded(req);
        }
        finally
        {
            scope?.Dispose();
        }
    }

    private static void CancelCalibrationOffGate(CancellationTokenSource? cts)
    {
        if (cts is not null)
            try { cts.Cancel(); } catch { }
    }

    /// <summary>
    /// Under <c>_gate</c>. Evicts least-recently-used unpinned owned slots and
    /// returns any idle external/shared engines (Supertonic, Phonikud) that the
    /// caller should unload <b>outside</b> <c>_gate</c>.
    /// </summary>
    private void EnforceRamBudgetLocked(
        string? protectedSlotKey,
        out List<ExternalUnloadRequest>? externalsToUnload,
        VoiceEngine? protectedEngine = null)
    {
        externalsToUnload = null;
        int budget = Math.Max(0, _maxResidentModelMb());
        if (budget <= 0) return;

        int total = ComputeResidentModelMbLocked();
        // If the newly activated slot or cold Supertonic relies on a lazy external resource
        // that has not materialized on its first Synthesize call yet, reserve its expected RAM
        // up front so idle engines are evicted before the allocation lands.
        VoiceEngine? prospectiveExternal = null;
        if (protectedSlotKey is not null
            && _slots.TryGetValue(protectedSlotKey, out var protectedSlot)
            && protectedSlot.UsesExternalResource)
        {
            prospectiveExternal = protectedSlot.Engine;
        }
        else if (protectedEngine == VoiceEngine.Supertonic)
        {
            prospectiveExternal = VoiceEngine.Supertonic;
        }

        if (prospectiveExternal is { } extEngine
            && _providers.TryGetValue(extEngine, out var protectedProv)
            && !protectedProv.IsExternalResident())
        {
            total += Math.Max(0, protectedProv.ExternalEstimatedRamMb);
        }
        if (total <= budget) return;

        bool busy = _sessionIdle() != SpeechStateProbe.Idle;
        var scheduledExternals = new HashSet<VoiceEngine>();

        while (total > budget)
        {
            LoadedSlot? victim = null;
            foreach (var slot in _slots.Values)
            {
                if (!slot.OwnedByRegistry) continue;
                if (protectedSlotKey is not null
                    && string.Equals(slot.SlotKey, protectedSlotKey, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (busy && string.Equals(slot.SlotKey, _currentSlotKey, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (_pins.ContainsKey(slot.Synth))
                    continue;

                if (victim is null || slot.LastUsedMs < victim.LastUsedMs)
                    victim = slot;
            }

            if (victim is not null)
            {
                _slots.Remove(victim.SlotKey);
                if (string.Equals(_currentSlotKey, victim.SlotKey, StringComparison.OrdinalIgnoreCase))
                {
                    _current = _supertonic;
                    _currentEngine = VoiceEngine.Supertonic;
                    _currentVoiceBare = null;
                    _currentSlotKey = null;
                    _currentSampleRate = 0;
                }
                DisposeOffGate(victim.Synth, $"LRU-evicted {victim.SlotKey}");
                total -= Math.Max(0, victim.EstimatedRamMb);
                _log($"engine: evicted '{victim.SlotKey}' (~{victim.EstimatedRamMb} MB) to stay within {budget} MB budget");

                // If evicting this slot released the last slot using a shared auxiliary
                // model (e.g. Phonikud), reclaim that external resource too.
                if (victim.UsesExternalResource
                    && _providers.TryGetValue(victim.Engine, out var victimProv)
                    && victimProv.IsExternalResident()
                    && !IsExternalResourceInUseLocked(victim.Engine, protectedSlotKey, busy, protectedEngine)
                    && scheduledExternals.Add(victim.Engine))
                {
                    externalsToUnload ??= new List<ExternalUnloadRequest>(2);
                    externalsToUnload.Add(CreateEvictionUnloadRequestLocked(victimProv));
                    int extMb = Math.Max(0, victimProv.ExternalResidentRamMb);
                    total -= extMb;
                    _log($"engine: scheduling unload of '{victimProv.ExternalResidentName}' (~{extMb} MB) to stay within {budget} MB budget");
                }
                continue;
            }

            // No evictable owned slot remains: unload any idle external/shared engine
            // (Supertonic, Phonikud, etc.) after _gate is released.
            bool reclaimedExternal = false;
            foreach (var p in _providers.Values)
            {
                if (total <= budget) break;
                if (!p.IsExternalResident() || scheduledExternals.Contains(p.Engine)) continue;
                if (IsExternalResourceInUseLocked(p.Engine, protectedSlotKey, busy, protectedEngine)) continue;

                scheduledExternals.Add(p.Engine);
                externalsToUnload ??= new List<ExternalUnloadRequest>(2);
                externalsToUnload.Add(CreateEvictionUnloadRequestLocked(p));
                int extMb = Math.Max(0, p.ExternalResidentRamMb);
                total -= extMb;
                reclaimedExternal = true;
                _log($"engine: scheduling unload of '{p.ExternalResidentName}' (~{extMb} MB) to stay within {budget} MB budget");
            }

            if (!reclaimedExternal)
                break;
        }
    }

    /// <summary>
    /// Unload idle models once <c>IdleUnloadSeconds</c> has elapsed since the last
    /// synthesis/selection activity, suppressed for <see cref="SpeechdSuppressionWindow"/>
    /// (10 minutes) after any Speech Dispatcher render.
    /// </summary>
    /// <returns>Number of engine slots unloaded.</returns>
    public int SweepIdleNow()
    {
        int idleSec = _idleUnloadSeconds();
        if (idleSec <= 0) return 0;

        long now = _nowMs();
        long lastSpeechd = Volatile.Read(ref _lastSpeechdActivityMs);
        if (lastSpeechd != long.MinValue && now - lastSpeechd < (long)SpeechdSuppressionWindow.TotalMilliseconds)
            return 0;

        long idleMs = (long)idleSec * 1000L;
        if (now - Volatile.Read(ref _lastActivityMs) < idleMs)
            return 0;

        if (_sessionIdle() != SpeechStateProbe.Idle)
            return 0;

        int unloaded = 0;
        List<ExternalUnloadRequest>? externalsToUnload = null;
        IDisposable? extScope = null;

        lock (_gate)
        {
            if (_disposed) return 0;

            // Re-read clock and activity markers INSIDE _gate so a concurrent
            // NotifySpeechdActivity, Select, or PinVoice cannot be bypassed by a stale pre-check.
            now = _nowMs();
            lastSpeechd = Volatile.Read(ref _lastSpeechdActivityMs);
            if (lastSpeechd != long.MinValue && now - lastSpeechd < (long)SpeechdSuppressionWindow.TotalMilliseconds)
                return 0;
            if (now - Volatile.Read(ref _lastActivityMs) < idleMs)
                return 0;
            if (_sessionIdle() != SpeechStateProbe.Idle)
                return 0;

            var victims = new List<LoadedSlot>();
            foreach (var slot in _slots.Values)
            {
                if (!slot.OwnedByRegistry) continue;
                if (_pins.ContainsKey(slot.Synth)) continue;
                if (now - slot.LastUsedMs < idleMs) continue;
                victims.Add(slot);
            }

            foreach (var victim in victims)
            {
                _slots.Remove(victim.SlotKey);
                if (string.Equals(_currentSlotKey, victim.SlotKey, StringComparison.OrdinalIgnoreCase))
                {
                    _current = _supertonic;
                    _currentEngine = VoiceEngine.Supertonic;
                    _currentVoiceBare = null;
                    _currentSlotKey = null;
                    _currentSampleRate = 0;
                }
                DisposeOffGate(victim.Synth, $"idle {victim.SlotKey}");
                _log($"engine: unloaded idle '{victim.SlotKey}' after {idleSec} s");
                unloaded++;
            }

            long sweepGen = _anyActivityGeneration;
            foreach (var p in _providers.Values)
            {
                if (!p.IsExternalResident()) continue;
                if (p.Engine == VoiceEngine.Supertonic)
                {
                    if (_pins.ContainsKey(_supertonic)) continue;
                }
                else if (IsExternalResourceInUseLocked(p.Engine, protectedSlotKey: null, busy: false))
                {
                    continue;
                }

                externalsToUnload ??= new List<ExternalUnloadRequest>(2);
                externalsToUnload.Add(new ExternalUnloadRequest(p, sweepGen, FromIdleSweep: true));
            }
            extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
        }

        using (extScope)
        {
            if (externalsToUnload is not null)
            {
                foreach (var req in externalsToUnload)
                {
                    if (TryUnloadExternalGuarded(req))
                    {
                        _log($"engine: unloaded idle '{req.Provider.ExternalResidentName}' after {idleSec} s");
                        unloaded++;
                    }
                }
            }
        }

        if (unloaded > 0)
            ScheduleIdleMemoryTrim();

        return unloaded;
    }

    private void ScheduleIdleMemoryTrim()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _backgroundWork.Track(() =>
            {
                try
                {
                    // Brief pause so any concurrent DisposeAsyncOffGate finishes releasing native ORT buffers,
                    // waking immediately when Dispose() cancels _disposeCts.
                    if (_disposeCts.Token.WaitHandle.WaitOne(150) || Volatile.Read(ref _disposed))
                        return;
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    if (Volatile.Read(ref _disposed)) return;
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    if (!Volatile.Read(ref _disposed))
                        TrimLinuxMallocArena();
                }
                catch { /* best-effort OS memory return */ }
            });
        }
    }

    private static void TrimLinuxMallocArena()
    {
        if (!OperatingSystem.IsLinux()) return;
        try { _ = MallocTrim(0); } catch { /* non-glibc libc */ }
    }

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);

    // ------------------------------------------------------------- calibration

    public bool StartCalibration(string voiceId, Action<string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        if (!StorePath.IsSafeVoiceId(voiceId)) return false;
        if (_piperStore.ModelPath(voiceId) is not { } modelPath) return false;
        if (_piperStore.Calibration(voiceId) is not null) return false;

        string path;
        try
        {
            path = _piperStore.CalibrationPath(voiceId);
            BeforeCalibrationKickoffForTest?.Invoke(voiceId);
        }
        catch (Exception ex)
        {
            _log($"calibrate: skipping '{voiceId}' ({ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()})");
            return false;
        }

        bool usesExternal = _piperStore.Config(voiceId)?.IsPhonikud == true;

        CancellationTokenSource cts;
        CancellationTokenSource? prev = null;
        lock (_gate)
        {
            if (_disposed) return false;
            if (!_calibrationAttempted.Add(voiceId)) return false;
            _calibrationTokens.Remove(voiceId, out prev);
            cts = new CancellationTokenSource();
            _calibrationTokens[voiceId] = cts;
            if (usesExternal)
            {
                _pinnedExternals[VoiceEngine.Piper] = _pinnedExternals.GetValueOrDefault(VoiceEngine.Piper) + 1;
                _retiredExternals.Remove(VoiceEngine.Piper);
                _externalUseGeneration[VoiceEngine.Piper] = _externalUseGeneration.GetValueOrDefault(VoiceEngine.Piper) + 1;
            }

            _backgroundWork.Track(() =>
            {
                ISynthesizer? built = null;
                try
                {
                    cts.Token.ThrowIfCancellationRequested();
                    progress?.Invoke($"calibrating {voiceId} — measuring its rate curve");
                    built = _buildPiper(modelPath);
                    var innerBuilt = built is IExecutionDecisionSource execSrc ? execSrc.InnerSynthesizer : built;
                    var voice = (innerBuilt as Onnx.Ort.PiperSynthesizer)?.Voice ?? _piperStore.Config(voiceId);
                    if (voice is null)
                    {
                        _log($"calibrate: '{voiceId}' has no readable voice config");
                        return;
                    }

                    // Cover hand-built fake synthesizers whose config wasn't readable until _buildPiper ran.
                    if (!usesExternal && voice.IsPhonikud)
                    {
                        lock (_gate)
                        {
                            if (!_disposed)
                            {
                                usesExternal = true;
                                _pinnedExternals[VoiceEngine.Piper] = _pinnedExternals.GetValueOrDefault(VoiceEngine.Piper) + 1;
                                _retiredExternals.Remove(VoiceEngine.Piper);
                                _externalUseGeneration[VoiceEngine.Piper] = _externalUseGeneration.GetValueOrDefault(VoiceEngine.Piper) + 1;
                            }
                        }
                    }

                    string probeText = PiperCalibrator.ProbeTextFor(voice, voiceId);
                    var curve = PiperCalibrator.Measure(
                        scale => AverageSeconds(built, voiceId, voice, scale, probeText, cts.Token),
                        DateTimeOffset.UtcNow,
                        voice.LengthScale,
                        probeText: probeText,
                        cancellationToken: cts.Token);

                    if (!MaySaveCalibration(voiceId, modelPath, path, cts))
                    {
                        _log($"calibrate: '{voiceId}' cancelled before save — voice was removed");
                        return;
                    }

                    BeforeCalibrationSaveForTest?.Invoke(voiceId);

                    if (curve.TrySave(path, out string? error))
                    {
                        if (!MaySaveCalibration(voiceId, modelPath, path, cts))
                        {
                            try { if (File.Exists(path)) File.Delete(path); } catch { }
                            _log($"calibrate: '{voiceId}' cancelled during save — cleaned up {path}");
                            return;
                        }
                        _log($"calibrate: '{voiceId}' delivers up to {curve.MaxRate:F2}x, " +
                             $"{curve.Points.Count} points, saved to {path}");
                        progress?.Invoke($"calibrated {voiceId} — up to {curve.MaxRate:F2}x");
                    }
                    else
                    {
                        _log($"calibrate: measured '{voiceId}' but could not save it to {path}: {error}");
                        progress?.Invoke($"measured {voiceId} but could not save the curve: {error}");
                    }
                }
                catch (OperationCanceledException)
                {
                    _log($"calibrate: '{voiceId}' cancelled");
                }
                catch (Exception ex)
                {
                    _log($"calibrate: could not measure '{voiceId}': {ex.GetType().Name}: " +
                         $"{ex.Message.Split('\n')[0].Trim()}");
                }
                finally
                {
                    (built as IDisposable)?.Dispose();
                    if (usesExternal)
                        ReleaseExternalPin(VoiceEngine.Piper);
                    ReleaseCalibrationToken(voiceId, cts);
                }
            });
        }
        CancelCalibrationOffGate(prev);

        return true;
    }

    public void ForgetCalibration(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _calibrationAttempted.Remove(voiceId);
            _calibrationTokens.Remove(voiceId, out cts);
        }
        if (cts is not null)
            try { cts.Cancel(); } catch { }
    }

    /// <summary>
    /// Unload a Piper voice session if currently resident, switching back to Supertonic
    /// when it was active. Rejects explicit non-Piper ids (such as <c>supertonic:...</c>).
    /// </summary>
    public bool UnloadPiperVoice(string voiceId)
    {
        if (!VoiceId.TryParse(voiceId, out var parsed) || !parsed.MayBePiper)
            return false;
        return UnloadVoiceCore(VoiceEngine.Piper, parsed.Bare);
    }

    /// <summary>Unload any resident slot or external Supertonic session/style matching <paramref name="voiceId"/>.</summary>
    /// <param name="unloadSharedSlot">
    /// For multi-voice shared-slot engines (Supertonic, Kokoro, Phonon, BlueTTS), pass <c>false</c>
    /// when removing a non-last voice so the warm shared ONNX session stays resident for remaining voices.
    /// </param>
    public bool UnloadVoice(string voiceId, bool unloadSharedSlot = true)
    {
        if (!VoiceId.TryParse(voiceId, out var parsed)) return false;
        if (parsed.Engine == VoiceEngine.Supertonic)
            return UnloadSupertonicVoiceCore(parsed.Bare, unloadSharedSlot);
        return UnloadVoiceCore(
            parsed.Engine == VoiceEngine.Unspecified ? VoiceEngine.Piper : parsed.Engine,
            parsed.Bare,
            unloadSharedSlot);
    }

    private bool UnloadSupertonicVoiceCore(string bare, bool unloadSharedSlot)
    {
        ExternalUnloadRequest? externalToUnload = null;
        IDisposable? extScope = null;
        SupertonicEngineProvider? stProvider = null;
        lock (_gate)
        {
            if (_disposed) return false;
            Interlocked.Increment(ref _storeMutationGeneration);
            if (_providers.TryGetValue(VoiceEngine.Supertonic, out var prov))
            {
                stProvider = prov as SupertonicEngineProvider;
                if (unloadSharedSlot
                    && prov.IsExternalResident()
                    && _sessionIdle() == SpeechStateProbe.Idle
                    && !_pins.ContainsKey(_supertonic))
                {
                    externalToUnload = new ExternalUnloadRequest(
                        prov,
                        _externalUseGeneration.GetValueOrDefault(VoiceEngine.Supertonic),
                        FromIdleSweep: false,
                        ExplicitUnload: true);
                    extScope = _backgroundWork.EnterScope();
                }
            }
        }

        bool droppedStyle = stProvider?.DropStyle(bare) ?? false;
        bool unloaded = false;
        using (extScope)
        {
            if (externalToUnload is { } req && TryUnloadExternalGuarded(req))
                unloaded = true;
        }

        if (unloaded)
            _log($"engine: unloaded Supertonic session after removing voice '{bare}'");

        return unloaded || droppedStyle;
    }

    private bool UnloadVoiceCore(VoiceEngine engine, string bare, bool unloadSharedSlot = true)
    {
        ExternalUnloadRequest? externalToUnload = null;
        IDisposable? extScope = null;
        bool unloaded = false;
        bool isSharedEngine = engine is VoiceEngine.Kokoro or VoiceEngine.Phonon or VoiceEngine.BlueTts;
        lock (_gate)
        {
            if (_disposed) return false;
            Interlocked.Increment(ref _storeMutationGeneration);
            if (isSharedEngine && !unloadSharedSlot)
            {
                if (_currentEngine == engine
                    && string.Equals(_currentVoiceBare, bare, StringComparison.OrdinalIgnoreCase)
                    && _sessionIdle() == SpeechStateProbe.Idle)
                {
                    _current = _supertonic;
                    _currentEngine = VoiceEngine.Supertonic;
                    _currentVoiceBare = null;
                    _currentSlotKey = null;
                    _currentSampleRate = 0;
                }
                return false;
            }

            var matching = _slots.Values
                .Where(s => s.OwnedByRegistry
                            && s.Engine == engine
                            && (string.Equals(s.BareVoice, bare, StringComparison.OrdinalIgnoreCase)
                                || isSharedEngine))
                .ToList();

            foreach (var slot in matching)
            {
                bool isCurrent = string.Equals(_currentSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase);
                if (isCurrent && _sessionIdle() != SpeechStateProbe.Idle)
                    continue;

                _slots.Remove(slot.SlotKey);
                if (isCurrent)
                {
                    _current = _supertonic;
                    _currentEngine = VoiceEngine.Supertonic;
                    _currentVoiceBare = null;
                    _currentSlotKey = null;
                    _currentSampleRate = 0;
                }

                DisposeOffGate(slot.Synth, $"removed {EngineCapabilities.For(engine).DisplayName} voice '{bare}'");
                _log($"engine: unloaded {EngineCapabilities.For(engine).DisplayName} voice '{bare}' -> supertonic");
                unloaded = true;
            }

            if (_providers.TryGetValue(engine, out var prov) && prov.IsExternalResident())
            {
                if (!IsExternalResourceInUseLocked(engine, protectedSlotKey: null, busy: false))
                {
                    externalToUnload = CreateEvictionUnloadRequestLocked(prov);
                    extScope = _backgroundWork.EnterScope();
                }
                else if (engine != VoiceEngine.Supertonic
                         && !HasSlotUsingExternalLocked(engine)
                         && _pinnedExternals.GetValueOrDefault(engine) > 0)
                    _retiredExternals.Add(engine);
            }
        }

        using (extScope)
        {
            if (externalToUnload is { } req && TryUnloadExternalGuarded(req))
                unloaded = true;
        }

        return unloaded;
    }

    private void TryStartCalibrationIfNeededLocked(
        string voiceId, ISynthesizer synth, out CancellationTokenSource? prevToCancel)
    {
        prevToCancel = null;
        try
        {
            StartCalibrationIfNeededLocked(voiceId, synth, out prevToCancel);
        }
        catch (Exception ex)
        {
            _log($"calibrate: skipping '{voiceId}' ({ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()})");
        }
    }

    private void StartCalibrationIfNeededLocked(
        string voiceId, ISynthesizer synth, out CancellationTokenSource? prevToCancel)
    {
        prevToCancel = null;
        if (_disposed) return;
        if (!StorePath.IsSafeVoiceId(voiceId)) return;
        if (_calibrationAttempted.Contains(voiceId)) return;
        if (_piperStore.Calibration(voiceId) is not null) return;
        if (_piperStore.ModelPath(voiceId) is not { } modelPath) return;
        var innerSynth = synth is IExecutionDecisionSource execSrc ? execSrc.InnerSynthesizer : synth;
        var voice = (innerSynth as Onnx.Ort.PiperSynthesizer)?.Voice ?? _piperStore.Config(voiceId);
        if (voice is null) return;

        string path = _piperStore.CalibrationPath(voiceId);
        BeforeCalibrationKickoffForTest?.Invoke(voiceId);

        if (!_calibrationAttempted.Add(voiceId)) return;
        _calibrationTokens.Remove(voiceId, out prevToCancel);
        var cts = new CancellationTokenSource();
        _calibrationTokens[voiceId] = cts;

        bool usesExternal = voice.IsPhonikud;
        _pins[synth] = _pins.GetValueOrDefault(synth) + 1;
        if (usesExternal)
        {
            _pinnedExternals[VoiceEngine.Piper] = _pinnedExternals.GetValueOrDefault(VoiceEngine.Piper) + 1;
            _retiredExternals.Remove(VoiceEngine.Piper);
            _externalUseGeneration[VoiceEngine.Piper] = _externalUseGeneration.GetValueOrDefault(VoiceEngine.Piper) + 1;
        }

        _backgroundWork.Track(() =>
        {
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                _log($"calibrate: measuring '{voiceId}' — until it finishes, a requested rate " +
                     "is served by the uncalibrated reciprocal and can be up to 20% out");

                string probeText = PiperCalibrator.ProbeTextFor(voice, voiceId);
                var curve = PiperCalibrator.Measure(
                    scale => AverageSeconds(synth, voiceId, voice, scale, probeText, cts.Token),
                    DateTimeOffset.UtcNow,
                    voice.LengthScale,
                    probeText: probeText,
                    cancellationToken: cts.Token);

                if (!MaySaveCalibration(voiceId, modelPath, path, cts))
                {
                    _log($"calibrate: '{voiceId}' cancelled before save — voice was removed");
                    return;
                }

                BeforeCalibrationSaveForTest?.Invoke(voiceId);

                if (curve.TrySave(path, out string? error))
                {
                    if (!MaySaveCalibration(voiceId, modelPath, path, cts))
                    {
                        try { if (File.Exists(path)) File.Delete(path); } catch { }
                        _log($"calibrate: '{voiceId}' cancelled during save — cleaned up {path}");
                        return;
                    }
                    _log($"calibrate: '{voiceId}' delivers up to {curve.MaxRate:F2}x, " +
                         $"{curve.Points.Count} points, saved to {path}");
                }
                else
                    _log($"calibrate: measured '{voiceId}' but could not save it to {path}: {error}. " +
                         "It will be measured again on the next daemon start.");
            }
            catch (OperationCanceledException)
            {
                _log($"calibrate: '{voiceId}' cancelled");
            }
            catch (ObjectDisposedException)
            {
                _log($"calibrate: '{voiceId}' abandoned — the voice is no longer loaded");
            }
            catch (Exception ex)
            {
                _log($"calibrate: could not measure '{voiceId}': {ex.GetType().Name}: " +
                     $"{ex.Message.Split('\n')[0].Trim()}");
            }
            finally
            {
                Release(synth, voice: null, usesExternal ? VoiceEngine.Piper : null, slotKey: null, touchActivity: false);
                ReleaseCalibrationToken(voiceId, cts);
            }
        });
    }

    private bool MaySaveCalibration(string voiceId, string modelPath, string calibrationPath, CancellationTokenSource cts)
    {
        string? dir = Path.GetDirectoryName(calibrationPath);
        if (cts.IsCancellationRequested || !File.Exists(modelPath)
            || (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)))
            return false;
        lock (_gate)
        {
            return !_disposed
                   && _calibrationTokens.TryGetValue(voiceId, out var active)
                   && ReferenceEquals(active, cts)
                   && File.Exists(modelPath)
                   && (string.IsNullOrEmpty(dir) || Directory.Exists(dir));
        }
    }

    private void ReleaseCalibrationToken(string voiceId, CancellationTokenSource cts)
    {
        lock (_gate)
        {
            if (_calibrationTokens.TryGetValue(voiceId, out var active) && ReferenceEquals(active, cts))
                _calibrationTokens.Remove(voiceId);
        }
        try { cts.Dispose(); } catch { }
    }

    private static double AverageSeconds(
        ISynthesizer piper, string voiceId, PiperVoiceConfig voice, float lengthScale,
        string probeText, CancellationToken cancellationToken)
    {
        double total = 0;
        for (int i = 0; i < PiperCalibrator.Repeats; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var options = new PiperOptions(voiceId,
                LengthScale: lengthScale,
                NoiseScale: voice.NoiseScale,
                NoiseW: voice.NoiseW,
                SilenceSeconds: 0f);
            total += piper.Synthesize(probeText, options, cancellationToken).Length / (double)piper.SampleRate;
        }
        return total / PiperCalibrator.Repeats;
    }

    // -------------------------------------------------------- pinning & dispose

    private EngineLease PinSpecificLocked(
        ISynthesizer engine, VoiceEngine kind, string? voice, int sampleRate, string? slotKey, bool usesExternal = false)
    {
        _pins[engine] = _pins.GetValueOrDefault(engine) + 1;
        if (voice is not null)
        {
            var key = (kind, voice);
            _pinnedVoices[key] = _pinnedVoices.GetValueOrDefault(key) + 1;
            _pinnedEngineRenders[kind] = _pinnedEngineRenders.GetValueOrDefault(kind) + 1;
        }
        if (kind == VoiceEngine.Supertonic || usesExternal)
            _externalUseGeneration[kind] = _externalUseGeneration.GetValueOrDefault(kind) + 1;
        if (usesExternal && kind != VoiceEngine.Supertonic)
        {
            _pinnedExternals[kind] = _pinnedExternals.GetValueOrDefault(kind) + 1;
            _retiredExternals.Remove(kind);
        }
        return new EngineLease(this, engine, kind, voice, sampleRate, slotKey, usesExternal && kind != VoiceEngine.Supertonic);
    }

    private void ReleaseExternalPin(VoiceEngine engine)
    {
        lock (_gate)
        {
            if (_pinnedExternals.TryGetValue(engine, out int extCount))
            {
                if (extCount <= 1)
                {
                    _pinnedExternals.Remove(engine);
                    if (!_disposed
                        && _retiredExternals.Remove(engine)
                        && _providers.TryGetValue(engine, out var prov)
                        && prov.IsExternalResident()
                        && !IsExternalResourceInUseLocked(engine, protectedSlotKey: null, busy: false))
                    {
                        TrackExternalUnloadLocked(CreateEvictionUnloadRequestLocked(prov));
                    }
                }
                else
                {
                    _pinnedExternals[engine] = extCount - 1;
                }
            }
        }
    }

    private void Release(
        ISynthesizer engine,
        string? voice,
        VoiceEngine? pinnedExternalEngine = null,
        string? slotKey = null,
        bool touchActivity = false,
        VoiceEngine engineKind = VoiceEngine.Unspecified)
    {
        lock (_gate)
        {
            if (touchActivity && !_disposed)
            {
                long now = BumpActivityLocked();
                if (slotKey is not null && _slots.TryGetValue(slotKey, out var slot))
                    slot.LastUsedMs = now;
            }

            if (pinnedExternalEngine is { } extEng && _pinnedExternals.TryGetValue(extEng, out int extCount))
            {
                if (extCount <= 1)
                {
                    _pinnedExternals.Remove(extEng);
                    if (!_disposed
                        && _retiredExternals.Remove(extEng)
                        && _providers.TryGetValue(extEng, out var prov)
                        && prov.IsExternalResident()
                        && !IsExternalResourceInUseLocked(extEng, protectedSlotKey: null, busy: false))
                    {
                        TrackExternalUnloadLocked(CreateEvictionUnloadRequestLocked(prov));
                    }
                }
                else
                {
                    _pinnedExternals[extEng] = extCount - 1;
                }
            }

            if (voice is not null)
            {
                var vKey = (engineKind, voice);
                if (_pinnedVoices.TryGetValue(vKey, out int v))
                {
                    if (v <= 1) _pinnedVoices.Remove(vKey);
                    else _pinnedVoices[vKey] = v - 1;
                }
                if (_pinnedEngineRenders.TryGetValue(engineKind, out int er))
                {
                    if (er <= 1) _pinnedEngineRenders.Remove(engineKind);
                    else _pinnedEngineRenders[engineKind] = er - 1;
                }
            }

            if (_pins.TryGetValue(engine, out int n))
            {
                if (n > 1)
                {
                    _pins[engine] = n - 1;
                }
                else
                {
                    _pins.Remove(engine);
                    if (_retired.Remove(engine))
                        DisposeOffGate(engine, "a voice a render was still using");
                }
            }
        }
    }

    /// <summary>Caller holds <c>_gate</c> and has verified <c>!_disposed</c>.</summary>
    private void TrackExternalUnloadLocked(ExternalUnloadRequest req)
    {
        _backgroundWork.Track(() =>
        {
            try { TryUnloadExternalGuarded(req); }
            catch (Exception ex) { _log($"engine: unloading '{req.Provider.ExternalResidentName}' failed: {ex.Message}"); }
        });
    }

    /// <summary>Whether any active render holds a lease on <paramref name="voiceId"/>.</summary>
    public bool IsRendering(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        if (VoiceId.TryParse(voiceId, out var parsed))
        {
            lock (_gate)
            {
                if (parsed.Engine != VoiceEngine.Unspecified)
                    return _pinnedVoices.ContainsKey((parsed.Engine, parsed.Bare));
                foreach (var k in _pinnedVoices.Keys)
                    if (string.Equals(k.Bare, parsed.Bare, StringComparison.OrdinalIgnoreCase))
                        return true;
                return false;
            }
        }
        string trimmed = voiceId.Trim();
        lock (_gate)
        {
            foreach (var k in _pinnedVoices.Keys)
                if (string.Equals(k.Bare, trimmed, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    /// <summary>Whether any active render holds a lease on any voice of <paramref name="engine"/>.</summary>
    public bool IsEngineRendering(VoiceEngine engine)
    {
        lock (_gate) return _pinnedEngineRenders.GetValueOrDefault(engine) > 0;
    }

    /// <summary>Under <c>_gate</c>.</summary>
    private void DisposeOffGate(ISynthesizer? synth, string what)
    {
        if (synth is null || ReferenceEquals(synth, _supertonic)) return;

        if (_pins.ContainsKey(synth))
        {
            _retired.Add(synth);
            return;
        }

        TrackDisposeLocked(synth, what);
    }

    /// <summary>Caller holds <c>_gate</c>. Queues tracked off-gate native teardown so <see cref="Dispose"/> drains it.</summary>
    private void TrackDisposeLocked(ISynthesizer synth, string what)
    {
        _backgroundWork.Track(() => DisposeSyncOffGate(synth, what));
    }

    /// <summary>Caller does NOT hold <c>_gate</c>. Tracks off-gate disposal if live, else disposes synchronously.</summary>
    private void DisposeOutsideGate(ISynthesizer synth, string what)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                TrackDisposeLocked(synth, what);
                return;
            }
        }
        DisposeSyncOffGate(synth, what);
    }

    private void DisposeSyncOffGate(ISynthesizer synth, string what)
    {
        try { synth.Dispose(); }
        catch (Exception ex) { _log($"engine: releasing {what} failed: {ex.Message}"); }
        finally
        {
            if (!Volatile.Read(ref _disposed))
                TrimLinuxMallocArena();
        }
    }

    // ----------------------------------------- IStreamingSynthesizer, delegated

    public int SampleRate
    {
        get
        {
            ISynthesizer cur;
            int cached;
            lock (_gate)
            {
                cur = _current;
                cached = _currentSampleRate;
            }
            return cached > 0 ? cached : cur.SampleRate;
        }
    }

    public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
        SynthesizeDetailed(text, options, cancellationToken).Pcm;

    public SynthesisResult SynthesizeDetailed(
        string text,
        SynthesisOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        Volatile.Write(ref _lastActivityMs, _nowMs());

        using var lease = AcquireLeaseForOptions(options);
        return lease.SynthesizePinnedDetailed(text, options, cancellationToken);
    }

    internal short[] SynthesizeWithRate(
        string text,
        SynthesisOptions options,
        out int sampleRate,
        CancellationToken cancellationToken = default)
    {
        var result = SynthesizeDetailed(text, options, cancellationToken);
        sampleRate = result.SampleRate;
        return result.Pcm;
    }

    public bool CanStream(SynthesisOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        VoiceEngine target = EngineForOptions(options);
        string? precision = target != VoiceEngine.Supertonic
            ? _precisionForVoice(VoiceIdForOptions(options, target).ToString())
            : null;

        ISynthesizer? synthToProbe = null;
        bool pinnedForProbe = false;
        bool providerSupports = false;
        lock (_gate)
        {
            if (_disposed) return false;

            if (target == VoiceEngine.Supertonic)
            {
                synthToProbe = _supertonic;
                _pins[_supertonic] = _pins.GetValueOrDefault(_supertonic) + 1;
                pinnedForProbe = true;
            }
            else if (_providers.TryGetValue(target, out var provider))
            {
                var vid = VoiceIdForOptions(options, target);
                string slotKey = provider.SlotKey(vid, precision);
                if (_slots.TryGetValue(slotKey, out var slot))
                {
                    synthToProbe = slot.Synth;
                    _pins[slot.Synth] = _pins.GetValueOrDefault(slot.Synth) + 1;
                    pinnedForProbe = true;
                }
                else
                {
                    providerSupports = provider.SupportsStreaming;
                }
            }
        }

        if (synthToProbe is not null)
        {
            try
            {
                return synthToProbe is IStreamingSynthesizer s && s.CanStream(options);
            }
            finally
            {
                if (pinnedForProbe)
                    Release(synthToProbe, voice: null);
            }
        }
        return providerSupports;
    }

    public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
        string text,
        SynthesisOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        Volatile.Write(ref _lastActivityMs, _nowMs());

        using var lease = AcquireLeaseForOptions(options);
        await foreach (var block in lease.SynthesizePinnedStreamAsync(text, options, cancellationToken)
                           .WithCancellation(cancellationToken))
        {
            yield return block;
        }
    }

    private EngineLease AcquireLeaseForOptions(SynthesisOptions options)
    {
        VoiceEngine engine = EngineForOptions(options);
        if (engine == VoiceEngine.Supertonic)
        {
            lock (_gate)
                ObjectDisposedException.ThrowIf(_disposed, this);

            int rate = _supertonic.SampleRate;
            List<ExternalUnloadRequest>? externalsToUnload = null;
            IDisposable? extScope = null;
            EngineLease? stLease = null;
            try
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    BumpActivityLocked(externalEngine: VoiceEngine.Supertonic);
                    stLease = PinSpecificLocked(_supertonic, VoiceEngine.Supertonic, null, rate, slotKey: null, usesExternal: true);
                    EnforceRamBudgetLocked(protectedSlotKey: null, out externalsToUnload, protectedEngine: VoiceEngine.Supertonic);
                    extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                }
                UnloadExternals(externalsToUnload, extScope);
                extScope = null;
                return stLease;
            }
            catch
            {
                extScope?.Dispose();
                if (stLease is not null)
                    try { stLease.Dispose(); } catch { }
                throw;
            }
        }

        IEngineProvider? provider;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _providers.TryGetValue(engine, out provider);
        }

        if (provider is null)
            throw new InvalidOperationException($"{EngineCapabilities.For(engine).DisplayName} engine is not available.");

        var voiceId = VoiceIdForOptions(options, engine);
        string? precision = _precisionForVoice(voiceId.ToString());
        return GetOrLoadSlotAndPin(provider, voiceId, precision, startCalibration: true, pinVoice: true);
    }

    private string? SlotKeyForOptions(SynthesisOptions options, VoiceEngine engine)
    {
        IEngineProvider? provider;
        lock (_gate) _providers.TryGetValue(engine, out provider);
        if (provider is null) return null;
        var vid = VoiceIdForOptions(options, engine);
        return provider.SlotKey(vid, _precisionForVoice(vid.ToString()));
    }

    private static VoiceEngine EngineForOptions(SynthesisOptions options) => options switch
    {
        SupertonicOptions => VoiceEngine.Supertonic,
        PiperOptions => VoiceEngine.Piper,
        KokoroOptions => VoiceEngine.Kokoro,
        PhononOptions => VoiceEngine.Phonon,
        BlueTtsOptions => VoiceEngine.BlueTts,
        _ => VoiceEngine.Supertonic,
    };

    private static VoiceId VoiceIdForOptions(SynthesisOptions options, VoiceEngine engine) =>
        new(engine, VoiceId.Parse(options.VoiceId).Bare);

    public async Task PreloadAsync(CancellationToken cancellationToken = default)
    {
        ISynthesizer current;
        VoiceEngine activeEngine;
        string? activeVoiceBare;
        VoiceEngine? pinnedExternal = null;
        IDisposable preloadScope;
        CancellationTokenSource linkedCts;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Link _disposeCts BEFORE mutating pins so a pre-disposed caller token cannot leak a pin.
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            preloadScope = _backgroundWork.EnterScope();

            current = _current;
            activeEngine = _currentEngine;
            activeVoiceBare = _currentVoiceBare;
            _pins[current] = _pins.GetValueOrDefault(current) + 1;
            bool usesExternal = _currentEngine == VoiceEngine.Supertonic
                || (_currentSlotKey is not null
                    && _slots.TryGetValue(_currentSlotKey, out var curSlot)
                    && curSlot.UsesExternalResource);
            BumpActivityLocked(externalEngine: usesExternal ? _currentEngine : null);
            if (usesExternal && _currentEngine != VoiceEngine.Supertonic)
            {
                _pinnedExternals[_currentEngine] = _pinnedExternals.GetValueOrDefault(_currentEngine) + 1;
                _retiredExternals.Remove(_currentEngine);
                pinnedExternal = _currentEngine;
            }
        }

        CancellationToken token = linkedCts.Token;
        try
        {
            await current.PreloadAsync(token).ConfigureAwait(false);

            // For Phonon, also warm the active voice's 125-frame KV prefix (~180 ms)
            // so even the very first utterance streams at ~53 ms TTFA instead of ~240 ms.
            ISynthesizer inner = current is IExecutionDecisionSource src ? src.InnerSynthesizer : current;
            if (inner is Onnx.Shared.Phonon.PhononSynthesizer phonon
                && !string.IsNullOrWhiteSpace(activeVoiceBare))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await Task.Run(() => phonon.WarmVoicePrefix(activeVoiceBare, token), token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch { /* non-fatal: first Synthesize falls back cleanly to full prefill */ }
                return;
            }

            // For GPU-accelerated engines (Kokoro, BlueTTS, Piper, Supertonic) and BlueTTS
            // lazy phonemizers (polyg2p / RenikudPlus), run minimal 1-word / 1-step warmup
            // pass(es) while idle through `current` (the GPU fallback wrapper) so cuDNN/CUDA
            // kernel compilation, voice styles, and phonemizers finish in the background and
            // broken-GPU runtime faults recover automatically before the first hotkey press.
            IReadOnlyList<PreloadWarmupStep>? steps = _resolveWarmupSteps?.Invoke(activeEngine, activeVoiceBare);
            if (steps is null
                && inner is Onnx.Shared.Kokoro.KokoroSynthesizer
                && !string.IsNullOrWhiteSpace(activeVoiceBare))
            {
                string lang = KokoroVocab.LanguageFromVoiceId(activeVoiceBare);
                steps =
                [
                    new PreloadWarmupStep(
                        VoiceSampleText.WarmupWordForLanguage(lang),
                        new KokoroOptions(activeVoiceBare, lang, Speed: 1.0f, SilenceSeconds: 0f),
                        GpuOnly: true),
                ];
            }

            if (steps is not { Count: > 0 })
                return;

            foreach (var step in steps)
            {
                token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _disposed) || _sessionIdle() != SpeechStateProbe.Idle)
                    break;

                if (step.GpuOnly && !IsRunningOnGpu(current, activeEngine))
                    continue;

                try
                {
                    if (current is ProviderSwitchingSynthesizer switcher && step.Options is SupertonicOptions stOpts)
                    {
                        await Task.Run(() => switcher.Warmup(step.Text, stOpts, token), token)
                            .ConfigureAwait(false);
                    }
                    else if (current is EngineGpuFallbackSynthesizer fallback)
                    {
                        await Task.Run(() => fallback.Warmup(step.Text, step.Options, token), token)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await Task.Run(() => _ = current.SynthesizeDetailed(step.Text, step.Options, token), token)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* non-fatal: first real utterance still runs cleanly */ }
            }
        }
        finally
        {
            Release(current, voice: null, pinnedExternal);
            linkedCts.Dispose();
            preloadScope.Dispose();
        }
    }

    private bool IsRunningOnGpu(ISynthesizer current, VoiceEngine activeEngine)
    {
        if (current is IExecutionDecisionSource execSrc)
            return ExecutionProviders.IsGpu(execSrc.CurrentDecision.Provider);
        if (current is ProviderSwitchingSynthesizer switcher)
            return ExecutionProviders.IsGpu(switcher.Decision.Provider);

        var (dec, _) = ResolveExecutionFor(activeEngine);
        return dec is not null && ExecutionProviders.IsGpu(dec.Provider);
    }

    public void Dispose()
    {
        List<ISynthesizer> release = [];
        CancellationTokenSource[] calibrations;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            calibrations = _calibrationTokens.Values.ToArray();
            _calibrationTokens.Clear();

            foreach (var slot in _slots.Values)
                if (slot.OwnedByRegistry) release.Add(slot.Synth);
            _slots.Clear();

            release.AddRange(_retired);
            _retired.Clear();
            _pins.Clear();
            _pinnedVoices.Clear();
            _pinnedEngineRenders.Clear();
            _pinnedExternals.Clear();
            _retiredExternals.Clear();
            _current = _supertonic;
            _currentEngine = VoiceEngine.Supertonic;
            _currentVoiceBare = null;
            _currentSlotKey = null;
            _currentSampleRate = 0;
        }

        // Cancel in-flight preloads, idle trims, and Piper calibrations FIRST so native
        // ONNX RunOptions.Terminate fires immediately before waiting on session drains.
        try { _disposeCts.Cancel(); } catch { }
        foreach (var cts in calibrations)
        {
            try { cts.Cancel(); } catch { }
        }

        if (_idleTimer is not null)
        {
            try
            {
                using var timerDone = new ManualResetEvent(false);
                if (_idleTimer.Dispose(timerDone))
                    timerDone.WaitOne(BackgroundDisposeDrainTimeout);
            }
            catch { }
        }

        // Drain background preloads, calibrations, and off-gate disposals BEFORE disposing
        // resident slots so in-flight background work never touches a disposed session.
        bool drained = _backgroundWork.Drain(BackgroundDisposeDrainTimeout);

        foreach (var synth in release)
        {
            try { synth.Dispose(); } catch { /* going away either way */ }
        }

        if (drained)
        {
            try { _disposeCts.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// One render's pinned hold on a specific engine instance. Every chunk of the
    /// render goes through this lease so a concurrent swap, LRU eviction, or idle
    /// unload cannot dispose the native session underneath it.
    /// </summary>
    public sealed class EngineLease : IDisposable
    {
        private readonly EngineRegistry _owner;
        private readonly VoiceEngine _engineKind;
        private readonly string? _voice;
        private readonly string? _slotKey;
        private readonly bool _pinsExternal;
        private ISynthesizer? _engine;

        internal EngineLease(
            EngineRegistry owner, ISynthesizer engine, VoiceEngine engineKind, string? voice, int sampleRate, string? slotKey, bool pinsExternal = false)
        {
            _owner = owner;
            _engine = engine;
            _engineKind = engineKind;
            _voice = voice;
            _slotKey = slotKey;
            _pinsExternal = pinsExternal;
            SampleRate = sampleRate;
        }

        public int SampleRate { get; }

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            Synthesize(text, options, out _, cancellationToken);

        public short[] Synthesize(string text, SynthesisOptions options, out int sampleRate, CancellationToken cancellationToken = default)
        {
            var result = SynthesizeDetailed(text, options, cancellationToken);
            sampleRate = result.SampleRate;
            return result.Pcm;
        }

        public SynthesisResult SynthesizeDetailed(
            string text,
            SynthesisOptions options,
            CancellationToken cancellationToken = default)
        {
            var engine = Volatile.Read(ref _engine) ?? throw new ObjectDisposedException(nameof(EngineLease));
            if (MatchesPinned(options))
                return SynthesizeWithEngineDetailed(engine, text, options, cancellationToken);

            return _owner.SynthesizeDetailed(text, options, cancellationToken);
        }

        internal SynthesisResult SynthesizePinnedDetailed(
            string text,
            SynthesisOptions options,
            CancellationToken cancellationToken = default)
        {
            var engine = Volatile.Read(ref _engine) ?? throw new ObjectDisposedException(nameof(EngineLease));
            return SynthesizeWithEngineDetailed(engine, text, options, cancellationToken);
        }

        private SynthesisResult SynthesizeWithEngineDetailed(
            ISynthesizer engine,
            string text,
            SynthesisOptions options,
            CancellationToken cancellationToken)
        {
            _owner.TouchLeaseActivity(_slotKey, _engineKind, _pinsExternal);
            var detailed = engine.SynthesizeDetailed(text, options, cancellationToken);
            _owner.TouchLeaseActivity(_slotKey, _engineKind, _pinsExternal);
            return detailed.SampleRate > 0 ? detailed : detailed with { SampleRate = SampleRate };
        }

        public bool CanStream(SynthesisOptions options)
        {
            var engine = Volatile.Read(ref _engine);
            if (engine is null) return false;
            if (MatchesPinned(options))
                return engine is IStreamingSynthesizer s && s.CanStream(options);
            return _owner.CanStream(options);
        }

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var engine = Volatile.Read(ref _engine) ?? throw new ObjectDisposedException(nameof(EngineLease));
            if (MatchesPinned(options))
            {
                await foreach (var block in SynthesizeWithEngineStreamAsync(engine, text, options, cancellationToken)
                                   .WithCancellation(cancellationToken))
                {
                    yield return block;
                }
                yield break;
            }

            await foreach (var block in _owner.SynthesizeStreamAsync(text, options, cancellationToken)
                               .WithCancellation(cancellationToken))
            {
                yield return block;
            }
        }

        internal async IAsyncEnumerable<StreamingAudioBlock> SynthesizePinnedStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var engine = Volatile.Read(ref _engine) ?? throw new ObjectDisposedException(nameof(EngineLease));
            await foreach (var block in SynthesizeWithEngineStreamAsync(engine, text, options, cancellationToken)
                               .WithCancellation(cancellationToken))
            {
                yield return block;
            }
        }

        private async IAsyncEnumerable<StreamingAudioBlock> SynthesizeWithEngineStreamAsync(
            ISynthesizer engine,
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            _owner.TouchLeaseActivity(_slotKey, _engineKind, _pinsExternal);
            if (engine is IStreamingSynthesizer streaming && streaming.CanStream(options))
            {
                await foreach (var block in streaming.SynthesizeStreamAsync(text, options, cancellationToken)
                                   .WithCancellation(cancellationToken))
                {
                    _owner.TouchLeaseActivity(_slotKey, _engineKind, _pinsExternal);
                    yield return block.SampleRate > 0 ? block : block with { SampleRate = SampleRate };
                }
                yield break;
            }

            var detailed = engine.SynthesizeDetailed(text, options, cancellationToken);
            _owner.TouchLeaseActivity(_slotKey, _engineKind, _pinsExternal);
            int rate = detailed.SampleRate > 0 ? detailed.SampleRate : SampleRate;
            yield return new StreamingAudioBlock(detailed.Pcm, rate, IsFinal: true, detailed.WordTimings);
        }

        private bool MatchesPinned(SynthesisOptions options)
        {
            VoiceEngine requested = EngineForOptions(options);
            if (requested != _engineKind) return false;
            if (_engineKind == VoiceEngine.Supertonic) return true;
            if (_slotKey is not null && _owner.SlotKeyForOptions(options, requested) is { } targetSlotKey)
                return string.Equals(targetSlotKey, _slotKey, StringComparison.OrdinalIgnoreCase);
            if (_engineKind == VoiceEngine.Piper)
                return _voice is not null && string.Equals(VoiceId.Parse(options.VoiceId).Bare, _voice, StringComparison.OrdinalIgnoreCase);
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _engine, null) is { } engine)
                _owner.Release(engine, _voice, _pinsExternal ? _engineKind : null, _slotKey, touchActivity: true, engineKind: _engineKind);
        }
    }
}
