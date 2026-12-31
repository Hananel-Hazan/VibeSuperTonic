using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Supertonic;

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

/// <summary>Active settings context passed to <see cref="IEngineProvider.BuildStartupWarmupSteps"/>.</summary>
public readonly record struct WarmupContext(
    string? BareVoice,
    string Language,
    int TotalStep,
    float EngineSpeed,
    float CfgScale,
    bool AutoDetectLanguage,
    Func<string, string?>? VoiceForLanguage = null);

/// <summary>
/// Pluggable backend factory and lifecycle contract registered with <see cref="EngineRegistry"/>
/// for one <see cref="VoiceEngine"/>.
/// </summary>
public interface IEngineProvider
{
    VoiceEngine Engine { get; }
    EngineDescriptor Descriptor => EngineCapabilities.For(Engine);
    string Key => Descriptor.Key;

    /// <summary>True when <paramref name="voice"/> can be served by this provider.</summary>
    bool OwnsVoice(VoiceId voice);

    /// <summary>True when this engine currently has usable assets/voices installed on disk.</summary>
    bool IsInstalled => true;

    /// <summary>Resolution priority for unqualified voice IDs (lower wins; fallback engines use high priority).</summary>
    int UnqualifiedPriority => 50;

    /// <summary>True only when this provider acts as fallback owner for unknown unqualified IDs.</summary>
    bool OwnsFallbackUnqualified => false;

    /// <summary>True when startup selection should bind the slot lazily without probing <see cref="ISynthesizer.SampleRate"/>.</summary>
    bool DeferSampleRateOnStartup => false;

    /// <summary>True when all voices of this engine share one ONNX session slot (per precision).</summary>
    bool SharesSingleSlot => Descriptor.StoreLayout != VoiceStoreLayout.PerVoiceSubdir;

    /// <summary>Canonical resident-slot key for <paramref name="voice"/> at <paramref name="precision"/>.</summary>
    string SlotKey(VoiceId voice, string? precision);

    /// <summary>Estimated resident RAM in MiB for the slot, used by LRU eviction.</summary>
    int EstimatedRamMb(VoiceId voice, string? precision) => Descriptor.EstimatedRamMb(ResolveEffectivePrecision(precision));

    /// <summary>Known native sample rate in Hz without loading the ONNX model, or 0 if unknown/deferred.</summary>
    int KnownSampleRate(VoiceId voice) => Descriptor.DefaultSampleRate;

    /// <summary>Whether instances built by this provider can stream blocks incrementally.</summary>
    bool SupportsStreaming => Descriptor.SupportsStreaming;

    /// <summary>Whether <see cref="EngineRegistry"/> owns and disposes instances built by <see cref="Create"/>.</summary>
    bool OwnsInstances => true;

    /// <summary>
    /// Build a synthesizer for <paramref name="voice"/>. Invoked outside
    /// <see cref="EngineRegistry"/>'s state lock (serialized per slot key).
    /// </summary>
    ISynthesizer Create(VoiceId voice, string? precision);

    bool TryUnloadExternal() => false;
    bool TryUnloadExternal(Func<bool>? canUnload) => (canUnload is null || canUnload()) && TryUnloadExternal();
    bool IsExternalResident() => false;
    int ExternalResidentRamMb => IsExternalResident() ? ExternalEstimatedRamMb : 0;
    int ExternalEstimatedRamMb => EstimatedRamMb(new VoiceId(Engine, ""), null);
    string ExternalResidentName => Key;
    bool UsesExternalResource(VoiceId voice) => !OwnsInstances;

    void InvalidateStore() { }

    string? ResolveEffectivePrecision(string? requestedPrecision) =>
        Descriptor.ResolvePrecision(requestedPrecision);

    string? ResolveRepresentativeVoice(string? preferredVoice = null) =>
        !string.IsNullOrWhiteSpace(preferredVoice) ? VoiceId.Parse(preferredVoice).Bare : null;

    string? LanguageForVoice(string voiceId) => Descriptor.SupportedLanguages.FirstOrDefault() ?? "en";

    SynthesisOptions? BuildSynthesisOptions(
        string bareVoice, string? language, float speedOrRate, int totalStep,
        float cfgScale, float silenceSeconds, string? precision) => null;

    IReadOnlyList<PreloadWarmupStep> BuildStartupWarmupSteps(WarmupContext context) => [];

    bool OnPostInstall(
        string voiceId,
        Action<string>? progress = null,
        Func<bool, IDisposable?>? pinExternal = null) => false;

    void OnBeforeRemove(string voiceId) { }

    void OnAfterRemove(string voiceId, ISynthesizer? residentSlotSynth) { }

    void OnSlotActivated(
        string? bareVoice,
        ISynthesizer synth,
        Func<bool, IDisposable?>? pinSlotAndExternal) { }

    void WarmSlotAfterPreload(string? bareVoice, ISynthesizer innerSynth, CancellationToken token) { }

    void DrainBackgroundWork(TimeSpan timeout) { }

    ExecutionDecision? ResolveExecution(string? precision) => null;
    int ResolveInterOpThreads() => 0;
    bool SupportsBenchmark => false;

    ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider) =>
        throw new NotSupportedException($"{Key} provider does not support isolated benchmark sessions.");
}

/// <summary>Provider adapter for Supertonic 3 (resident inside <see cref="EngineRegistry"/>'s slots).</summary>
public sealed class SupertonicEngineProvider : IEngineProvider
{
    private readonly Func<ISynthesizer> _buildSupertonic;
    private readonly StampCachedVoiceStore? _store;
    private readonly Func<int, string, ISynthesizer>? _buildForBenchmark;
    private readonly Func<string?, ExecutionDecision>? _resolveExecution;
    private readonly Func<int>? _resolveInterOp;

