using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// The daemon's configuration facade: delegates file loading/reloading and scoped
/// settings resolution to <see cref="SettingsStore"/>, and voice/language/benchmark
/// routing to <see cref="LanguageRouter"/>.
/// </summary>
public sealed class HostConfig
{
    public const int MaxInterChunkSilenceMs = SettingsStore.MaxInterChunkSilenceMs;

    public readonly record struct UtterancePlan(
        SynthesisOptions Synthesis, double StretchFactor, string Engine, string? Note);

    public sealed record ResolvedScriptRun(
        int Start,
        int Length,
        string Script,
        string Language,
        string Voice,
        UtterancePlan Plan,
        LinuxSettings ScopedSettings,
        int KnownSampleRate);

    public sealed record BenchmarkTarget(
        VoiceEngine Engine,
        string VoiceId,
        string BareVoice,
        string Precision,
        int TotalStep,
        string Language,
        SynthesisOptions Options,
        string SampleText);

    private readonly SettingsStore _store;
    private readonly LanguageRouter _router;

    public HostConfig(string dataDir, string modelsRoot)
    {
        _store = new SettingsStore(dataDir, modelsRoot);
        _router = new LanguageRouter(_store);
        _store.BindRouter(_router);
    }

    public string DataDir => _store.DataDir;
    public string ModelsRoot => _store.ModelsRoot;
    public PiperVoiceStore PiperVoices => _store.PiperVoices;
    public KokoroVoiceStore KokoroVoices => _store.KokoroVoices;
    public PhononVoiceStore PhononVoices => _store.PhononVoices;
    public BlueTtsVoiceStore BlueTtsVoices => _store.BlueTtsVoices;
    public string SettingsPath => _store.SettingsPath;
    public string PronunciationsPath => _store.PronunciationsPath;
    public LinuxSettings Settings => _store.Settings;
    public PronunciationsConfig Pronunciations => _store.Pronunciations;
    public IReadOnlyList<Regex?> Compiled => _store.Compiled;
    public SpeechSessionOptions SessionOptions => _store.SessionOptions;
    public bool Writable => _store.Writable;
    public IReadOnlyList<string> Notes => _store.Notes;
    public string ConfiguredVoice => _store.ConfiguredVoice;

    public bool Reload(bool force = false) => _store.Reload(force);
    public VoiceEngine ResolveEngine(string? voice) => _router.ResolveEngine(voice);
    public string PrecisionFor(string? voice) => _router.PrecisionFor(voice);
    public bool HasAnyInstalledEngine() => _router.HasAnyInstalledEngine();
    public int TotalStepFor(string? voice) => _store.SettingsFor(voice).TotalStep;
    public LinuxSettings SettingsFor(string? voice) => _store.SettingsFor(voice);
    public SpeechSessionOptions SessionOptionsFor(string? voice) => _store.SessionOptionsFor(voice);

    public IReadOnlyList<ResolvedScriptRun> ResolveScriptRuns(
        string text, string? explicitVoice, string? explicitLanguage, double rateScale, out string? fallbackNotice) =>
        _router.ResolveScriptRuns(text, explicitVoice, explicitLanguage, rateScale, out fallbackNotice);

    public string LanguageForVoice(string? voice) => _router.LanguageForVoice(voice);
    internal static bool IsLocalePrefix(string prefix) => LanguageRouter.IsLocalePrefix(prefix);
    internal static string KokoroLanguageForVoice(string bareVoice) => LanguageRouter.KokoroLanguageForVoice(bareVoice);
    public int SampleRateHint(string voice) => _router.SampleRateHint(voice);
    public bool IsVoiceInstalled(string voice) => _router.IsVoiceInstalled(voice);
    public UtterancePlan Utterance(string? voice, string? language, double rateScale = 1.0) => _router.Utterance(voice, language, rateScale);
    public string BenchmarkVoiceFor(string? voice) => _router.BenchmarkVoiceFor(voice);
    public string BenchmarkVoice => _router.BenchmarkVoiceFor(null);

    public BenchmarkTarget? ResolveBenchmarkTarget(string? voiceOverride = null, string? languageOverride = null) =>
        _router.ResolveBenchmarkTarget(voiceOverride, languageOverride);

    public string ResolveVoiceForEngine(VoiceEngine engine, string? voiceOverride = null) =>
        _router.ResolveVoiceForEngine(engine, voiceOverride);

    public SynthesisOptions Synthesis(string? voice, string? language) => _router.Synthesis(voice, language);

    public IReadOnlyList<PreloadWarmupStep> BuildStartupWarmupSteps(
        VoiceEngine activeEngine, string? activeVoiceBare, string? voiceOverride = null, string? languageOverride = null) =>
        _router.BuildStartupWarmupSteps(activeEngine, activeVoiceBare, voiceOverride, languageOverride);
}
