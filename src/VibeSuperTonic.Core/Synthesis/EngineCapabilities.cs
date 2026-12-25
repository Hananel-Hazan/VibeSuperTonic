using VibeSuperTonic.Core.Audio;

namespace VibeSuperTonic.Core.Synthesis;

/// <summary>How an engine realizes user speaking-rate requests.</summary>
public enum EngineSpeedMode
{
    /// <summary>Clamped model speed (<c>MinSynthSpeed..RateClampCeiling</c>) plus Sonic DSP remainder (Supertonic).</summary>
    HybridClamped,

    /// <summary>Calibrated VITS <c>length_scale</c> with optional Sonic DSP remainder (Piper / Phonikud-Piper).</summary>
    CalibratedLengthScale,

    /// <summary>Native model speed parameter (<c>Speed</c> tensor / calibrated scale) plus optional DSP rate (Kokoro, BlueTTS).</summary>
    NativeSpeed,

    /// <summary>100% Sonic DSP time-stretch — model has no native speed input (Phonon).</summary>
    DspOnly,
}

/// <summary>
/// Declarative capability descriptor for one TTS engine.
///
/// <para>Replaces scattered binary <c>engine == "piper"</c> / <c>!= VoiceEngine.Supertonic</c>
/// checks across <c>SettingsScope</c>, <c>ScopedFields</c>, <c>KnobRanges</c>,
/// <c>SettingsReset</c>, <c>VoicePicker</c>, <c>HostConfig</c>, and the UI so adding
/// a new engine never silently misroutes settings, sample rates, or pickers.</para>
/// </summary>
public sealed record EngineDescriptor(
    VoiceEngine Engine,
    string Key,
    string DisplayName,
    int DefaultSampleRate,
    bool BareSettingsKey,
    bool HasLanguageLevel,
    bool ExpandsStylesAsVoices,
    bool SupportsPerUtteranceLanguage,
    bool SupportsDiffusionSteps,
    bool SupportsRateClampCeiling,
    EngineSpeedMode SpeedMode,
    bool SupportsCfgScale,
    bool SupportsPrecisionOverride,
    bool SupportsStreaming,
    bool SupportsWordTimings,
    bool SupportsSpeakers,
    bool SupportsInlineCodeSwitch,
    string DefaultPrecision64Bit,
    string DefaultPrecision32Bit,
    int EstimatedRamMbFp32,
    int EstimatedRamMbInt8,
    int DefaultSteps = 8,
    float MinNativeSpeed = 0.5f,
    float MaxNativeSpeed = 2.0f)
{
    /// <summary>Default precision for the current process bitness.</summary>
    public string DefaultPrecision => Environment.Is64BitProcess ? DefaultPrecision64Bit : DefaultPrecision32Bit;

    /// <summary>Estimated resident RAM in MiB for the given precision (or default when auto/null).</summary>
    public int EstimatedRamMb(string? precision = null)
    {
        string resolved = ResolvePrecision(precision);
        return string.Equals(resolved, EngineCapabilities.PrecisionInt8, StringComparison.OrdinalIgnoreCase)
            ? EstimatedRamMbInt8
            : EstimatedRamMbFp32;
    }

    /// <summary>Resolve <c>"auto"</c>/null/blank to this engine's concrete precision (<c>"fp32"</c> or <c>"int8"</c>).</summary>
    public string ResolvePrecision(string? precision)
    {
        if (!SupportsPrecisionOverride || string.IsNullOrWhiteSpace(precision))
            return DefaultPrecision;

        string norm = precision.Trim().ToLowerInvariant();
        return norm switch
        {
            EngineCapabilities.PrecisionFp32 => EngineCapabilities.PrecisionFp32,
            EngineCapabilities.PrecisionInt8 => EngineCapabilities.PrecisionInt8,
            _ => DefaultPrecision,
        };
    }

    /// <summary>Whether a scoped setting key has an observable effect on this engine.</summary>
    public bool SupportsSettingKey(string key) => key switch
    {
        "Language" => SupportsPerUtteranceLanguage,
        "TotalStep" => SupportsDiffusionSteps,
        "RateClampCeiling" => SupportsRateClampCeiling,
        "CfgScale" => SupportsCfgScale,
        "Precision" => SupportsPrecisionOverride,
        _ => true,
    };

    /// <summary>
    /// Split a user speed request into model-side speed and Sonic DSP stretch factor
    /// according to this engine's <see cref="SpeedMode"/>.
    /// </summary>
    public (float SynthSpeed, double StretchFactor) ComputeRate(
        float engineSpeed, float dspRate, float rateClampCeiling, int rateAdjust = 0)
    {
        int clampedAdjust = Math.Clamp(rateAdjust, -10, 10);
        float ratePower = (float)Math.Pow(1.5, clampedAdjust / 10.0);
        float dsp = float.IsFinite(dspRate) && dspRate > 0 ? dspRate : 1.0f;

        switch (SpeedMode)
        {
            case EngineSpeedMode.HybridClamped:
                return SpeechRate.Compute(engineSpeed, dspRate, rateClampCeiling, rateAdjust);

            case EngineSpeedMode.DspOnly:
            {
                // Phonon has no native speed tensor: 100% of requested speed flows to Sonic.
                float baseEng = float.IsFinite(engineSpeed) && engineSpeed > 0 ? engineSpeed : 1.0f;
                double total = Math.Clamp((double)baseEng * dsp * ratePower, SpeechRate.MinStretch, SpeechRate.MaxStretch);
                return (1.0f, total);
            }

            case EngineSpeedMode.NativeSpeed:
            case EngineSpeedMode.CalibratedLengthScale:
            default:
            {
                float baseEng = float.IsFinite(engineSpeed) && engineSpeed > 0 ? engineSpeed : 1.0f;
                float requestedModel = baseEng * ratePower;
                float synthSpeed = Math.Clamp(requestedModel, MinNativeSpeed, MaxNativeSpeed);
                double requestedTotal = (double)baseEng * dsp * ratePower;
                double stretch = synthSpeed > 0 ? requestedTotal / synthSpeed : 1.0;
                stretch = Math.Clamp(stretch, SpeechRate.MinStretch, SpeechRate.MaxStretch);
                return (synthSpeed, stretch);
            }
        }
    }
}