    public SupertonicEngineProvider(
        Func<ISynthesizer> buildSupertonic,
        string? modelsRoot = null,
        Func<string?, ExecutionDecision>? resolveExecution = null,
        Func<int>? resolveInterOp = null,
        Func<int, string, ISynthesizer>? buildForBenchmark = null)
    {
        _buildSupertonic = buildSupertonic ?? throw new ArgumentNullException(nameof(buildSupertonic));
        _store = string.IsNullOrWhiteSpace(modelsRoot)
            ? null
            : new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Supertonic);
        _resolveExecution = resolveExecution;
        _resolveInterOp = resolveInterOp;
        _buildForBenchmark = buildForBenchmark;
    }

    public SupertonicEngineProvider(
        ISynthesizer supertonic,
        string? modelsRoot = null,
        Func<string?, ExecutionDecision>? resolveExecution = null,
        Func<int>? resolveInterOp = null,
        Func<int, string, ISynthesizer>? buildForBenchmark = null)
        : this(
            () => supertonic ?? throw new ArgumentNullException(nameof(supertonic)),
            modelsRoot,
            resolveExecution,
            resolveInterOp,
            buildForBenchmark)
    {
    }

    public VoiceEngine Engine => VoiceEngine.Supertonic;
    public EngineDescriptor Descriptor => EngineCapabilities.Supertonic;
    public string Key => Descriptor.Key;
    public bool OwnsInstances => true;
    public int UnqualifiedPriority => 100;
    public bool OwnsFallbackUnqualified => true;
    public bool DeferSampleRateOnStartup => true;

    public bool IsInstalled
    {
        get
        {
            if (_store is null) return true;
            var snap = _store.Snapshot();
            return snap.HasModel && snap.InstalledVoices.Count > 0;
        }
    }

    public bool OwnsVoice(VoiceId voice)
    {
        if (voice.Engine == VoiceEngine.Supertonic)
            return true;
        if (voice.Engine != VoiceEngine.Unspecified)
            return false;
        if (_store is null)
            return true;
        var snap = _store.Snapshot();
        return snap.HasModel && !string.IsNullOrWhiteSpace(voice.Bare) && _store.HasVoice(voice.Bare);
    }
    public string SlotKey(VoiceId voice, string? precision) => Key;
    public int EstimatedRamMb(VoiceId voice, string? precision) => Descriptor.EstimatedRamMb(precision);
    public int KnownSampleRate(VoiceId voice) => 0;

    public string? ResolveRepresentativeVoice(string? preferredVoice = null)
    {
        string? bare = !string.IsNullOrWhiteSpace(preferredVoice) ? VoiceId.Parse(preferredVoice).Bare : null;
        if (_store is null)
            return bare ?? "M1";

        var voices = _store.Voices;
        if (bare is not null && voices.Any(v => string.Equals(v, bare, StringComparison.OrdinalIgnoreCase)))
            return bare;
        return voices.FirstOrDefault() ?? bare ?? "M1";
    }

    public SynthesisOptions? BuildSynthesisOptions(
        string bareVoice, string? language, float speedOrRate, int totalStep,
        float cfgScale, float silenceSeconds, string? precision)
    {
        string defaultLang = Descriptor.SupportedLanguages.FirstOrDefault() ?? "en";
        return new SupertonicOptions(
            bareVoice,
            string.IsNullOrWhiteSpace(language) ? defaultLang : language,
            Math.Max(1, totalStep),
            speedOrRate,
            silenceSeconds);
    }

    public IReadOnlyList<PreloadWarmupStep> BuildStartupWarmupSteps(WarmupContext context)
    {
        string voice = string.IsNullOrWhiteSpace(context.BareVoice) ? "M1" : context.BareVoice;
        string lang = string.IsNullOrWhiteSpace(context.Language)
            ? (Descriptor.SupportedLanguages.FirstOrDefault() ?? "en")
            : context.Language;
        return
        [
            new PreloadWarmupStep(
                VoiceSampleText.WarmupWordForLanguage(lang),
                new SupertonicOptions(voice, lang, TotalStep: 1, Speed: 1.0f, SilenceSeconds: 0f),
                GpuOnly: true),
        ];
    }

    public ISynthesizer Create(VoiceId voice, string? precision) => _buildSupertonic();

    public void InvalidateStore() => _store?.Invalidate();

    public bool OnPostInstall(
        string voiceId,
        Action<string>? progress = null,
        Func<bool, IDisposable?>? pinExternal = null)
    {
        _store?.Invalidate();
        return false;
    }

    public void OnAfterRemove(string voiceId, ISynthesizer? residentSlotSynth)
    {
        _store?.Invalidate();
        if (string.IsNullOrWhiteSpace(voiceId) || residentSlotSynth is null)
            return;

        if (residentSlotSynth is ResilientSynthesizer resilient)
            resilient.DropStyle(voiceId);
        else if ((residentSlotSynth as IExecutionDecisionSource)?.InnerSynthesizer is SupertonicSynthesizer innerSt)
            innerSt.DropStyle(voiceId);
        else if (residentSlotSynth is SupertonicSynthesizer directSt)
            directSt.DropStyle(voiceId);
    }

    public ExecutionDecision? ResolveExecution(string? precision) =>
        _resolveExecution?.Invoke(precision);

    public int ResolveInterOpThreads() => _resolveInterOp?.Invoke() ?? 0;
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
        Action<string>? log = null,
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
        Calibration = new PiperCalibrationManager(_store, _buildPiper, log ?? (_ => { }));
    }

    public PiperVoiceStore Store => _store;
    public PiperCalibrationManager Calibration { get; }
    public VoiceEngine Engine => VoiceEngine.Piper;
    public EngineDescriptor Descriptor => EngineCapabilities.Piper;
    public string Key => Descriptor.Key;
    public int UnqualifiedPriority => 10;
    public bool SharesSingleSlot => false;
    public bool IsInstalled => _store.Voices.Count > 0;

    public bool OwnsVoice(VoiceId voice) =>
        voice.Engine is VoiceEngine.Piper or VoiceEngine.Unspecified
        && _store.ModelPath(voice.Bare) is not null;

    public string SlotKey(VoiceId voice, string? precision) =>
        $"piper:{voice.Bare.ToLowerInvariant()}";

    public int EstimatedRamMb(VoiceId voice, string? precision) =>
        Descriptor.EstimatedRamMb(precision);

    public int KnownSampleRate(VoiceId voice) =>
        _store.Config(voice.Bare)?.SampleRate ?? 0;

    public string? ResolveRepresentativeVoice(string? preferredVoice = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredVoice))
        {
            string bare = VoiceId.Parse(preferredVoice).Bare;
            if (_store.ModelPath(bare) is not null) return bare;
        }
        return _store.Voices.FirstOrDefault();
    }

    public string? LanguageForVoice(string voiceId)
    {
        var pv = _store.Config(VoiceId.Parse(voiceId).Bare);
        if (pv is null) return Descriptor.SupportedLanguages.FirstOrDefault() ?? "en";
        if (!string.IsNullOrWhiteSpace(pv.LanguageCode)) return pv.LanguageCode;
        if (!string.IsNullOrWhiteSpace(pv.EspeakVoice)) return pv.EspeakVoice;
        return pv.IsPhonikud ? "he" : (Descriptor.SupportedLanguages.FirstOrDefault() ?? "en");
    }

    public SynthesisOptions? BuildSynthesisOptions(
        string bareVoice, string? language, float speedOrRate, int totalStep,
        float cfgScale, float silenceSeconds, string? precision)
    {
        var cfg = _store.Config(bareVoice);
        return cfg is null
            ? new PiperOptions(bareVoice, SilenceSeconds: silenceSeconds)
            : new PiperOptions(
                bareVoice,
                LengthScale: cfg.LengthScale,
                NoiseScale: cfg.NoiseScale,
                NoiseW: cfg.NoiseW,
                SilenceSeconds: silenceSeconds);
    }

    public IReadOnlyList<PreloadWarmupStep> BuildStartupWarmupSteps(WarmupContext context)
    {
        if (string.IsNullOrWhiteSpace(context.BareVoice)) return [];
        var pvCfg = _store.Config(context.BareVoice);
        if (pvCfg is null) return [];

        string lang = !string.IsNullOrWhiteSpace(pvCfg.LanguageCode)
            ? pvCfg.LanguageCode
            : (!string.IsNullOrWhiteSpace(pvCfg.EspeakVoice)
                ? pvCfg.EspeakVoice
                : (pvCfg.IsPhonikud ? "he" : (Descriptor.SupportedLanguages.FirstOrDefault() ?? "en")));
        return
        [
            new PreloadWarmupStep(
                VoiceSampleText.WarmupWordForLanguage(lang),
                new PiperOptions(
                    context.BareVoice,
                    LengthScale: pvCfg.LengthScale,
                    NoiseScale: pvCfg.NoiseScale,
                    NoiseW: pvCfg.NoiseW,
                    SilenceSeconds: 0f),
                GpuOnly: true),
        ];
    }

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

    public bool OnPostInstall(
        string voiceId,
        Action<string>? progress = null,
        Func<bool, IDisposable?>? pinExternal = null)
    {
        _store.Invalidate();
        return Calibration.StartCalibration(voiceId, progress, pinExternal);
    }

    public void OnBeforeRemove(string voiceId) =>
        Calibration.ForgetCalibration(voiceId);

    public void OnAfterRemove(string voiceId, ISynthesizer? residentSlotSynth) =>
        _store.Invalidate();

    public void OnSlotActivated(
        string? bareVoice,
        ISynthesizer synth,
        Func<bool, IDisposable?>? pinSlotAndExternal)
    {
        if (!string.IsNullOrWhiteSpace(bareVoice))
            Calibration.TryStartForSlot(bareVoice, synth, pinSlotAndExternal);
    }

    public void DrainBackgroundWork(TimeSpan timeout)
    {
        Calibration.DrainTimeout = timeout;
        Calibration.Dispose();
    }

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
/// Pluggable multi-engine synthesizer registry with lock-free ONNX session loading
/// outside <c>_gate</c>, RAM-budgeted LRU eviction, context-aware idle unloading,
/// and exact <see cref="EngineLease"/> pinning across all engines.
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
        public int SampleRate;
        public required int EstimatedRamMb { get; init; }
        public required bool OwnedByRegistry { get; init; }
        public required bool UsesExternalResource { get; set; }
        public required bool SharesSingleSlot { get; init; }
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

    private bool TryRetireStaleSlotLocked(LoadedSlot slot, string? wantedExecSig)
    {
        if (wantedExecSig is null) return false;
        string? curSig = slot.CurrentExecutionSignature;
        if (curSig is null || string.Equals(curSig, wantedExecSig, StringComparison.Ordinal))
            return false;
        if (_pins.ContainsKey(slot.Synth))
            return false;
        if (ReferenceEquals(_current, slot.Synth) && _sessionIdle() != SpeechStateProbe.Idle)
            return false;

        _slots.Remove(slot.SlotKey);
        if (ReferenceEquals(_current, slot.Synth))
            ClearCurrentLocked();
        if (slot.OwnedByRegistry)
            DisposeOffGate(slot.Synth, $"rebuilding {slot.SlotKey} for new execution policy");
        _log($"engine: rebuilding '{slot.SlotKey}' ({curSig} -> {wantedExecSig})");
        return true;
    }

    private readonly Func<SpeechStateProbe> _sessionIdle;
    private readonly Action<string> _log;
    private readonly Func<long> _nowMs;
    private readonly Func<int> _maxResidentModelMb;
    private readonly Func<int> _idleUnloadSeconds;
    private readonly Func<string, string?> _precisionForVoice;
    private readonly Func<VoiceEngine, string?, IReadOnlyList<PreloadWarmupStep>>? _resolveWarmupSteps;
    private readonly bool _evictPreviousSlotOnSelect;

    private readonly object _gate = new();
    private readonly BackgroundWorkTracker _backgroundWork = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<VoiceEngine, IEngineProvider> _providers = new();
    private readonly Dictionary<string, LoadedSlot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _slotLoadGates = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<ISynthesizer, int> _pins = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ISynthesizer> _retired = new(ReferenceEqualityComparer.Instance);

    private sealed class PinnedVoiceKeyComparer : IEqualityComparer<(VoiceEngine Engine, string Bare)>
    {
        public static readonly PinnedVoiceKeyComparer Instance = new();
        public bool Equals((VoiceEngine Engine, string Bare) x, (VoiceEngine Engine, string Bare) y) =>
            x.Engine == y.Engine && string.Equals(x.Bare, y.Bare, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((VoiceEngine Engine, string Bare) obj) =>
            HashCode.Combine(obj.Engine, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Bare));
    }

    private readonly Dictionary<(VoiceEngine Engine, string Bare), int> _pinnedVoices = new(PinnedVoiceKeyComparer.Instance);
    private readonly Dictionary<VoiceEngine, int> _pinnedEngineRenders = new();
    private readonly Dictionary<VoiceEngine, int> _pinnedExternals = new();
    private readonly HashSet<VoiceEngine> _retiredExternals = new();

    private readonly record struct ExternalUnloadRequest(
        IEngineProvider Provider,
        long Generation,
        bool FromIdleSweep);

    private ISynthesizer? _current;
    private VoiceEngine? _currentEngine;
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

    internal TimeSpan BackgroundDisposeDrainTimeout { get; set; } = BackgroundWorkTracker.DefaultDrainTimeout;

    public EngineRegistry(
        Func<SpeechStateProbe> sessionIdle,
        Action<string> log,
        Func<int>? maxResidentModelMb = null,
        Func<int>? idleUnloadSeconds = null,
        Func<string, string?>? precisionForVoice = null,
        Func<long>? nowMs = null,
        bool evictPreviousSlotOnSelect = false,
        bool startIdleTimer = true,
        Func<VoiceEngine, string?, IReadOnlyList<PreloadWarmupStep>>? resolveWarmupSteps = null,
        params IEngineProvider[] providers)
    {
        _sessionIdle = sessionIdle ?? throw new ArgumentNullException(nameof(sessionIdle));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _maxResidentModelMb = maxResidentModelMb ?? (() => DefaultMaxResidentModelMb);
        _idleUnloadSeconds = idleUnloadSeconds ?? (() => DefaultIdleUnloadSeconds);
        _precisionForVoice = precisionForVoice ?? (_ => null);
        _resolveWarmupSteps = resolveWarmupSteps;
        _evictPreviousSlotOnSelect = evictPreviousSlotOnSelect;
        _lastActivityMs = _nowMs();

        if (providers is not null)
        {
            foreach (var p in providers)
            {
                if (p is not null)
                    _providers[p.Engine] = p;
            }
        }

        if (startIdleTimer)
        {
            _idleTimer = new Timer(_ =>
            {
                try { SweepIdleNow(); }
                catch { /* background sweep must never throw unobserved */ }
            }, null, IdleSweepInterval, IdleSweepInterval);
        }
    }

    public void RegisterProvider(IEngineProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _providers[provider.Engine] = provider;
        }
    }

    public bool TryGetProvider(VoiceEngine engine, out IEngineProvider provider)
    {
        lock (_gate) return _providers.TryGetValue(engine, out provider!);
    }

    public bool SupportsBenchmark(VoiceEngine engine) =>
        TryGetProvider(engine, out var provider) && provider.SupportsBenchmark;

    public ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider)
    {
        var (engProvider, error) = ResolveProvider(voice);
        if (engProvider is null)
            throw new InvalidOperationException(error ?? $"No engine provider found for '{voice}'.");
        return engProvider.CreateForBenchmark(voice, precision, intraOpThreads, provider);
    }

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

    /// <summary>Notify registered <see cref="IEngineProvider"/> that a voice was installed (e.g. kicks off calibration).</summary>
    public bool NotifyVoiceInstalled(VoiceEngine engine, string voiceId, Action<string>? progress = null)
    {
        if (!TryGetProvider(engine, out var provider))
            return false;
        return provider.OnPostInstall(
            voiceId,
            progress,
            usesExternal => PinExternalDisposable(engine, usesExternal));
    }

    /// <summary>Notify registered <see cref="IEngineProvider"/> before removing a voice on disk.</summary>
    public void NotifyBeforeVoiceRemove(VoiceEngine engine, string bareVoice)
    {
        if (TryGetProvider(engine, out var provider))
            provider.OnBeforeRemove(bareVoice);
    }

    public string Engine
    {
        get { lock (_gate) return _currentEngine is { } eng ? EngineCapabilities.KeyFor(eng) : ""; }
    }

    public VoiceEngine? ActiveEngine
    {
        get { lock (_gate) return _currentEngine; }
    }

    public string? ActiveVoice
    {
        get { lock (_gate) return _currentEngine is null ? null : _currentVoiceBare; }
    }

    public int MaxResidentModelMb => Math.Max(0, _maxResidentModelMb());

    public int ResidentModelMb
    {
        get { lock (_gate) return ComputeResidentModelMbLocked(); }
    }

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

    public void NotifySpeechdActivity()
    {
        lock (_gate) BumpActivityLocked(isSpeechd: true);
    }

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
            VoiceEngine? ext = pinsExternal ? engineKind : null;
            long now = BumpActivityLocked(externalEngine: ext);
            if (slotKey is not null && _slots.TryGetValue(slotKey, out var slot))
                slot.LastUsedMs = now;
        }
    }

    private void ClearCurrentLocked()
    {
        _current = null;
        _currentEngine = null;
        _currentVoiceBare = null;
        _currentSlotKey = null;
        _currentSampleRate = 0;
    }

    public readonly record struct Selection(
        bool Changed, int SampleRate, string? Error, bool NeedsIdle = false);

    public static string StartupVoice(string? voiceOverride, HostConfig config) =>
        string.IsNullOrWhiteSpace(voiceOverride) ? config.ConfiguredVoice : voiceOverride.Trim();

    public Selection Select(string? requestedId) =>
        SelectCore(requestedId, pin: false, out _, deferRateProbe: false, shouldAbort: null);

    internal Selection Select(string? requestedId, Func<bool>? shouldAbort) =>
        SelectCore(requestedId, pin: false, out _, deferRateProbe: false, shouldAbort: shouldAbort);

    public Selection Select(string? requestedId, out EngineLease? lease) =>
        SelectCore(requestedId, pin: true, out lease, deferRateProbe: false, shouldAbort: null);

    internal Selection Select(string? requestedId, out EngineLease? lease, Func<bool>? shouldAbort) =>
        SelectCore(requestedId, pin: true, out lease, deferRateProbe: false, shouldAbort: shouldAbort);

    /// <summary>
    /// Startup selection: points at <paramref name="voiceId"/> without eagerly probing
    /// <see cref="ISynthesizer.SampleRate"/> on providers with <see cref="IEngineProvider.DeferSampleRateOnStartup"/>.
    /// </summary>
    public Selection SelectAtStartup(string? voiceId) => SelectAtStartup(voiceId, shouldAbort: null);

    internal Selection SelectAtStartup(string? voiceId, Func<bool>? shouldAbort)
    {
        if (shouldAbort?.Invoke() == true)
            return new Selection(false, 0, null, NeedsIdle: true);

        VoiceId? requested = VoiceId.TryParse(voiceId, out var parsed) ? parsed : null;
        IEngineProvider? provider = null;
        string? resolveError = null;
        VoiceId effectiveId;
        bool anotherInstalled = false;

        if (requested is null)
        {
            lock (_gate)
                provider = SelectDefaultProviderLocked();
            if (provider is null)
                return new Selection(false, 0, "no engine provider is registered");
            effectiveId = new VoiceId(provider.Engine, provider.ResolveRepresentativeVoice() ?? "");
        }
        else
        {
            (provider, resolveError) = ResolveProvider(requested.Value);
            if (provider is not null && requested.Value.Engine == VoiceEngine.Unspecified && !provider.IsInstalled)
            {
                lock (_gate)
                {
                    anotherInstalled = _providers.Values.Any(
                        p => p.Engine != provider.Engine && p.IsInstalled);
                }
            }

            if (resolveError is not null || provider is null || anotherInstalled)
            {
                IEngineProvider? fallback;
                lock (_gate) fallback = SelectFallbackProviderLocked();
                if (fallback is not null && fallback.IsInstalled && (provider is null || fallback.Engine != provider.Engine))
                {
                    string? repVoice = fallback.ResolveRepresentativeVoice();
                    if (fallback.DeferSampleRateOnStartup)
                    {
                        _log($"engine: '{voiceId ?? "(default)"}' is not installed; {fallback.Key} instead, loaded on first use");
                        provider = fallback;
                        effectiveId = new VoiceId(fallback.Engine, repVoice ?? "");
                    }
                    else if (!string.IsNullOrWhiteSpace(repVoice))
                    {
                        string qualifiedFallback = VoiceId.For(fallback.Engine, repVoice).ToString();
                        _log($"engine: '{voiceId ?? "(default)"}' is not installed; selecting {qualifiedFallback} instead");
                        if (shouldAbort?.Invoke() == true)
                            return new Selection(false, 0, null, NeedsIdle: true);
                        return SelectCore(qualifiedFallback, pin: false, out _, deferRateProbe: false, shouldAbort: shouldAbort);
                    }
                    else
                    {
                        string msg = resolveError ?? $"voice '{voiceId}' is not installed.";
                        _log($"engine: {msg}");
                        return new Selection(false, 0, msg);
                    }
                }
                else if (resolveError is not null || provider is null)
                {
                    if (fallback is not null && fallback.DeferSampleRateOnStartup)
                    {
                        _log($"engine: '{voiceId}' is not installed; {fallback.Key} instead, loaded on first use");
                        provider = fallback;
                        effectiveId = new VoiceId(fallback.Engine, fallback.ResolveRepresentativeVoice() ?? "");
                    }
                    else
                    {
                        string msg = resolveError ?? $"voice '{voiceId}' is not installed.";
                        _log($"engine: {msg}");
                        return new Selection(false, 0, msg);
                    }
                }
                else
                {
                    effectiveId = requested.Value.Engine == VoiceEngine.Unspecified
                        ? new VoiceId(provider.Engine, requested.Value.Bare)
                        : requested.Value;
                }
            }
            else
            {
                effectiveId = requested.Value.Engine == VoiceEngine.Unspecified
                    ? new VoiceId(provider.Engine, requested.Value.Bare)
                    : requested.Value;
            }
        }

        if (shouldAbort?.Invoke() == true)
            return new Selection(false, 0, null, NeedsIdle: true);

        if (provider.DeferSampleRateOnStartup)
        {
            return BindDeferredStartupSlot(provider, effectiveId, voiceId, shouldAbort);
        }

        string? coreId = requested is null && !string.IsNullOrWhiteSpace(effectiveId.Bare)
            ? effectiveId.ToString()
            : voiceId;
        return SelectCore(coreId, pin: false, out _, deferRateProbe: false, shouldAbort: shouldAbort);
    }

    private Selection BindDeferredStartupSlot(
        IEngineProvider provider, VoiceId effectiveId, string? displayId, Func<bool>? shouldAbort = null)
    {
        string? precision = string.IsNullOrWhiteSpace(effectiveId.Bare) ? null : _precisionForVoice(effectiveId.ToString());
        string slotKey = provider.SlotKey(effectiveId, precision);

        var loadGate = _slotLoadGates.GetOrAdd(slotKey, static _ => new SemaphoreSlim(1, 1));
        loadGate.Wait();
        try
        {
            if (shouldAbort?.Invoke() == true)
                return new Selection(false, 0, null, NeedsIdle: true);

            lock (_gate)
            {
                if (_disposed)
                    return new Selection(false, 0, "the engine registry has been shut down");
                if (shouldAbort?.Invoke() == true)
                    return new Selection(false, 0, null, NeedsIdle: true);
                if (_slots.TryGetValue(slotKey, out var existing))
                {
                    _current = existing.Synth;
                    _currentEngine = existing.Engine;
                    _currentVoiceBare = effectiveId.Bare;
                    _currentSlotKey = existing.SlotKey;
                    _currentSampleRate = existing.SampleRate;
                    _log($"engine: {provider.Key} for '{displayId ?? "(default)"}', loaded on first use");
                    return new Selection(false, existing.SampleRate, null);
                }
            }

            ISynthesizer built = provider.Create(effectiveId, precision);
            bool ownsBuilt = provider.OwnsInstances;
            bool committed = false;
            bool aborted = false;
            try
            {
                if (shouldAbort?.Invoke() == true)
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeOutsideGate(built, $"preempted startup {slotKey}");
                    }
                    return new Selection(false, 0, null, NeedsIdle: true);
                }

                var slot = new LoadedSlot
                {
                    SlotKey = slotKey,
                    Engine = provider.Engine,
                    BareVoice = string.IsNullOrWhiteSpace(effectiveId.Bare)
                        ? provider.ResolveRepresentativeVoice()
                        : effectiveId.Bare,
                    Synth = built,
                    SampleRate = 0,
                    EstimatedRamMb = provider.EstimatedRamMb(effectiveId, precision),
                    OwnedByRegistry = provider.OwnsInstances,
                    UsesExternalResource = provider.UsesExternalResource(effectiveId),
                    SharesSingleSlot = provider.SharesSingleSlot,
                    Precision = provider.Descriptor.ResolvePrecision(precision),
                    InitialExecutionSignature = built is IExecutionDecisionSource srcExec
                        ? FormatExecutionSignature(srcExec.CurrentDecision, srcExec.InterOpThreads)
                        : ComputeExecutionSignature(provider, precision),
                    LastUsedMs = _nowMs(),
                };

                lock (_gate)
                {
                    if (_disposed)
                        return new Selection(false, 0, "the engine registry has been shut down");
                    if (shouldAbort?.Invoke() == true)
                    {
                        aborted = true;
                    }
                    else if (!_slots.ContainsKey(slotKey))
                    {
                        _slots[slotKey] = slot;
                        ownsBuilt = false;
                        committed = true;
                        _current = slot.Synth;
                        _currentEngine = slot.Engine;
                        _currentVoiceBare = slot.BareVoice;
                        _currentSlotKey = slot.SlotKey;
                        _currentSampleRate = 0;
                    }
                }
                if (aborted)
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeOutsideGate(built, $"preempted startup {slotKey}");
                    }
                    return new Selection(false, 0, null, NeedsIdle: true);
                }
                if (!committed && ownsBuilt)
                {
                    ownsBuilt = false;
                    DisposeOutsideGate(built, $"duplicate startup {slotKey}");
                }

                _log($"engine: {provider.Key} for '{displayId ?? "(default)"}', loaded on first use");
                return new Selection(false, 0, null);
            }
            catch
            {
                if (ownsBuilt)
                    try { built.Dispose(); } catch { }
                throw;
            }
        }
        finally
        {
            loadGate.Release();
        }
    }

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
            {
                return _providers.Count > 0
                    ? null
                    : "no engine provider is registered.";
            }
        }

        var (provider, error) = ResolveProvider(requested.Value);
        if (error is not null) return error;
        return provider is null ? $"voice '{requestedId}' is not installed." : null;
    }

    public EngineLease? PinVoice(string requestedId) => PinVoice(requestedId, out _);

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
            return GetOrLoadSlotAndPin(provider, parsed, precision, pinVoice: true);
        }
        catch (Exception ex)
        {
            string why = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
            error = $"the voice '{requestedId}' could not be loaded — {why}";
            return null;
        }
    }

    private IEngineProvider? SelectDefaultProviderLocked()
    {
        if (_providers.Count == 0) return null;
        return _providers.Values
            .OrderBy(p => p.IsInstalled ? 0 : 1)
            .ThenBy(p => p.UnqualifiedPriority)
            .FirstOrDefault();
    }

    private IEngineProvider? SelectFallbackProviderLocked()
    {
        if (_providers.Count == 0) return null;
        return _providers.Values
            .Where(static p => p.IsInstalled)
            .OrderBy(static p => p.OwnsFallbackUnqualified ? 0 : 1)
            .ThenBy(static p => p.UnqualifiedPriority)
            .FirstOrDefault()
            ?? _providers.Values.FirstOrDefault(static p => p.OwnsFallbackUnqualified)
            ?? SelectDefaultProviderLocked();
    }

    private (IEngineProvider? Provider, string? Error) ResolveProvider(VoiceId voice)
    {
        lock (_gate)
        {
            if (voice.Engine != VoiceEngine.Unspecified)
            {
                if (!_providers.TryGetValue(voice.Engine, out var explicitProvider))
                {
                    string display = EngineCapabilities.ForOrNull(voice.Engine)?.DisplayName ?? voice.Engine.ToString();
                    return (null, $"{display} engine is not available.");
                }

                if (!explicitProvider.OwnsVoice(voice))
                    return (null, $"{explicitProvider.Descriptor.DisplayName} voice '{voice.Bare}' is not installed.");

                return (explicitProvider, null);
            }

            foreach (var p in _providers.Values.OrderBy(static x => x.UnqualifiedPriority))
            {
                if (!p.OwnsFallbackUnqualified && p.OwnsVoice(voice))
                    return (p, null);
            }

            foreach (var p in _providers.Values.OrderBy(static x => x.UnqualifiedPriority))
            {
                if (p.OwnsFallbackUnqualified && p.OwnsVoice(voice))
                    return (p, null);
            }

            bool anyNonFallbackInstalled = _providers.Values.Any(static x => !x.OwnsFallbackUnqualified && x.IsInstalled);
            if (!anyNonFallbackInstalled)
            {
                var fallbackOwner = _providers.Values
                    .Where(static x => x.OwnsFallbackUnqualified)
                    .OrderBy(static x => x.UnqualifiedPriority)
                    .FirstOrDefault();
                if (fallbackOwner is not null)
                    return (fallbackOwner, null);
            }

            return (null, $"voice '{voice.Bare}' is not installed.");
        }
    }

    private Selection SelectCore(
        string? requestedId,
        bool pin,
        out EngineLease? lease,
        bool deferRateProbe,
        Func<bool>? shouldAbort = null)
    {
        lease = null;
        if (shouldAbort?.Invoke() == true)
            return new Selection(false, 0, null, NeedsIdle: true);

        VoiceId? requested = VoiceId.TryParse(requestedId, out var parsed) ? parsed : null;

        IEngineProvider? provider;
        string? resolveError;
        if (requested is null)
        {
            lock (_gate)
                provider = SelectFallbackProviderLocked();
            resolveError = provider is null ? "no engine provider is registered." : null;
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

        VoiceId effectiveId = requested is { } req
            ? (req.Engine == VoiceEngine.Unspecified ? new VoiceId(provider.Engine, req.Bare) : req)
            : new VoiceId(provider.Engine, provider.ResolveRepresentativeVoice() ?? "");
        string? precision = requestedId is null ? null : _precisionForVoice(requestedId);
        string targetSlotKey = provider.SlotKey(effectiveId, precision);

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
        LoadedSlot? warmNeedRate = null;
        LoadedSlot? postActivateSlot = null;
        Selection? fastResult = null;
        bool fastBusy = false;
        bool fastAborted = false;
        try
        {
            bool? dynamicUsesExternal = hasWarm ? provider.UsesExternalResource(effectiveId) : null;
            string? wantedExecSig = hasWarm ? ComputeExecutionSignature(provider, precision) : null;
            lock (_gate)
            {
                if (_disposed)
                    return new Selection(false, 0, "the engine registry has been shut down");
                if (shouldAbort?.Invoke() == true)
                {
                    fastAborted = true;
                }
                else if (_slots.TryGetValue(targetSlotKey, out var warm)
                    && !TryRetireStaleSlotLocked(warm, wantedExecSig))
                {
                    if (!deferRateProbe && Volatile.Read(ref warm.SampleRate) <= 0)
                    {
                        if (_sessionIdle() != SpeechStateProbe.Idle && !ReferenceEquals(_current, warm.Synth))
                        {
                            fastBusy = true;
                            busyCurrent = _current;
                            busyCachedRate = _currentSampleRate;
                        }
                        else
                        {
                            warmNeedRate = warm;
                            _pins[warm.Synth] = _pins.GetValueOrDefault(warm.Synth) + 1;
                        }
                    }
                    else
                    {
                        bool warmOwns = false;
                        fastResult = ActivateSlotLocked(
                            warm, provider, effectiveId, pin, out lease,
                            out busyCurrent, out busyCachedRate, out externalsToUnload,
                            out postActivateSlot, ref warmOwns,
                            usesExternalOverride: dynamicUsesExternal);
                        fastBusy = busyCurrent is not null || fastResult.Value.NeedsIdle;
                        extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                    }
                }
                else if (_sessionIdle() != SpeechStateProbe.Idle)
                {
                    fastBusy = true;
                    busyCurrent = _current;
                    busyCachedRate = _currentSampleRate;
                }
            }

            if (fastAborted)
                return new Selection(false, 0, null, NeedsIdle: true);

            if (warmNeedRate is not null)
            {
                try
                {
                    int probedRate = warmNeedRate.Synth.SampleRate;
                    bool alreadyCurrentWarm;
                    bool ownsUnused = false;
                    lock (_gate)
                    {
                        if (_disposed)
                            return new Selection(false, 0, "the engine registry has been shut down");
                        Volatile.Write(ref warmNeedRate.SampleRate, probedRate);
                        if (ReferenceEquals(_current, warmNeedRate.Synth))
                            _currentSampleRate = probedRate;

                        if (shouldAbort?.Invoke() == true)
                        {
                            fastAborted = true;
                        }
                        else
                        {
                            alreadyCurrentWarm = string.Equals(_currentSlotKey, warmNeedRate.SlotKey, StringComparison.OrdinalIgnoreCase)
                                                 && ReferenceEquals(_current, warmNeedRate.Synth);
                            fastResult = ActivateSlotLocked(
                                warmNeedRate, provider, effectiveId, pin, out lease,
                                out busyCurrent, out busyCachedRate, out externalsToUnload,
                                out postActivateSlot, ref ownsUnused,
                                usesExternalOverride: dynamicUsesExternal);
                            fastBusy = busyCurrent is not null || fastResult.Value.NeedsIdle;
                            if (alreadyCurrentWarm && !fastResult.Value.NeedsIdle && fastResult.Value.Error is null)
                                fastResult = new Selection(false, probedRate, null);
                            extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                        }
                    }
                }
                finally
                {
                    Release(warmNeedRate.Synth, voice: null);
                }
            }

            if (fastAborted)
            {
                extScope?.Dispose();
                extScope = null;
                return new Selection(false, 0, null, NeedsIdle: true);
            }

            if (fastBusy)
            {
                extScope?.Dispose();
                extScope = null;
                return NeedsIdleSelection(busyCurrent, busyCachedRate, requestedId);
            }
            if (fastResult is { } done)
            {
                UnloadExternals(externalsToUnload, extScope, targetSlotKey);
                extScope = null;
                if (postActivateSlot is not null)
                    RunPostSlotActivated(provider, postActivateSlot);
                return done;
            }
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

        if (shouldAbort?.Invoke() == true)
            return new Selection(false, 0, null, NeedsIdle: true);

        // Step 2: cold load OUTSIDE _gate (per-slot SemaphoreSlim deduplicated).
        var loadGate = _slotLoadGates.GetOrAdd(targetSlotKey, static _ => new SemaphoreSlim(1, 1));
        loadGate.Wait();
        IDisposable? coldLoadScope = null;
        try
        {
            if (shouldAbort?.Invoke() == true)
                return new Selection(false, 0, null, NeedsIdle: true);

            busyCurrent = null;
            busyCachedRate = 0;
            externalsToUnload = null;
            extScope = null;
            postActivateSlot = null;
            Selection? racedResult = null;
            LoadedSlot? racedNeedRate = null;
            long genBeforeLoad;
            bool hasRacedWarm;
            lock (_gate)
            {
                if (_disposed)
                    return new Selection(false, 0, "the engine registry has been shut down");
                hasRacedWarm = _slots.ContainsKey(targetSlotKey);
            }
            bool racedBusy = false;
            bool racedAborted = false;
            try
            {
                bool? racedUsesExternal = hasRacedWarm ? provider.UsesExternalResource(effectiveId) : null;
                string? racedExecSig = hasRacedWarm ? ComputeExecutionSignature(provider, precision) : null;
                lock (_gate)
                {
                    if (_disposed)
                        return new Selection(false, 0, "the engine registry has been shut down");

                    genBeforeLoad = Volatile.Read(ref _storeMutationGeneration);

                    if (shouldAbort?.Invoke() == true)
                    {
                        racedAborted = true;
                    }
                    else if (_slots.TryGetValue(targetSlotKey, out var raced)
                        && !TryRetireStaleSlotLocked(raced, racedExecSig))
                    {
                        if (!deferRateProbe && Volatile.Read(ref raced.SampleRate) <= 0)
                        {
                            racedNeedRate = raced;
                            _pins[raced.Synth] = _pins.GetValueOrDefault(raced.Synth) + 1;
                        }
                        else
                        {
                            bool racedOwns = false;
                            racedResult = ActivateSlotLocked(
                                raced, provider, effectiveId, pin, out lease,
                                out busyCurrent, out busyCachedRate, out externalsToUnload,
                                out postActivateSlot, ref racedOwns,
                                usesExternalOverride: racedUsesExternal);
                            racedBusy = busyCurrent is not null || racedResult.Value.NeedsIdle;
                            extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                        }
                    }
                    else if (_sessionIdle() != SpeechStateProbe.Idle)
                    {
                        racedBusy = true;
                        busyCurrent = _current;
                        busyCachedRate = _currentSampleRate;
                    }
                    else
                    {
                        coldLoadScope = _backgroundWork.EnterScope();
                    }
                }

                if (racedAborted)
                    return new Selection(false, 0, null, NeedsIdle: true);

                if (racedNeedRate is not null)
                {
                    try
                    {
                        int rate = racedNeedRate.Synth.SampleRate;
                        bool dummyOwns = false;
                        lock (_gate)
                        {
                            if (_disposed)
                                return new Selection(false, 0, "the engine registry has been shut down");
                            Volatile.Write(ref racedNeedRate.SampleRate, rate);
                            if (shouldAbort?.Invoke() == true)
                            {
                                racedAborted = true;
                            }
                            else
                            {
                                racedResult = ActivateSlotLocked(
                                    racedNeedRate, provider, effectiveId, pin, out lease,
                                    out busyCurrent, out busyCachedRate, out externalsToUnload,
                                    out postActivateSlot, ref dummyOwns,
                                    usesExternalOverride: racedUsesExternal);
                                racedBusy = busyCurrent is not null || racedResult.Value.NeedsIdle;
                                extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                            }
                        }
                    }
                    finally
                    {
                        Release(racedNeedRate.Synth, voice: null);
                    }
                }

                if (racedAborted)
                {
                    extScope?.Dispose();
                    extScope = null;
                    return new Selection(false, 0, null, NeedsIdle: true);
                }

                if (racedBusy)
                {
                    extScope?.Dispose();
                    extScope = null;
                    return NeedsIdleSelection(busyCurrent, busyCachedRate, requestedId);
                }
                if (racedResult is { } racedDone)
                {
                    UnloadExternals(externalsToUnload, extScope, targetSlotKey);
                    extScope = null;
                    if (postActivateSlot is not null)
                        RunPostSlotActivated(provider, postActivateSlot);
                    return racedDone;
                }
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

            ISynthesizer built;
            try
            {
                built = provider.Create(effectiveId, precision);
            }
            catch (Exception ex)
            {
                string why = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
                _log($"engine: could not load the {provider.Descriptor.DisplayName} voice '{effectiveId.Bare}' ({why})");
                return new Selection(false, 0,
                    $"the voice '{effectiveId.Bare}' could not be loaded — {why}");
            }

            bool ownsBuilt = provider.OwnsInstances;
            try
            {
                if (shouldAbort?.Invoke() == true)
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeOutsideGate(built, $"preempted {targetSlotKey}");
                    }
                    return new Selection(false, 0, null, NeedsIdle: true);
                }

                if (Volatile.Read(ref _storeMutationGeneration) != genBeforeLoad && !provider.OwnsVoice(effectiveId))
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeOutsideGate(built, $"removed {targetSlotKey}");
                    }
                    return new Selection(false, 0,
                        $"{provider.Descriptor.DisplayName} voice '{effectiveId.Bare}' is not installed.");
                }

                int builtRate = built.SampleRate;
                bool usesExternal = provider.UsesExternalResource(effectiveId);
                string? builtExecSig = built is IExecutionDecisionSource srcExec
                    ? FormatExecutionSignature(srcExec.CurrentDecision, srcExec.InterOpThreads)
                    : ComputeExecutionSignature(provider, precision);
                var slot = new LoadedSlot
                {
                    SlotKey = targetSlotKey,
                    Engine = provider.Engine,
                    BareVoice = string.IsNullOrWhiteSpace(effectiveId.Bare) ? null : effectiveId.Bare,
                    Synth = built,
                    SampleRate = builtRate,
                    EstimatedRamMb = provider.EstimatedRamMb(effectiveId, precision),
                    OwnedByRegistry = provider.OwnsInstances,
                    UsesExternalResource = usesExternal,
                    SharesSingleSlot = provider.SharesSingleSlot,
                    Precision = provider.Descriptor.ResolvePrecision(precision),
                    InitialExecutionSignature = builtExecSig,
                    LastUsedMs = _nowMs(),
                };

                busyCurrent = null;
                busyCachedRate = 0;
                externalsToUnload = null;
                postActivateSlot = null;
                bool disposedDuringLoad = false;
                bool abortedBeforeCommit = false;
                bool exhaustedRetries = false;
                Selection committed = default;

                for (int attempt = 0; attempt < MaxCommitStoreRetries; attempt++)
                {
                    if (shouldAbort?.Invoke() == true)
                    {
                        abortedBeforeCommit = true;
                        break;
                    }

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
                                $"{provider.Descriptor.DisplayName} voice '{effectiveId.Bare}' is not installed.");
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
                        else if (shouldAbort?.Invoke() == true)
                        {
                            abortedBeforeCommit = true;
                        }
                        else if (Volatile.Read(ref _storeMutationGeneration) != genBeforeLoad)
                        {
                            mutatedBeforeCommit = true;
                        }
                        else if (_slots.TryGetValue(targetSlotKey, out var racedInCommit))
                        {
                            committed = ActivateSlotLocked(
                                racedInCommit, provider, effectiveId, pin, out lease,
                                out busyCurrent, out busyCachedRate, out externalsToUnload,
                                out postActivateSlot, ref ownsBuilt);
                        }
                        else
                        {
                            committed = ActivateSlotLocked(
                                slot, provider, effectiveId, pin, out lease,
                                out busyCurrent, out busyCachedRate, out externalsToUnload,
                                out postActivateSlot, ref ownsBuilt, insertOnCommit: true);
                        }
                    }

                    if (!mutatedBeforeCommit)
                        break;
                    if (attempt + 1 == MaxCommitStoreRetries)
                        exhaustedRetries = true;
                }

                if (abortedBeforeCommit)
                {
                    if (ownsBuilt)
                    {
                        ownsBuilt = false;
                        DisposeOutsideGate(built, $"preempted {slot.SlotKey}");
                    }
                    return new Selection(false, 0, null, NeedsIdle: true);
                }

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
                        $"The voice store kept changing while loading '{effectiveId.Bare}'; please retry.");
                }

                if (ownsBuilt)
                {
                    ownsBuilt = false;
                    DisposeOutsideGate(built, $"unused {slot.SlotKey}");
                }

                if (busyCurrent is not null || committed.NeedsIdle)
                    return NeedsIdleSelection(busyCurrent, busyCachedRate, requestedId);

                UnloadExternals(externalsToUnload, protectedSlotKey: slot.SlotKey);
                if (postActivateSlot is not null)
                    RunPostSlotActivated(provider, postActivateSlot);
                return committed;
            }
            catch (Exception ex)
            {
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

    private void RunPostSlotActivated(IEngineProvider provider, LoadedSlot slot)
    {
        provider.OnSlotActivated(
            slot.BareVoice,
            slot.Synth,
            usesExternal => PinSlotAndExternalDisposable(slot.Synth, slot.Engine, usesExternal));
    }

    private IDisposable? PinSlotAndExternalDisposable(ISynthesizer synth, VoiceEngine engine, bool usesExternal)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            _pins[synth] = _pins.GetValueOrDefault(synth) + 1;
            if (usesExternal)
            {
                _pinnedExternals[engine] = _pinnedExternals.GetValueOrDefault(engine) + 1;
                _retiredExternals.Remove(engine);
                _externalUseGeneration[engine] = _externalUseGeneration.GetValueOrDefault(engine) + 1;
            }
        }
        return new ActionDisposable(() => Release(synth, voice: null, usesExternal ? engine : null, slotKey: null, touchActivity: false));
    }

    private IDisposable? PinExternalDisposable(VoiceEngine engine, bool usesExternal)
    {
        if (!usesExternal) return null;
        lock (_gate)
        {
            if (_disposed) return null;
            _pinnedExternals[engine] = _pinnedExternals.GetValueOrDefault(engine) + 1;
            _retiredExternals.Remove(engine);
            _externalUseGeneration[engine] = _externalUseGeneration.GetValueOrDefault(engine) + 1;
        }
        return new ActionDisposable(() => ReleaseExternalPin(engine));
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;
        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }

    private Selection ActivateSlotLocked(
        LoadedSlot slot,
        IEngineProvider provider,
        VoiceId effectiveId,
        bool pin,
        out EngineLease? lease,
        out ISynthesizer? busyCurrent,
        out int busyCachedRate,
        out List<ExternalUnloadRequest>? externalsToUnload,
        out LoadedSlot? activatedSlot,
        ref bool ownsBuilt,
        bool insertOnCommit = false,
        bool? usesExternalOverride = null)
    {
        lease = null;
        busyCurrent = null;
        busyCachedRate = 0;
        externalsToUnload = null;
        activatedSlot = null;

        if (usesExternalOverride is { } refreshedExt)
            slot.UsesExternalResource = refreshedExt;

        bool alreadyCurrent = string.Equals(_currentSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase)
                              && ReferenceEquals(_current, slot.Synth);
        if (alreadyCurrent)
        {
            if (_sessionIdle() == SpeechStateProbe.Idle && !string.IsNullOrWhiteSpace(effectiveId.Bare))
                _currentVoiceBare = effectiveId.Bare;
            slot.LastUsedMs = BumpActivityLocked(externalEngine: slot.UsesExternalResource ? slot.Engine : null);
            if (slot.UsesExternalResource)
                _retiredExternals.Remove(slot.Engine);
            int curRate = Volatile.Read(ref slot.SampleRate);
            if (pin) lease = PinSpecificLocked(slot.Synth, slot.Engine, effectiveId.Bare, curRate, slot.SlotKey, slot.UsesExternalResource);
            EnforceRamBudgetLocked(protectedSlotKey: slot.SlotKey, out externalsToUnload);
            return new Selection(false, curRate, null);
        }

        if (_sessionIdle() != SpeechStateProbe.Idle)
        {
            busyCurrent = _current;
            busyCachedRate = _currentSampleRate;
            return new Selection(false, busyCachedRate, null, NeedsIdle: true);
        }

        _retired.Remove(slot.Synth);
        if (insertOnCommit)
        {
            _slots[slot.SlotKey] = slot;
            ownsBuilt = false;
        }

        string prevEngineKey = _currentEngine is { } prevEng ? EngineCapabilities.KeyFor(prevEng) : "(none)";
        string? prevSlotKey = _currentSlotKey;
        bool changed = !string.Equals(prevSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase);
        int rate = Volatile.Read(ref slot.SampleRate);

        _current = slot.Synth;
        _currentEngine = slot.Engine;
        _currentVoiceBare = string.IsNullOrWhiteSpace(effectiveId.Bare) ? slot.BareVoice : effectiveId.Bare;
        _currentSlotKey = slot.SlotKey;
        _currentSampleRate = rate;
        slot.LastUsedMs = BumpActivityLocked(externalEngine: slot.UsesExternalResource ? slot.Engine : null);

        if (slot.UsesExternalResource)
            _retiredExternals.Remove(slot.Engine);

        if (_evictPreviousSlotOnSelect && prevSlotKey is not null
            && !string.Equals(prevSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase)
            && _slots.TryGetValue(prevSlotKey, out var prevSlot)
            && !prevSlot.SharesSingleSlot
            && _slots.Remove(prevSlotKey, out var evicted))
        {
            if (evicted.OwnedByRegistry)
                DisposeOffGate(evicted.Synth, $"the previous {evicted.SlotKey} voice");
            if (evicted.UsesExternalResource
                && _providers.TryGetValue(evicted.Engine, out var evictedProv)
                && evictedProv.IsExternalResident()
                && !IsExternalResourceInUseLocked(evicted.Engine, protectedSlotKey: slot.SlotKey))
            {
                externalsToUnload ??= new List<ExternalUnloadRequest>(1);
                externalsToUnload.Add(CreateEvictionUnloadRequestLocked(evictedProv));
            }
        }

        EnforceRamBudgetLocked(protectedSlotKey: slot.SlotKey, out var budgetExternals);
        MergeExternalUnloads(ref externalsToUnload, budgetExternals);

        if (pin)
            lease = PinSpecificLocked(slot.Synth, slot.Engine, effectiveId.Bare, rate, slot.SlotKey, slot.UsesExternalResource);

        _log($"engine: {prevEngineKey} -> {provider.Key} '{effectiveId.Bare}', {rate} Hz");
        activatedSlot = slot;
        return new Selection(changed, rate, null);
    }

    private Selection NeedsIdleSelection(ISynthesizer? current, int cachedRate, string? requestedId)
    {
        if (cachedRate > 0)
            return new Selection(false, cachedRate, null, NeedsIdle: true);
        if (current is null)
            return new Selection(false, 0, null, NeedsIdle: true);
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

    private EngineLease GetOrLoadSlotAndPin(
        IEngineProvider provider, VoiceId voice, string? precision, bool pinVoice)
    {
        string slotKey = provider.SlotKey(voice, precision);
        bool hasWarm;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            hasWarm = _slots.ContainsKey(slotKey);
        }

        List<ExternalUnloadRequest>? externalsToUnload = null;
        IDisposable? extScope = null;
        EngineLease? lease = null;
        LoadedSlot? warmNeedRate = null;
        LoadedSlot? warmActivated = null;
        try
        {
            bool? dynamicUsesExternal = hasWarm ? provider.UsesExternalResource(voice) : null;
            string? wantedExecSig = hasWarm ? ComputeExecutionSignature(provider, precision) : null;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_slots.TryGetValue(slotKey, out var warm)
                    && !TryRetireStaleSlotLocked(warm, wantedExecSig))
                {
                    if (Volatile.Read(ref warm.SampleRate) <= 0)
                    {
                        warmNeedRate = warm;
                        _pins[warm.Synth] = _pins.GetValueOrDefault(warm.Synth) + 1;
                    }
                    else
                    {
                        lease = CommitWarmLeaseLocked(warm, voice, pinVoice, dynamicUsesExternal, out externalsToUnload);
                        extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                        warmActivated = warm;
                    }
                }
            }

            if (warmNeedRate is not null)
            {
                try
                {
                    int rate = warmNeedRate.Synth.SampleRate;
                    lock (_gate)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        Volatile.Write(ref warmNeedRate.SampleRate, rate);
                        if (ReferenceEquals(_current, warmNeedRate.Synth))
                            _currentSampleRate = rate;
                        lease = CommitWarmLeaseLocked(warmNeedRate, voice, pinVoice, dynamicUsesExternal, out externalsToUnload);
                        extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                        warmActivated = warmNeedRate;
                    }
                }
                finally
                {
                    Release(warmNeedRate.Synth, voice: null);
                }
            }

            if (lease is not null)
            {
                UnloadExternals(externalsToUnload, extScope, slotKey);
                extScope = null;
                if (warmActivated is not null)
                    RunPostSlotActivated(provider, warmActivated);
                return lease;
            }
        }
        catch
        {
            extScope?.Dispose();
            if (lease is not null)
            {
                try { lease.Dispose(); } catch { }
            }
            throw;
        }

        var loadGate = _slotLoadGates.GetOrAdd(slotKey, static _ => new SemaphoreSlim(1, 1));
        loadGate.Wait();
        IDisposable? coldLoadScope = null;
        try
        {
            externalsToUnload = null;
            extScope = null;
            lease = null;
            LoadedSlot? racedNeedRate = null;
            LoadedSlot? racedActivated = null;
            long genBeforeLoad;
            bool hasRacedWarm;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                hasRacedWarm = _slots.ContainsKey(slotKey);
            }
            try
            {
                bool? racedUsesExternal = hasRacedWarm ? provider.UsesExternalResource(voice) : null;
                string? racedExecSig = hasRacedWarm ? ComputeExecutionSignature(provider, precision) : null;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    genBeforeLoad = Volatile.Read(ref _storeMutationGeneration);
                    if (_slots.TryGetValue(slotKey, out var raced)
                        && !TryRetireStaleSlotLocked(raced, racedExecSig))
                    {
                        if (Volatile.Read(ref raced.SampleRate) <= 0)
                        {
                            racedNeedRate = raced;
                            _pins[raced.Synth] = _pins.GetValueOrDefault(raced.Synth) + 1;
                        }
                        else
                        {
                            lease = CommitWarmLeaseLocked(raced, voice, pinVoice, racedUsesExternal, out externalsToUnload);
                            extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                            racedActivated = raced;
                        }
                    }
                    else
                    {
                        coldLoadScope = _backgroundWork.EnterScope();
                    }
                }

                if (racedNeedRate is not null)
                {
                    try
                    {
                        int rate = racedNeedRate.Synth.SampleRate;
                        lock (_gate)
                        {
                            ObjectDisposedException.ThrowIf(_disposed, this);
                            Volatile.Write(ref racedNeedRate.SampleRate, rate);
                            if (ReferenceEquals(_current, racedNeedRate.Synth))
                                _currentSampleRate = rate;
                            lease = CommitWarmLeaseLocked(racedNeedRate, voice, pinVoice, racedUsesExternal, out externalsToUnload);
                            extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
                            racedActivated = racedNeedRate;
                        }
                    }
                    finally
                    {
                        Release(racedNeedRate.Synth, voice: null);
                    }
                }

                if (lease is not null)
                {
                    UnloadExternals(externalsToUnload, extScope, slotKey);
                    extScope = null;
                    if (racedActivated is not null)
                        RunPostSlotActivated(provider, racedActivated);
                    return lease;
                }
            }
            catch
            {
                extScope?.Dispose();
                if (lease is not null)
                {
                    try { lease.Dispose(); } catch { }
                }
                throw;
            }

            ISynthesizer built = provider.Create(voice, precision);
            bool ownsBuilt = provider.OwnsInstances;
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
                        $"{provider.Descriptor.DisplayName} voice '{voice.Bare}' is not installed.");
                }

                int rate = built.SampleRate;
                bool usesExternal = provider.UsesExternalResource(voice);
                string? builtExecSig = built is IExecutionDecisionSource srcExec
                    ? FormatExecutionSignature(srcExec.CurrentDecision, srcExec.InterOpThreads)
                    : ComputeExecutionSignature(provider, precision);
                var slot = new LoadedSlot
                {
                    SlotKey = slotKey,
                    Engine = provider.Engine,
                    BareVoice = string.IsNullOrWhiteSpace(voice.Bare) ? null : voice.Bare,
                    Synth = built,
                    SampleRate = rate,
                    EstimatedRamMb = provider.EstimatedRamMb(voice, precision),
                    OwnedByRegistry = provider.OwnsInstances,
                    UsesExternalResource = usesExternal,
                    SharesSingleSlot = provider.SharesSingleSlot,
                    Precision = provider.Descriptor.ResolvePrecision(precision),
                    InitialExecutionSignature = builtExecSig,
                    LastUsedMs = _nowMs(),
                };

                bool disposedDuringLoad = false;
                bool exhaustedRetries = false;
                externalsToUnload = null;
                LoadedSlot? committedSlot = null;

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
                                $"{provider.Descriptor.DisplayName} voice '{voice.Bare}' is not installed.");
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
                            committedSlot = slot;
                        }
                    }

                    if (!mutatedBeforeCommit)
                        break;
                    if (attempt + 1 == MaxCommitStoreRetries)
                        exhaustedRetries = true;
                }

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

                UnloadExternals(externalsToUnload, protectedSlotKey: slotKey);
                if (committedSlot is not null)
                    RunPostSlotActivated(provider, committedSlot);
                return lease!;
            }
            catch
            {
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

    private EngineLease CommitWarmLeaseLocked(
        LoadedSlot warm,
        VoiceId voice,
        bool pinVoice,
        bool? dynamicUsesExternal,
        out List<ExternalUnloadRequest>? externalsToUnload)
    {
        if (dynamicUsesExternal is { } refreshedExt)
            warm.UsesExternalResource = refreshedExt;
        if (warm.UsesExternalResource)
            _retiredExternals.Remove(warm.Engine);
        warm.LastUsedMs = BumpActivityLocked(externalEngine: warm.UsesExternalResource ? warm.Engine : null);
        var lease = PinSpecificLocked(
            warm.Synth,
            warm.Engine,
            pinVoice ? voice.Bare : null,
            Volatile.Read(ref warm.SampleRate),
            warm.SlotKey,
            warm.UsesExternalResource);
        EnforceRamBudgetLocked(protectedSlotKey: warm.SlotKey, out externalsToUnload);
        return lease;
    }

    // ------------------------------------------------- RAM budget & idle unload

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

    private bool IsExternalResourceInUseLocked(VoiceEngine engine, string? protectedSlotKey)
    {
        if (_pinnedExternals.GetValueOrDefault(engine) > 0)
            return true;
        return HasSlotUsingExternalLocked(engine, protectedSlotKey);
    }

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
                return !IsExternalResourceInUseLocked(req.Provider.Engine, protectedSlotKey: null);
            }

            if (_externalUseGeneration.GetValueOrDefault(req.Provider.Engine) != req.Generation)
                return false;
            return !IsExternalResourceInUseLocked(req.Provider.Engine, protectedSlotKey: null);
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

    private IDisposable? EnterExternalUnloadScopeLocked(List<ExternalUnloadRequest>? externals) =>
        externals is { Count: > 0 } ? _backgroundWork.EnterScope() : null;

    private void UnloadExternals(
        List<ExternalUnloadRequest>? externals,
        IDisposable? scope = null,
        string? protectedSlotKey = null)
    {
        HashSet<VoiceEngine>? failedExternals = null;
        try
        {
            if (externals is null) return;
            foreach (var req in externals)
            {
                if (!TryUnloadExternalGuarded(req) && req.Provider.IsExternalResident())
                {
                    failedExternals ??= new HashSet<VoiceEngine>();
                    failedExternals.Add(req.Provider.Engine);
                }
            }
        }
        finally
        {
            scope?.Dispose();
        }

        if (failedExternals is not null)
        {
            List<ExternalUnloadRequest>? retryExternals = null;
            IDisposable? retryScope = null;
            lock (_gate)
            {
                if (!_disposed)
                {
                    EnforceRamBudgetLocked(
                        protectedSlotKey: protectedSlotKey ?? _currentSlotKey,
                        out retryExternals,
                        skipExternals: failedExternals);
                    retryScope = EnterExternalUnloadScopeLocked(retryExternals);
                }
            }
            if (retryExternals is not null)
            {
                try
                {
                    foreach (var req in retryExternals)
                        TryUnloadExternalGuarded(req);
                }
                finally
                {
                    retryScope?.Dispose();
                }
            }
            else
            {
                retryScope?.Dispose();
            }
        }
    }

    private void EnforceRamBudgetLocked(
        string? protectedSlotKey,
        out List<ExternalUnloadRequest>? externalsToUnload,
        IReadOnlySet<VoiceEngine>? skipExternals = null)
    {
        externalsToUnload = null;
        int budget = Math.Max(0, _maxResidentModelMb());
        if (budget <= 0) return;

        int total = ComputeResidentModelMbLocked();
        if (protectedSlotKey is not null
            && _slots.TryGetValue(protectedSlotKey, out var protectedSlot)
            && protectedSlot.UsesExternalResource
            && _providers.TryGetValue(protectedSlot.Engine, out var protectedProv)
            && !protectedProv.IsExternalResident())
        {
            total += Math.Max(0, protectedProv.ExternalEstimatedRamMb);
        }
        if (total <= budget) return;

        bool busy = _sessionIdle() != SpeechStateProbe.Idle;
        var scheduledExternals = new HashSet<VoiceEngine>();

        while (total > budget)
        {
            // Reclaim any already-unused external resources before evicting another resident slot.
            bool reclaimedExternal = false;
            foreach (var p in _providers.Values)
            {
                if (total <= budget) break;
                if (skipExternals is not null && skipExternals.Contains(p.Engine)) continue;
                if (!p.IsExternalResident() || scheduledExternals.Contains(p.Engine)) continue;
                if (IsExternalResourceInUseLocked(p.Engine, protectedSlotKey)) continue;

                scheduledExternals.Add(p.Engine);
                externalsToUnload ??= new List<ExternalUnloadRequest>(2);
                externalsToUnload.Add(CreateEvictionUnloadRequestLocked(p));
                int extMb = Math.Max(0, p.ExternalResidentRamMb);
                total -= extMb;
                reclaimedExternal = true;
                _log($"engine: scheduling unload of '{p.ExternalResidentName}' (~{extMb} MB) to stay within {budget} MB budget");
            }
            if (total <= budget)
                break;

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
                    ClearCurrentLocked();
                DisposeOffGate(victim.Synth, $"LRU-evicted {victim.SlotKey}");
                total -= Math.Max(0, victim.EstimatedRamMb);
                _log($"engine: evicted '{victim.SlotKey}' (~{victim.EstimatedRamMb} MB) to stay within {budget} MB budget");

                if (victim.UsesExternalResource
                    && (skipExternals is null || !skipExternals.Contains(victim.Engine))
                    && _providers.TryGetValue(victim.Engine, out var victimProv)
                    && victimProv.IsExternalResident()
                    && !IsExternalResourceInUseLocked(victim.Engine, protectedSlotKey)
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

            if (!reclaimedExternal)
                break;
        }
    }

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
                    ClearCurrentLocked();
                DisposeOffGate(victim.Synth, $"idle {victim.SlotKey}");
                _log($"engine: unloaded idle '{victim.SlotKey}' after {idleSec} s");
                unloaded++;
            }

            long sweepGen = _anyActivityGeneration;
            foreach (var p in _providers.Values)
            {
                if (!p.IsExternalResident()) continue;
                if (IsExternalResourceInUseLocked(p.Engine, protectedSlotKey: null))
                    continue;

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
                    if (Volatile.Read(ref _disposed))
                        return;
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                    if (!Volatile.Read(ref _disposed))
                        TrimLinuxMallocArena();
                }
                catch { /* best-effort OS memory return */ }
            });
        }
    }

    /// <summary>
    /// Current process resident memory (RSS) in MiB. On Linux reads
    /// <c>/proc/self/statm</c> (<c>fields[1] * SystemPageSize / 1 MiB</c>) in O(1);
    /// falls back to <see cref="Process.WorkingSet64"/> on non-Linux or unreadable procfs.
    /// </summary>
    public static double ProcessResidentMb() => ProcessResidentMb(readStatmLine: null);

    internal static double ProcessResidentMb(Func<string?>? readStatmLine)
    {
        if (readStatmLine is not null || OperatingSystem.IsLinux())
        {
            try
            {
                string? line = readStatmLine is not null
                    ? readStatmLine()
                    : ReadProcSelfStatmLine();
                if (TryParseProcStatmResidentMb(line, Environment.SystemPageSize, out double mb))
                    return mb;
            }
            catch { /* fall back to WorkingSet64 */ }
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            return process.WorkingSet64 / (1024.0 * 1024.0);
        }
        catch
        {
            return 0;
        }
    }

    internal static bool TryParseProcStatmResidentMb(string? line, long pageSizeBytes, out double residentMb)
    {
        residentMb = 0;
        if (string.IsNullOrWhiteSpace(line) || pageSizeBytes <= 0)
            return false;

        string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 2 || !long.TryParse(fields[1], out long residentPages) || residentPages < 0)
            return false;

        residentMb = residentPages * (double)pageSizeBytes / (1024.0 * 1024.0);
        return true;
    }

    private static string? ReadProcSelfStatmLine()
    {
        using var reader = new StreamReader("/proc/self/statm");
        return reader.ReadLine();
    }

    internal static bool TryConfigureGlobalOrtThreadPoolIfOptedIn(
        int intraOpThreads,
        int interOpThreads = 1,
        bool allowSpinning = true,
        Action<string>? log = null)
    {
        string? raw = Environment.GetEnvironmentVariable("VST_ORT_GLOBAL_POOL");
        if (!string.Equals(raw?.Trim(), "1", StringComparison.Ordinal))
            return false;

        bool ok = OrtSessionFactory.TryInitializeGlobalThreadPool(
            intraOpThreads, Math.Max(1, interOpThreads), allowSpinning);
        log?.Invoke(ok
            ? $"ort: initialized global thread pool (intra={intraOpThreads}, inter={Math.Max(1, interOpThreads)})"
            : "ort: global thread pool opt-in requested (VST_ORT_GLOBAL_POOL=1), but OrtEnv was already created");
        return ok;
    }

    private static void TrimLinuxMallocArena()
    {
        if (!OperatingSystem.IsLinux()) return;
        try { _ = MallocTrim(0); } catch { /* non-glibc libc */ }
    }

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);

    public bool UnloadVoice(string voiceId, bool unloadSharedSlot = true)
    {
        if (!VoiceId.TryParse(voiceId, out var parsed)) return false;

        IEngineProvider? resolvedProvider = null;
        if (parsed.Engine == VoiceEngine.Unspecified)
            (resolvedProvider, _) = ResolveProvider(parsed);

        VoiceEngine targetEngine = parsed.Engine != VoiceEngine.Unspecified
            ? parsed.Engine
            : resolvedProvider?.Engine ?? VoiceEngine.Unspecified;

        if (targetEngine == VoiceEngine.Unspecified)
            return false;

        return UnloadVoiceCore(targetEngine, parsed.Bare, unloadSharedSlot);
    }

    private bool UnloadVoiceCore(VoiceEngine engine, string bare, bool unloadSharedSlot = true)
    {
        ExternalUnloadRequest? externalToUnload = null;
        IDisposable? extScope = null;
        IEngineProvider? provider = null;
        LoadedSlot? retainedSharedSlot = null;
        bool unloaded = false;

        lock (_gate)
        {
            if (_disposed) return false;
            Interlocked.Increment(ref _storeMutationGeneration);
            _providers.TryGetValue(engine, out provider);
            bool isSharedEngine = provider?.SharesSingleSlot
                ?? (EngineCapabilities.ForOrNull(engine)?.StoreLayout != VoiceStoreLayout.PerVoiceSubdir);

            if (isSharedEngine && !unloadSharedSlot)
            {
                if (_currentEngine == engine
                    && string.Equals(_currentVoiceBare, bare, StringComparison.OrdinalIgnoreCase)
                    && _sessionIdle() == SpeechStateProbe.Idle)
                {
                    ClearCurrentLocked();
                }
                foreach (var s in _slots.Values)
                {
                    if (s.Engine == engine)
                    {
                        retainedSharedSlot = s;
                        break;
                    }
                }
            }
            else
            {
                var matching = _slots.Values
                    .Where(s => s.OwnedByRegistry
                                && s.Engine == engine
                                && (string.Equals(s.BareVoice, bare, StringComparison.OrdinalIgnoreCase)
                                    || s.SharesSingleSlot))
                    .ToList();

                string display = provider?.Descriptor.DisplayName
                    ?? EngineCapabilities.ForOrNull(engine)?.DisplayName
                    ?? engine.ToString();

                foreach (var slot in matching)
                {
                    bool isCurrent = string.Equals(_currentSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase);
                    if (isCurrent && _sessionIdle() != SpeechStateProbe.Idle)
                        continue;

                    _slots.Remove(slot.SlotKey);
                    if (isCurrent)
                        ClearCurrentLocked();

                    DisposeOffGate(slot.Synth, $"removed {display} voice '{bare}'");
                    _log($"engine: unloaded {display} voice '{bare}'");
                    unloaded = true;
                }

                if (provider is not null && provider.IsExternalResident())
                {
                    if (!IsExternalResourceInUseLocked(engine, protectedSlotKey: null))
                    {
                        externalToUnload = CreateEvictionUnloadRequestLocked(provider);
                        extScope = _backgroundWork.EnterScope();
                    }
                    else if (!HasSlotUsingExternalLocked(engine)
                             && _pinnedExternals.GetValueOrDefault(engine) > 0)
                    {
                        _retiredExternals.Add(engine);
                    }
                }
            }
        }

        provider?.OnAfterRemove(bare, retainedSharedSlot?.Synth);

        using (extScope)
        {
            if (externalToUnload is { } req && TryUnloadExternalGuarded(req))
                unloaded = true;
        }

        return unloaded;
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
        if (usesExternal)
        {
            _externalUseGeneration[kind] = _externalUseGeneration.GetValueOrDefault(kind) + 1;
            _pinnedExternals[kind] = _pinnedExternals.GetValueOrDefault(kind) + 1;
            _retiredExternals.Remove(kind);
        }
        return new EngineLease(this, engine, kind, voice, sampleRate, slotKey, usesExternal);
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
                        && !IsExternalResourceInUseLocked(engine, protectedSlotKey: null))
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
                        && !IsExternalResourceInUseLocked(extEng, protectedSlotKey: null))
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

    private void TrackExternalUnloadLocked(ExternalUnloadRequest req)
    {
        _backgroundWork.Track(() =>
        {
            try { TryUnloadExternalGuarded(req); }
            catch (Exception ex) { _log($"engine: unloading '{req.Provider.ExternalResidentName}' failed: {ex.Message}"); }
        });
    }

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

    public bool IsEngineRendering(VoiceEngine engine)
    {
        lock (_gate) return _pinnedEngineRenders.GetValueOrDefault(engine) > 0;
    }

    private void DisposeOffGate(ISynthesizer? synth, string what)
    {
        if (synth is null) return;

        if (_pins.ContainsKey(synth))
        {
            _retired.Add(synth);
            return;
        }

        TrackDisposeLocked(synth, what);
    }

    private void TrackDisposeLocked(ISynthesizer synth, string what)
    {
        _backgroundWork.Track(() => DisposeSyncOffGate(synth, what));
    }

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
            ISynthesizer? cur;
            int cached;
            lock (_gate)
            {
                cur = _current;
                cached = _currentSampleRate;
            }
            if (cached > 0) return cached;
            if (cur is not null) return cur.SampleRate;
            return 0;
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
        string? precision = _precisionForVoice(VoiceIdForOptions(options, target).ToString());

        ISynthesizer? synthToProbe = null;
        bool pinnedForProbe = false;
        bool providerSupports = false;
        lock (_gate)
        {
            if (_disposed) return false;

            if (_providers.TryGetValue(target, out var provider))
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
        IEngineProvider? provider;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _providers.TryGetValue(engine, out provider);
        }

        if (provider is null)
        {
            string display = EngineCapabilities.ForOrNull(engine)?.DisplayName ?? engine.ToString();
            throw new InvalidOperationException($"{display} engine is not available.");
        }

        var voiceId = VoiceIdForOptions(options, engine);
        if (!provider.OwnsVoice(voiceId))
        {
            throw new InvalidOperationException(
                $"{provider.Descriptor.DisplayName} voice '{voiceId.Bare}' is not installed.");
        }
        string? precision = _precisionForVoice(voiceId.ToString());
        return GetOrLoadSlotAndPin(provider, voiceId, precision, pinVoice: true);
    }

    internal string? SlotKeyForOptions(SynthesisOptions options) =>
        SlotKeyForOptions(options, EngineForOptions(options));

    private string? SlotKeyForOptions(SynthesisOptions options, VoiceEngine engine)
    {
        IEngineProvider? provider;
        lock (_gate) _providers.TryGetValue(engine, out provider);
        if (provider is null) return null;
        var vid = VoiceIdForOptions(options, engine);
        return provider.SlotKey(vid, _precisionForVoice(vid.ToString()));
    }

    private VoiceEngine EngineForOptions(SynthesisOptions options)
    {
        if (VoiceId.TryParse(options.VoiceId, out var vid) && vid.Engine != VoiceEngine.Unspecified)
            return vid.Engine;

        VoiceEngine byType = options switch
        {
            SupertonicOptions => VoiceEngine.Supertonic,
            PiperOptions => VoiceEngine.Piper,
            KokoroOptions => VoiceEngine.Kokoro,
            PhononOptions => VoiceEngine.Phonon,
            BlueTtsOptions => VoiceEngine.BlueTts,
            _ => VoiceEngine.Unspecified,
        };

        if (byType != VoiceEngine.Unspecified)
            return byType;

        if (!string.IsNullOrWhiteSpace(options.VoiceId) && VoiceId.TryParse(options.VoiceId, out var bareVid))
        {
            var (provider, _) = ResolveProvider(bareVid);
            if (provider is not null)
                return provider.Engine;
        }

        throw new ArgumentOutOfRangeException(nameof(options), options.GetType().Name, "Unsupported SynthesisOptions type.");
    }

    private static VoiceId VoiceIdForOptions(SynthesisOptions options, VoiceEngine engine) =>
        new(engine, VoiceId.Parse(options.VoiceId).Bare);

    public async Task PreloadAsync(CancellationToken cancellationToken = default)
    {
        ISynthesizer? current;
        VoiceEngine activeEngine;
        IEngineProvider? provider = null;
        string? activeVoiceBare;
        VoiceEngine? pinnedExternal = null;
        IDisposable preloadScope;
        CancellationTokenSource linkedCts;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            current = _current;
            if (current is null || _currentEngine is not { } eng)
                return;

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            preloadScope = _backgroundWork.EnterScope();

            activeEngine = eng;
            activeVoiceBare = _currentVoiceBare;
            _providers.TryGetValue(activeEngine, out provider);
            _pins[current] = _pins.GetValueOrDefault(current) + 1;
            bool usesExternal = _currentSlotKey is not null
                && _slots.TryGetValue(_currentSlotKey, out var curSlot)
                && curSlot.UsesExternalResource;
            BumpActivityLocked(externalEngine: usesExternal ? activeEngine : null);
            if (usesExternal)
            {
                _pinnedExternals[activeEngine] = _pinnedExternals.GetValueOrDefault(activeEngine) + 1;
                _retiredExternals.Remove(activeEngine);
                pinnedExternal = activeEngine;
            }
        }

        CancellationToken token = linkedCts.Token;
        try
        {
            await current.PreloadAsync(token).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            ISynthesizer inner = current is IExecutionDecisionSource src ? src.InnerSynthesizer : current;
            if (provider is not null && !token.IsCancellationRequested)
            {
                try
                {
                    await Task.Run(() => provider.WarmSlotAfterPreload(activeVoiceBare, inner, token), token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }

            IReadOnlyList<PreloadWarmupStep>? steps = _resolveWarmupSteps?.Invoke(activeEngine, activeVoiceBare);
            if (steps is null && provider is not null && !string.IsNullOrWhiteSpace(activeVoiceBare))
            {
                var desc = provider.Descriptor;
                steps = provider.BuildStartupWarmupSteps(new WarmupContext(
                    BareVoice: activeVoiceBare,
                    Language: desc.SupportedLanguages.FirstOrDefault() ?? "en",
                    TotalStep: desc.DefaultSteps,
                    EngineSpeed: 1.0f,
                    CfgScale: desc.SupportsCfgScale ? 4.0f : 0f,
                    AutoDetectLanguage: false));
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
                    if (current is ResilientSynthesizer resilient)
                    {
                        await Task.Run(() => resilient.Warmup(step.Text, step.Options, token), token)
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

        var (dec, _) = ResolveExecutionFor(activeEngine);
        return dec is not null && ExecutionProviders.IsGpu(dec.Provider);
    }

    public void Dispose()
    {
        List<ISynthesizer> release = [];
        IEngineProvider[] providers;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            providers = _providers.Values.ToArray();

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
            ClearCurrentLocked();
        }

        try { _disposeCts.Cancel(); } catch { }

        foreach (var p in providers)
        {
            try { p.DrainBackgroundWork(BackgroundDisposeDrainTimeout); }
            catch { }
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

    /// <summary>One render's pinned hold on a specific engine instance.</summary>
    public sealed class EngineLease : ISynthesizer, IStreamingSynthesizer
    {
        private readonly EngineRegistry _owner;
        private readonly VoiceEngine _engineKind;
        private readonly string? _voice;
        private readonly string? _slotKey;
        private readonly bool _pinsExternal;
        private ISynthesizer? _engine;

        internal EngineLease(
            EngineRegistry owner,
            ISynthesizer engine,
            VoiceEngine engineKind,
            string? voice,
            int sampleRate,
            string? slotKey,
            bool pinsExternal)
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

        private bool MatchesPinned(SynthesisOptions options)
        {
            if (VoiceId.TryParse(options.VoiceId, out var parsed))
            {
                if (parsed.Engine != VoiceEngine.Unspecified)
                {
                    if (parsed.Engine != _engineKind)
                        return false;
                    string? qualifiedKey = _owner.SlotKeyForOptions(options, _engineKind);
                    return qualifiedKey is not null
                           && string.Equals(qualifiedKey, _slotKey, StringComparison.OrdinalIgnoreCase);
                }

                bool isBuiltInOptionEngine = _engineKind is VoiceEngine.Supertonic
                    or VoiceEngine.Piper
                    or VoiceEngine.Kokoro
                    or VoiceEngine.Phonon
                    or VoiceEngine.BlueTts;
                if (!isBuiltInOptionEngine
                    && !string.IsNullOrWhiteSpace(_voice)
                    && string.Equals(parsed.Bare, _voice, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            string? targetKey = _owner.SlotKeyForOptions(options);
            return targetKey is not null && string.Equals(targetKey, _slotKey, StringComparison.OrdinalIgnoreCase);
        }

        public bool CanStream(SynthesisOptions options) =>
            MatchesPinned(options)
                ? (_engine is IStreamingSynthesizer s && s.CanStream(options))
                : _owner.CanStream(options);

        public short[] Synthesize(
            string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            SynthesizeDetailed(text, options, cancellationToken).Pcm;

        public SynthesisResult SynthesizeDetailed(
            string text, SynthesisOptions options, CancellationToken cancellationToken = default)
        {
            var engine = _engine ?? throw new ObjectDisposedException(nameof(EngineLease));
            if (!MatchesPinned(options))
                return _owner.SynthesizeDetailed(text, options, cancellationToken);
            _owner.TouchLeaseActivity(_slotKey, _engineKind, _pinsExternal);
            return engine.SynthesizeDetailed(text, options, cancellationToken);
        }

        internal SynthesisResult SynthesizePinnedDetailed(
            string text, SynthesisOptions options, CancellationToken cancellationToken = default)
        {
            var engine = _engine ?? throw new ObjectDisposedException(nameof(EngineLease));
            return engine.SynthesizeDetailed(text, options, cancellationToken);
        }

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var engine = _engine ?? throw new ObjectDisposedException(nameof(EngineLease));
            if (!MatchesPinned(options))
            {
                await foreach (var block in _owner.SynthesizeStreamAsync(text, options, cancellationToken)
                                   .WithCancellation(cancellationToken))
                {
                    yield return block;
                }
                yield break;
            }
            _owner.TouchLeaseActivity(_slotKey, _engineKind, _pinsExternal);
            await foreach (var block in SynthesizeStreamWithEngineAsync(engine, text, options, cancellationToken)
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
            var engine = _engine ?? throw new ObjectDisposedException(nameof(EngineLease));
            await foreach (var block in SynthesizeStreamWithEngineAsync(engine, text, options, cancellationToken)
                               .WithCancellation(cancellationToken))
            {
                yield return block;
            }
        }

        private static async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamWithEngineAsync(
            ISynthesizer engine,
            string text,
            SynthesisOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (engine is IStreamingSynthesizer streaming && streaming.CanStream(options))
            {
                await foreach (var block in streaming.SynthesizeStreamAsync(text, options, cancellationToken)
                                   .WithCancellation(cancellationToken))
                {
                    yield return block;
                }
                yield break;
            }

            var result = engine.SynthesizeDetailed(text, options, cancellationToken);
            yield return new StreamingAudioBlock(result.Pcm, result.SampleRate, IsFinal: true, result.WordTimings);
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
            var engine = Interlocked.Exchange(ref _engine, null);
            if (engine is not null)
                _owner.Release(
                    engine,
                    _voice,
                    _pinsExternal ? _engineKind : null,
                    _slotKey,
                    touchActivity: true,
                    engineKind: _engineKind);
        }
    }
}
