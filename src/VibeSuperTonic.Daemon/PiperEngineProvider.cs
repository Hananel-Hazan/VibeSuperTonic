using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;

namespace VibeSuperTonic.Daemon;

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