/// <summary>Canonical registry of <see cref="EngineDescriptor"/>s for all VibeSuperTonic engines.</summary>
public static class EngineCapabilities
{
    public const string PrecisionAuto = "auto";
    public const string PrecisionFp32 = "fp32";
    public const string PrecisionInt8 = "int8";

    public static readonly string[] ValidPrecisions = [PrecisionAuto, PrecisionFp32, PrecisionInt8];

    public static readonly EngineDescriptor Supertonic = new(
        Engine: VoiceEngine.Supertonic,
        Key: "supertonic",
        DisplayName: "Supertonic",
        DefaultSampleRate: 44100,
        BareSettingsKey: true,
        HasLanguageLevel: false,
        ExpandsStylesAsVoices: true,
        SupportsPerUtteranceLanguage: true,
        SupportsDiffusionSteps: true,
        SupportsRateClampCeiling: true,
        SpeedMode: EngineSpeedMode.HybridClamped,
        SupportsCfgScale: false,
        SupportsPrecisionOverride: false,
        SupportsStreaming: false,
        SupportsWordTimings: false,
        SupportsSpeakers: false,
        SupportsInlineCodeSwitch: false,
        DefaultPrecision64Bit: PrecisionFp32,
        DefaultPrecision32Bit: PrecisionFp32,
        EstimatedRamMbFp32: 650,
        EstimatedRamMbInt8: 650,
        DefaultSteps: 8,
        MinNativeSpeed: SpeechRate.MinSynthSpeed,
        MaxNativeSpeed: 1.5f);

    public static readonly EngineDescriptor Piper = new(
        Engine: VoiceEngine.Piper,
        Key: "piper",
        DisplayName: "Piper",
        DefaultSampleRate: 22050,
        BareSettingsKey: false,
        HasLanguageLevel: true,
        ExpandsStylesAsVoices: false,
        SupportsPerUtteranceLanguage: false,
        SupportsDiffusionSteps: false,
        SupportsRateClampCeiling: false,
        SpeedMode: EngineSpeedMode.CalibratedLengthScale,
        SupportsCfgScale: false,
        SupportsPrecisionOverride: false,
        SupportsStreaming: false,
        SupportsWordTimings: false,
        SupportsSpeakers: true,
        SupportsInlineCodeSwitch: false,
        DefaultPrecision64Bit: PrecisionFp32,
        DefaultPrecision32Bit: PrecisionFp32,
        EstimatedRamMbFp32: 180,
        EstimatedRamMbInt8: 180);

    public static readonly EngineDescriptor Kokoro = new(
        Engine: VoiceEngine.Kokoro,
        Key: "kokoro",
        DisplayName: "Kokoro",
        DefaultSampleRate: 24000,
        BareSettingsKey: false,
        HasLanguageLevel: true,
        ExpandsStylesAsVoices: false,
        SupportsPerUtteranceLanguage: false,
        SupportsDiffusionSteps: false,
        SupportsRateClampCeiling: false,
        SpeedMode: EngineSpeedMode.NativeSpeed,
        SupportsCfgScale: false,
        SupportsPrecisionOverride: true,
        SupportsStreaming: false,
        SupportsWordTimings: true,
        SupportsSpeakers: false,
        SupportsInlineCodeSwitch: false,
        DefaultPrecision64Bit: PrecisionFp32,
        DefaultPrecision32Bit: PrecisionInt8,
        EstimatedRamMbFp32: 710,
        EstimatedRamMbInt8: 220);

