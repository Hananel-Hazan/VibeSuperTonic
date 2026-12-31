using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// <see cref="IEngineProvider"/> adapter for BlueTTS V3 (44.1 kHz, multilingual
/// EN/HE/ES/IT/DE/RU + inline HE/EN code-switching + local cloned voices).
/// </summary>
public sealed class BlueTtsEngineProvider : IEngineProvider
{
    public const string RenikudExternalName = "bluetts-renikud";

    private readonly BlueTtsVoiceStore _store;
    private readonly Func<string, ISynthesizer> _buildBlueTts;
    private readonly Func<string, string, int, int, ISynthesizer>? _buildBlueTtsForBenchmark;
    private readonly IBlueTtsHebrewPhonemizer? _renikud;
    private readonly Action? _onStoreInvalidated;
    private readonly Func<string?, ExecutionDecision>? _resolveExecution;
    private readonly Func<int>? _resolveInterOp;

    public BlueTtsEngineProvider(
        BlueTtsVoiceStore store,
        Func<string, ISynthesizer> buildBlueTts,
        IBlueTtsHebrewPhonemizer? renikud = null,
        Action? onStoreInvalidated = null,
        Func<string?, ExecutionDecision>? resolveExecution = null,
        Func<int>? resolveInterOp = null,
        Func<string, string, int, int, ISynthesizer>? buildBlueTtsForBenchmark = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _buildBlueTts = buildBlueTts ?? throw new ArgumentNullException(nameof(buildBlueTts));
        _buildBlueTtsForBenchmark = buildBlueTtsForBenchmark;
        _renikud = renikud;
        _onStoreInvalidated = onStoreInvalidated;
        _resolveExecution = resolveExecution;
        _resolveInterOp = resolveInterOp;
    }

    public BlueTtsVoiceStore Store => _store;
    public VoiceEngine Engine => VoiceEngine.BlueTts;
    public EngineDescriptor Descriptor => EngineCapabilities.BlueTts;
    public string Key => Descriptor.Key;
    public bool SupportsStreaming => false;
    public bool IsInstalled => _store.HasAnyModel && _store.Voices.Count > 0;

    public bool OwnsVoice(VoiceId voice) =>
        voice.Engine is VoiceEngine.BlueTts or VoiceEngine.Unspecified
        && _store.HasVoice(voice.Bare);

    public string SlotKey(VoiceId voice, string? precision)
    {
        string resolved = ResolveEffectivePrecision(precision)
            ?? BlueTtsAssets.NormalizePrecision(precision);
        return $"{Key}:{resolved}";
    }

    public int EstimatedRamMb(VoiceId voice, string? precision)
    {
        string resolved = ResolveEffectivePrecision(precision)
            ?? BlueTtsAssets.NormalizePrecision(precision);
        return Descriptor.EstimatedRamMb(resolved);
    }

    public int KnownSampleRate(VoiceId voice) => BlueTtsAssets.SampleRate;

    public string? ResolveEffectivePrecision(string? requestedPrecision) =>
        _store.ResolveEffectivePrecision(requestedPrecision)
        ?? BlueTtsAssets.NormalizePrecision(requestedPrecision);

