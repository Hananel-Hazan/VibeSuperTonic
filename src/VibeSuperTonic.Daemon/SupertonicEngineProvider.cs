using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.Supertonic;

namespace VibeSuperTonic.Daemon;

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