    public static readonly EngineDescriptor Phonon = new(
        Engine: VoiceEngine.Phonon,
        Key: "phonon",
        DisplayName: "Phonon",
        DefaultSampleRate: 24000,
        BareSettingsKey: false,
        HasLanguageLevel: false,
        ExpandsStylesAsVoices: false,
        SupportsPerUtteranceLanguage: false,
        SupportsDiffusionSteps: false,
        SupportsRateClampCeiling: false,
        SpeedMode: EngineSpeedMode.DspOnly,
        SupportsCfgScale: false,
        SupportsPrecisionOverride: true,
        SupportsStreaming: true,
        SupportsWordTimings: false,
        SupportsSpeakers: false,
        SupportsInlineCodeSwitch: false,
        DefaultPrecision64Bit: PrecisionInt8,
        DefaultPrecision32Bit: PrecisionInt8,
        EstimatedRamMbFp32: 260,
        EstimatedRamMbInt8: 150);

    public static readonly EngineDescriptor BlueTts = new(
        Engine: VoiceEngine.BlueTts,
        Key: "bluetts",
        DisplayName: "BlueTTS",
        DefaultSampleRate: 44100,
        BareSettingsKey: false,
        HasLanguageLevel: false,
        ExpandsStylesAsVoices: false,
        SupportsPerUtteranceLanguage: true,
        SupportsDiffusionSteps: true,
        SupportsRateClampCeiling: false,
        SpeedMode: EngineSpeedMode.NativeSpeed,
        SupportsCfgScale: true,
        SupportsPrecisionOverride: true,
        SupportsStreaming: false,
        SupportsWordTimings: false,
        SupportsSpeakers: false,
        SupportsInlineCodeSwitch: true,
        DefaultPrecision64Bit: PrecisionInt8,
        DefaultPrecision32Bit: PrecisionInt8,
        EstimatedRamMbFp32: 750,
        EstimatedRamMbInt8: 480,
        DefaultSteps: 10);

    public static readonly IReadOnlyList<EngineDescriptor> All =
        [Supertonic, Piper, Kokoro, Phonon, BlueTts];

    /// <summary>Return the descriptor for <paramref name="engine"/> (defaults to <see cref="Supertonic"/> for <see cref="VoiceEngine.Unspecified"/>).</summary>
    public static EngineDescriptor For(VoiceEngine engine) => engine switch
    {
        VoiceEngine.Piper => Piper,
        VoiceEngine.Kokoro => Kokoro,
        VoiceEngine.Phonon => Phonon,
        VoiceEngine.BlueTts => BlueTts,
        _ => Supertonic,
    };

    /// <summary>Try to resolve an engine key (case-insensitive) to its descriptor.</summary>
    public static bool TryGet(string? engineKey, out EngineDescriptor descriptor)
    {
        if (TryParseEngine(engineKey, out var engine))
        {
            descriptor = For(engine);
            return true;
        }
        descriptor = Supertonic;
        return false;
    }

    /// <summary>Resolve an engine key (case-insensitive), falling back to <see cref="Supertonic"/>.</summary>
    public static EngineDescriptor For(string? engineKey) =>
        TryGet(engineKey, out var desc) ? desc : Supertonic;

    /// <summary>Canonical lowercase engine key for <paramref name="engine"/>.</summary>
    public static string KeyFor(VoiceEngine engine) => For(engine).Key;

    /// <summary>Parse a canonical engine key into <see cref="VoiceEngine"/>.</summary>
    public static bool TryParseEngine(string? engineKey, out VoiceEngine engine)
    {
        if (string.IsNullOrWhiteSpace(engineKey))
        {
            engine = VoiceEngine.Unspecified;
            return false;
        }

        switch (engineKey.Trim().ToLowerInvariant())
        {
            case "supertonic":
                engine = VoiceEngine.Supertonic;
                return true;
            case "piper":
                engine = VoiceEngine.Piper;
                return true;
            case "kokoro":
                engine = VoiceEngine.Kokoro;
                return true;
            case "phonon":
                engine = VoiceEngine.Phonon;
                return true;
            case "bluetts":
                engine = VoiceEngine.BlueTts;
                return true;
            default:
                engine = VoiceEngine.Unspecified;
                return false;
        }
    }

    /// <summary>Whether <paramref name="precision"/> is a recognized precision mode (<c>auto</c>, <c>fp32</c>, <c>int8</c>).</summary>
    public static bool IsValidPrecision(string? precision)
    {
        if (string.IsNullOrWhiteSpace(precision)) return false;
        string p = precision.Trim();
        return p.Equals(PrecisionAuto, StringComparison.OrdinalIgnoreCase)
               || p.Equals(PrecisionFp32, StringComparison.OrdinalIgnoreCase)
               || p.Equals(PrecisionInt8, StringComparison.OrdinalIgnoreCase);
    }
}