    public string? ResolveRepresentativeVoice(string? preferredVoice = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredVoice))
        {
            string bare = VoiceId.Parse(preferredVoice).Bare;
            if (_store.HasVoice(bare)) return bare;
        }
        return _store.Voices.FirstOrDefault();
    }

    public SynthesisOptions? BuildSynthesisOptions(
        string bareVoice, string? language, float speedOrRate, int totalStep,
        float cfgScale, float silenceSeconds, string? precision) =>
        new BlueTtsOptions(
            bareVoice,
            string.IsNullOrWhiteSpace(language) ? (Descriptor.SupportedLanguages.FirstOrDefault() ?? "he") : language,
            Math.Max(1, totalStep),
            speedOrRate,
            cfgScale > 0f ? cfgScale : BlueTtsAssets.DefaultCfgScale,
            SilenceSeconds: silenceSeconds);

    public IReadOnlyList<PreloadWarmupStep> BuildStartupWarmupSteps(WarmupContext context)
    {
        if (string.IsNullOrWhiteSpace(context.BareVoice)) return [];

        bool hebrewAvailable = _store.HasHebrewPack;
        string? primary = VoiceSampleText.NormalizePrimary(context.Language);
        bool wantHe = false;
        bool wantEn = context.AutoDetectLanguage
            || !string.Equals(primary, "he", StringComparison.Ordinal)
            || !hebrewAvailable;

        if (hebrewAvailable)
        {
            if (string.Equals(primary, "he", StringComparison.Ordinal))
            {
                wantHe = true;
            }
            else if (context.AutoDetectLanguage && context.VoiceForLanguage is not null)
            {
                string? heTarget = context.VoiceForLanguage("he");
                if (string.IsNullOrWhiteSpace(heTarget))
                {
                    wantHe = true;
                }
                else if (VoiceId.TryParse(heTarget, out var heVid)
                         && (heVid.Engine == VoiceEngine.BlueTts
                             || (heVid.Engine == VoiceEngine.Unspecified && _store.HasVoice(heVid.Bare))))
                {
                    wantHe = true;
                }
            }
        }

        float cfg = context.CfgScale > 0f ? context.CfgScale : BlueTtsAssets.DefaultCfgScale;
        var steps = new List<PreloadWarmupStep>(2);
        if (wantEn)
        {
            steps.Add(new PreloadWarmupStep(
                VoiceSampleText.WarmupWordForLanguage("en"),
                new BlueTtsOptions(
                    context.BareVoice,
                    Language: "en",
                    TotalStep: 1,
                    Speed: 1.0f,
                    CfgScale: cfg,
                    SilenceSeconds: 0f),
                GpuOnly: true));
        }

        if (wantHe)
        {
            steps.Add(new PreloadWarmupStep(
                VoiceSampleText.WarmupWordForLanguage("he"),
                new BlueTtsOptions(
                    context.BareVoice,
                    Language: "he",
                    TotalStep: 1,
                    Speed: 1.0f,
                    CfgScale: cfg,
                    SilenceSeconds: 0f),
                GpuOnly: true));
        }

        return steps;
    }

    public bool IsExternalResident() => _renikud?.IsLoaded ?? false;

    public int ExternalEstimatedRamMb => BlueTtsAssets.RenikudEstimatedRamMb;

    public int ExternalResidentRamMb => _renikud?.ResidentRamMb ?? 0;

    public string ExternalResidentName => RenikudExternalName;

    public bool TryUnloadExternal() => _renikud?.TryUnloadWhenIdle(null) ?? false;

    public bool TryUnloadExternal(Func<bool>? canUnload) =>
        _renikud?.TryUnloadWhenIdle(canUnload) ?? false;

    public bool UsesExternalResource(VoiceId voice) =>
        _renikud is not null && (_renikud.IsLoaded || _store.HasHebrewPack);

    public ISynthesizer Create(VoiceId voice, string? precision)
    {
        if (!_store.HasVoice(voice.Bare))
            throw new InvalidOperationException($"BlueTTS voice '{voice.Bare}' is not installed.");

        string? resolved = _store.ResolveEffectivePrecision(precision);
        if (resolved is null)
            throw new InvalidOperationException(
                $"BlueTTS model assets are incomplete or missing under '{_store.Root}'.");

        return _buildBlueTts(resolved);
    }

    public void InvalidateStore()
    {
        _store.Invalidate();
        _onStoreInvalidated?.Invoke();
    }

    public void OnPostInstall(string voiceId, Action<string>? progress = null, Func<bool, IDisposable?>? pinExternal = null) =>
        InvalidateStore();

    public void OnAfterRemove(string voiceId, ISynthesizer? residentSlotSynth) =>
        InvalidateStore();

    public ExecutionDecision? ResolveExecution(string? precision)
    {
        string resolved = ResolveEffectivePrecision(precision)
            ?? BlueTtsAssets.NormalizePrecision(precision);
        return _resolveExecution?.Invoke(resolved);
    }

    public int ResolveInterOpThreads() => _resolveInterOp?.Invoke() ?? 0;

    public bool SupportsBenchmark => _buildBlueTtsForBenchmark is not null;

    public ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider)
    {
        if (_buildBlueTtsForBenchmark is null)
            throw new NotSupportedException("BlueTTS benchmark backend is not configured.");
        if (!_store.HasVoice(voice.Bare))
            throw new InvalidOperationException($"BlueTTS voice '{voice.Bare}' is not installed.");
        string? resolved = _store.ResolveEffectivePrecision(precision);
        if (resolved is null)
            throw new InvalidOperationException(
                $"BlueTTS model assets are incomplete or missing under '{_store.Root}'.");
        int interOp = _resolveInterOp?.Invoke() is > 0 and var v ? v : 1;
        return _buildBlueTtsForBenchmark(resolved, provider, intraOpThreads, interOp);
    }
}
