using System.Collections.Concurrent;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;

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

    bool OwnsVoice(VoiceId voice);
    bool IsInstalled => true;
    int UnqualifiedPriority => 50;
    bool OwnsFallbackUnqualified => false;
    bool DeferSampleRateOnStartup => false;
    bool SharesSingleSlot => Descriptor.StoreLayout != VoiceStoreLayout.PerVoiceSubdir;
    string SlotKey(VoiceId voice, string? precision);
    int EstimatedRamMb(VoiceId voice, string? precision) => Descriptor.EstimatedRamMb(ResolveEffectivePrecision(precision));
    int KnownSampleRate(VoiceId voice) => Descriptor.DefaultSampleRate;
    bool SupportsStreaming => Descriptor.SupportsStreaming;
    bool OwnsInstances => true;

    ISynthesizer Create(VoiceId voice, string? precision);

    bool TryUnloadExternal() => false;
    bool TryUnloadExternal(Func<bool>? canUnload) => (canUnload is null || canUnload()) && TryUnloadExternal();
    bool IsExternalResident() => false;
    int ExternalResidentRamMb => IsExternalResident() ? ExternalEstimatedRamMb : 0;
    int ExternalEstimatedRamMb => EstimatedRamMb(new VoiceId(Engine, ""), null);
    string ExternalResidentName => Key;
    bool UsesExternalResource(VoiceId voice) => !OwnsInstances;

    void InvalidateStore() { }

    string? ResolveEffectivePrecision(string? requestedPrecision) => Descriptor.ResolvePrecision(requestedPrecision);

    string? ResolveRepresentativeVoice(string? preferredVoice = null) =>
        !string.IsNullOrWhiteSpace(preferredVoice) ? VoiceId.Parse(preferredVoice).Bare : null;

    string? LanguageForVoice(string voiceId) => Descriptor.SupportedLanguages.FirstOrDefault() ?? "en";

    SynthesisOptions? BuildSynthesisOptions(
        string bareVoice, string? language, float speedOrRate, int totalStep,
        float cfgScale, float silenceSeconds, string? precision) => null;

    IReadOnlyList<PreloadWarmupStep> BuildStartupWarmupSteps(WarmupContext context) => [];

    bool OnPostInstall(string voiceId, Action<string>? progress = null, Func<bool, IDisposable?>? pinExternal = null) => false;
    void OnBeforeRemove(string voiceId) { }
    void OnAfterRemove(string voiceId, ISynthesizer? residentSlotSynth) { }
    void OnSlotActivated(string? bareVoice, ISynthesizer synth, Func<bool, IDisposable?>? pinSlotAndExternal) { }
    void WarmSlotAfterPreload(string? bareVoice, ISynthesizer innerSynth, CancellationToken token) { }
    void DrainBackgroundWork(TimeSpan timeout) { }

    ExecutionDecision? ResolveExecution(string? precision) => null;
    int ResolveInterOpThreads() => 0;
    bool SupportsBenchmark => false;

    ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider) =>
        throw new NotSupportedException($"{Key} provider does not support isolated benchmark sessions.");
}

internal sealed class RegistrySharedState
{
    public sealed class PinnedVoiceKeyComparer : IEqualityComparer<(VoiceEngine Engine, string Bare)>
    {
        public static readonly PinnedVoiceKeyComparer Instance = new();
        public bool Equals((VoiceEngine Engine, string Bare) x, (VoiceEngine Engine, string Bare) y) =>
            x.Engine == y.Engine && string.Equals(x.Bare, y.Bare, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((VoiceEngine Engine, string Bare) obj) =>
            HashCode.Combine(obj.Engine, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Bare));
    }

    public readonly object Gate = new();
    public readonly BackgroundWorkTracker BackgroundWork = new();
    public readonly CancellationTokenSource DisposeCts = new();
    public readonly Dictionary<VoiceEngine, IEngineProvider> Providers = new();
    public readonly Dictionary<string, LoadedSlot> Slots = new(StringComparer.OrdinalIgnoreCase);
    public readonly ConcurrentDictionary<string, SemaphoreSlim> SlotLoadGates = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<ISynthesizer, int> Pins = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<ISynthesizer> Retired = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<(VoiceEngine Engine, string Bare), int> PinnedVoices = new(PinnedVoiceKeyComparer.Instance);
    public readonly Dictionary<VoiceEngine, int> PinnedEngineRenders = new();
    public readonly Dictionary<VoiceEngine, int> PinnedExternals = new();
    public readonly HashSet<VoiceEngine> RetiredExternals = new();
    public readonly Dictionary<VoiceEngine, long> ExternalUseGeneration = new();

    public ISynthesizer? Current;
    public VoiceEngine? CurrentEngine;
    public string? CurrentVoiceBare;
    public string? CurrentSlotKey;
    public int CurrentSampleRate;
    public long StoreMutationGeneration;
    public long AnyActivityGeneration;
    public long LastActivityMs;
    public long LastSpeechdActivityMs = long.MinValue;
    public bool Disposed;

    public required EngineRegistry Owner { get; init; }
    public required Func<SpeechStateProbe> SessionIdle { get; init; }
    public required Action<string> Log { get; init; }
    public required Func<long> NowMs { get; init; }
    public required Func<int> MaxResidentModelMb { get; init; }
    public required Func<int> IdleUnloadSeconds { get; init; }
    public required Func<string, string?> PrecisionForVoice { get; init; }
    public required bool EvictPreviousSlotOnSelect { get; init; }

    public void ClearCurrentLocked()
    {
        Current = null;
        CurrentEngine = null;
        CurrentVoiceBare = null;
        CurrentSlotKey = null;
        CurrentSampleRate = 0;
    }

    public long BumpActivityLocked(VoiceEngine? externalEngine = null, bool isSpeechd = false)
    {
        long now = NowMs();
        Volatile.Write(ref LastActivityMs, now);
        AnyActivityGeneration++;
        if (isSpeechd) Volatile.Write(ref LastSpeechdActivityMs, now);
        if (externalEngine is { } eng)
            ExternalUseGeneration[eng] = ExternalUseGeneration.GetValueOrDefault(eng) + 1;
        return now;
    }

    public void TouchLeaseActivity(string? slotKey, VoiceEngine engineKind, bool pinsExternal)
    {
        lock (Gate)
        {
            if (Disposed) return;
            long now = BumpActivityLocked(externalEngine: pinsExternal ? engineKind : null);
            if (slotKey is not null && Slots.TryGetValue(slotKey, out var slot))
                slot.LastUsedMs = now;
        }
    }
}
