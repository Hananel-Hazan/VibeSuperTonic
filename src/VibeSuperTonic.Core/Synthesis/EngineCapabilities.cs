using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;

namespace VibeSuperTonic.Core.Synthesis;

/// <summary>On-disk directory layout for an engine's voice store under <c>models/</c>.</summary>
public enum VoiceStoreLayout
{
    /// <summary>Shared ONNX weights in <c>models/&lt;OnnxFolderName&gt;/</c> and style files in <c>models/&lt;StoreFolderName&gt;/&lt;id&gt;.json</c>.</summary>
    FlatStylesWithOnnx,

    /// <summary>Self-contained per-voice subdirectories <c>models/&lt;StoreFolderName&gt;/&lt;id&gt;/&lt;id&gt;.onnx</c> + <c>.onnx.json</c>.</summary>
    PerVoiceSubdir,

    /// <summary>Shared engine assets in <c>models/&lt;OnnxFolderName&gt;/</c> and voice files in <c>models/&lt;StoreFolderName&gt;/voices/*</c>.</summary>
    VoicesSubdir,
}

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
    private IReadOnlySet<string>? _supportedSettingKeys;

    /// <summary>Parameterless constructor for declarative object-initializer registration (e.g. test engines).</summary>
    public EngineDescriptor()
        : this(
            Engine: VoiceEngine.Unspecified,
            Key: "",
            DisplayName: "",
            DefaultSampleRate: 24000,
            BareSettingsKey: false,
            HasLanguageLevel: false,
            ExpandsStylesAsVoices: false,
            SupportsPerUtteranceLanguage: false,
            SupportsDiffusionSteps: false,
            SupportsRateClampCeiling: false,
            SpeedMode: EngineSpeedMode.NativeSpeed,
            SupportsCfgScale: false,
            SupportsPrecisionOverride: false,
            SupportsStreaming: false,
            SupportsWordTimings: false,
            SupportsSpeakers: false,
            SupportsInlineCodeSwitch: false,
            DefaultPrecision64Bit: EngineCapabilities.PrecisionFp32,
            DefaultPrecision32Bit: EngineCapabilities.PrecisionFp32,
            EstimatedRamMbFp32: 0,
            EstimatedRamMbInt8: 0)
    {
    }

    public VoiceStoreLayout StoreLayout { get; init; } = VoiceStoreLayout.VoicesSubdir;
    public string StoreFolderName { get; init; } = "";
    public string OnnxFolderName { get; init; } = "";
    public string OptCacheOwnerPrefix { get; init; } = "";
    public IReadOnlyList<string> VoiceFilePatterns { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequiredOnnxAssets { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> LegacySyntheticMarkers { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AssetStampPaths { get; init; } = Array.Empty<string>();
    public Func<string, bool>? ValidateEngineAssets { get; init; }

    public IReadOnlySet<string> SupportedSettingKeys
    {
        get => _supportedSettingKeys ??= BuildDefaultSupportedSettingKeys();
        init => _supportedSettingKeys = value is null
            ? null
            : new HashSet<string>(value, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<string> SupportedLanguages { get; init; } = Array.Empty<string>();
    public string NativeLicenceName { get; init; } = "";
    public string NativeLicenceClass { get; init; } = "";
    public bool UsesEspeakG2p { get; init; }
    public bool SupportsGpuFp32 { get; init; } = true;
    public bool SupportsGpuInt8 { get; init; } = true;
    public Func<string, string, bool>? GpuExecutionProviderEligibility { get; init; }
    public bool UsesCpuPercentBaseline { get; init; }
    public bool AutoRequiresBenchmarkForGpu { get; init; }
    public IReadOnlyList<string> OptCacheExtraOwners { get; init; } = Array.Empty<string>();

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

    /// <summary>
    /// True when this engine at <paramref name="precision"/> empirically benefits from
    /// GPU execution on <paramref name="provider"/>.
    /// </summary>
    public bool IsGpuEligible(string? precision, string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider) || !ExecutionProviders.IsGpu(provider))
            return false;

        string resolved = ResolvePrecision(precision);
        if (GpuExecutionProviderEligibility is not null)
            return GpuExecutionProviderEligibility(resolved, provider);

        return string.Equals(resolved, EngineCapabilities.PrecisionInt8, StringComparison.OrdinalIgnoreCase)
            ? SupportsGpuInt8
            : SupportsGpuFp32;
    }

    /// <summary>Whether a scoped setting key has an observable effect on this engine.</summary>
    public bool SupportsSettingKey(string key) =>
        !string.IsNullOrWhiteSpace(key) && SupportedSettingKeys.Contains(key);

    /// <summary>Owner prefixes in <c>.optcache/</c> associated with <paramref name="bareVoice"/> for cleanup on removal.</summary>
    public IReadOnlyList<string> OptCacheOwnersForRemoval(string bareVoice)
    {
        if (string.IsNullOrWhiteSpace(OptCacheOwnerPrefix))
            return Array.Empty<string>();

        if (StoreLayout == VoiceStoreLayout.PerVoiceSubdir)
        {
            return string.IsNullOrWhiteSpace(bareVoice)
                ? Array.Empty<string>()
                : [$"{OptCacheOwnerPrefix}-{bareVoice.Trim()}"];
        }

        if (OptCacheExtraOwners.Count == 0)
            return [OptCacheOwnerPrefix];

        var owners = new string[1 + OptCacheExtraOwners.Count];
        owners[0] = OptCacheOwnerPrefix;
        for (int i = 0; i < OptCacheExtraOwners.Count; i++)
            owners[i + 1] = OptCacheExtraOwners[i];
        return owners;
    }

    private IReadOnlySet<string> BuildDefaultSupportedSettingKeys()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in SettingsScope.Keys)
        {
            bool applies = key switch
            {
                "Language" => SupportsPerUtteranceLanguage,
                "TotalStep" => SupportsDiffusionSteps,
                "RateClampCeiling" => SupportsRateClampCeiling,
                "CfgScale" => SupportsCfgScale,
                "Precision" => SupportsPrecisionOverride,
                _ => true,
            };
            if (applies)
                set.Add(key);
        }
        return set;
    }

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
        MaxNativeSpeed: 1.5f)
    {
        StoreLayout = VoiceStoreLayout.FlatStylesWithOnnx,
        StoreFolderName = SupertonicVoiceStore.StylesFolderName,
        OnnxFolderName = SupertonicVoiceInstaller.OnnxFolderName,
        OptCacheOwnerPrefix = "supertonic",
        VoiceFilePatterns = ["*.json"],
        RequiredOnnxAssets = SupertonicVoiceInstaller.RequiredOnnxFiles,
        ValidateEngineAssets = SupertonicVoiceInstaller.IsModelInstalled,
        SupportedLanguages = SupertonicLanguages.All.Select(l => l.Code).ToArray(),
        NativeLicenceName = SupertonicVoiceInstaller.LicenceName,
        NativeLicenceClass = SupertonicVoiceInstaller.LicenceClass,
        UsesEspeakG2p = false,
        SupportsGpuFp32 = true,
        SupportsGpuInt8 = false,
        UsesCpuPercentBaseline = true,
        AutoRequiresBenchmarkForGpu = true,
    };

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
        EstimatedRamMbInt8: 180)
    {
        StoreLayout = VoiceStoreLayout.PerVoiceSubdir,
        StoreFolderName = PiperVoiceInstaller.StoreFolderName,
        OnnxFolderName = PiperVoiceInstaller.StoreFolderName,
        OptCacheOwnerPrefix = "piper",
        VoiceFilePatterns = ["*.onnx"],
        UsesEspeakG2p = true,
        SupportsGpuFp32 = true,
        SupportsGpuInt8 = true,
    };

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
        EstimatedRamMbInt8: 220)
    {
        StoreLayout = VoiceStoreLayout.VoicesSubdir,
        StoreFolderName = KokoroAssets.StoreFolderName,
        OnnxFolderName = KokoroAssets.StoreFolderName,
        OptCacheOwnerPrefix = "kokoro",
        VoiceFilePatterns = ["*.bin"],
        LegacySyntheticMarkers = [KokoroAssets.Fp32ModelFileName, KokoroAssets.Int8ModelFileName],
        AssetStampPaths = [KokoroAssets.LexiconsFolderName],
        ValidateEngineAssets = static modelsRoot => KokoroAssets.HasModelOnDisk(modelsRoot),
        SupportedLanguages = ["en-us", "en-gb", "es", "fr-fr", "hi", "it", "pt-br", "zh", "ja"],
        NativeLicenceName = "Apache-2.0",
        NativeLicenceClass = "apache",
        UsesEspeakG2p = true,
        SupportsGpuFp32 = true,
        SupportsGpuInt8 = false,
    };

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
        EstimatedRamMbInt8: 150)
    {
        StoreLayout = VoiceStoreLayout.VoicesSubdir,
        StoreFolderName = PhononAssets.FolderName,
        OnnxFolderName = PhononAssets.FolderName,
        OptCacheOwnerPrefix = "phonon",
        VoiceFilePatterns = ["*.bin", "*.json"],
        LegacySyntheticMarkers =
        [
            PhononAssets.Int8ModelFileName,
            PhononAssets.Fp32ModelFileName,
            PhononAssets.MimiDecoderFileName,
        ],
        AssetStampPaths =
        [
            PhononAssets.Int8ModelDataFileName,
            PhononAssets.Fp32ModelDataFileName,
            PhononAssets.MimiDecoderDataFileName,
            PhononAssets.TokenizerFileName,
        ],
        ValidateEngineAssets = static modelsRoot => PhononAssets.HasAnyModelAssets(modelsRoot),
        SupportedLanguages = ["en"],
        NativeLicenceName = "Apache-2.0",
        NativeLicenceClass = "apache",
        UsesEspeakG2p = false,
        SupportsGpuFp32 = false,
        SupportsGpuInt8 = false,
    };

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
        EstimatedRamMbFp32: 720,
        EstimatedRamMbInt8: 475,
        DefaultSteps: 8)
    {
        StoreLayout = VoiceStoreLayout.VoicesSubdir,
        StoreFolderName = BlueTtsAssets.FolderName,
        OnnxFolderName = BlueTtsAssets.FolderName,
        OptCacheOwnerPrefix = "bluetts",
        OptCacheExtraOwners = ["bluetts-renikud", "bluetts-cloner"],
        VoiceFilePatterns = ["*.json", "*.bin"],
        LegacySyntheticMarkers =
        [
            BlueTtsAssets.TextEncoderFileName,
            BlueTtsAssets.DurationPredictorFileName,
            BlueTtsAssets.VectorEstimatorInt8FileName,
            BlueTtsAssets.VectorEstimatorFp32FileName,
            BlueTtsAssets.VocoderFileName,
        ],
        AssetStampPaths =
        [
            BlueTtsAssets.TtsConfigFileName,
            BlueTtsAssets.VocabFileName,
            $"{BlueTtsAssets.RenikudFolderName}/{BlueTtsAssets.RenikudInt8FileName}",
            BlueTtsAssets.ReferenceEncoderFileName,
        ],
        ValidateEngineAssets = static modelsRoot => BlueTtsAssets.IsCoreInstalled(modelsRoot),
        SupportedLanguages = BlueTtsAssets.SupportedLanguages,
        NativeLicenceName = "OpenRAIL-M",
        NativeLicenceClass = "openrail-m",
        UsesEspeakG2p = false,
        SupportsGpuFp32 = true,
        SupportsGpuInt8 = true,
    };

    private static readonly EngineDescriptor[] BuiltIn =
        [Supertonic, Piper, Kokoro, Phonon, BlueTts];

    private static readonly object RegistryGate = new();
    private static volatile EngineDescriptor[] _extra = Array.Empty<EngineDescriptor>();

    /// <summary>All built-in descriptors plus any active test-registered descriptors.</summary>
    public static IReadOnlyList<EngineDescriptor> All
    {
        get
        {
            var extra = _extra;
            if (extra.Length == 0) return BuiltIn;
            var combined = new EngineDescriptor[BuiltIn.Length + extra.Length];
            BuiltIn.CopyTo(combined, 0);
            extra.CopyTo(combined, BuiltIn.Length);
            return combined;
        }
    }

    /// <summary>
    /// Register an additional <see cref="EngineDescriptor"/> for testing (e.g. a 6th engine).
    /// Deregisters cleanly on <see cref="IDisposable.Dispose"/>.
    /// </summary>
    public static IDisposable RegisterForTest(EngineDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (string.IsNullOrWhiteSpace(descriptor.Key))
            throw new ArgumentException("Descriptor key must be non-empty.", nameof(descriptor));
        if (descriptor.Engine == VoiceEngine.Unspecified)
            throw new ArgumentException("Descriptor Engine must not be VoiceEngine.Unspecified.", nameof(descriptor));

        string normalizedKey = descriptor.Key.Trim();
        var normalizedDescriptor = string.Equals(descriptor.Key, normalizedKey, StringComparison.Ordinal)
            ? descriptor
            : descriptor with { Key = normalizedKey };

        lock (RegistryGate)
        {
            foreach (var existing in BuiltIn)
                ValidateUnique(existing, normalizedDescriptor, normalizedKey);
            foreach (var existing in _extra)
                ValidateUnique(existing, normalizedDescriptor, normalizedKey);

            var next = new EngineDescriptor[_extra.Length + 1];
            _extra.CopyTo(next, 0);
            next[^1] = normalizedDescriptor;
            _extra = next;
        }

        return new TestRegistration(normalizedDescriptor);

        static void ValidateUnique(EngineDescriptor existing, EngineDescriptor candidate, string key)
        {
            if (string.Equals(existing.Key, key, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"An engine descriptor with key '{key}' is already registered.", nameof(descriptor));
            if (existing.Engine == candidate.Engine)
                throw new ArgumentException($"An engine descriptor for '{candidate.Engine}' is already registered.", nameof(descriptor));
        }
    }

    private sealed class TestRegistration(EngineDescriptor descriptor) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            lock (RegistryGate)
            {
                var current = _extra;
                int idx = Array.FindIndex(current, d => ReferenceEquals(d, descriptor));
                if (idx < 0) return;

                if (current.Length == 1)
                {
                    _extra = Array.Empty<EngineDescriptor>();
                    return;
                }

                var next = new EngineDescriptor[current.Length - 1];
                if (idx > 0) Array.Copy(current, 0, next, 0, idx);
                if (idx < current.Length - 1) Array.Copy(current, idx + 1, next, idx, current.Length - idx - 1);
                _extra = next;
            }
        }
    }

    /// <summary>Try to resolve an engine key (case-insensitive) to its descriptor. Sets <paramref name="descriptor"/> to <c>null!</c> when returning <c>false</c>.</summary>
    public static bool TryGet(string? engineKey, out EngineDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(engineKey))
        {
            descriptor = null!;
            return false;
        }

        string needle = engineKey.Trim();
        foreach (var d in BuiltIn)
        {
            if (string.Equals(d.Key, needle, StringComparison.OrdinalIgnoreCase))
            {
                descriptor = d;
                return true;
            }
        }

        foreach (var d in _extra)
        {
            if (string.Equals(d.Key, needle, StringComparison.OrdinalIgnoreCase))
            {
                descriptor = d;
                return true;
            }
        }

        descriptor = null!;
        return false;
    }

    /// <summary>Return the descriptor for <paramref name="engine"/>, or <c>null</c> if unknown or <see cref="VoiceEngine.Unspecified"/>.</summary>
    public static EngineDescriptor? ForOrNull(VoiceEngine engine)
    {
        if (engine == VoiceEngine.Unspecified)
            return null;

        foreach (var d in BuiltIn)
        {
            if (d.Engine == engine) return d;
        }

        foreach (var d in _extra)
        {
            if (d.Engine == engine) return d;
        }

        return null;
    }

    /// <summary>Return the descriptor for <paramref name="engineKey"/>, or <c>null</c> if unknown/blank.</summary>
    public static EngineDescriptor? ForOrNull(string? engineKey) =>
        TryGet(engineKey, out var desc) ? desc : null;

    /// <summary>Return the descriptor for <paramref name="engine"/>, throwing <see cref="ArgumentOutOfRangeException"/> on unknown or <see cref="VoiceEngine.Unspecified"/>.</summary>
    public static EngineDescriptor For(VoiceEngine engine) =>
        ForOrNull(engine) ?? throw new ArgumentOutOfRangeException(nameof(engine), engine, $"Unknown or unspecified VoiceEngine '{engine}'.");

    /// <summary>Return the descriptor for <paramref name="engineKey"/>, throwing <see cref="ArgumentOutOfRangeException"/> on unknown/blank.</summary>
    public static EngineDescriptor For(string? engineKey) =>
        ForOrNull(engineKey) ?? throw new ArgumentOutOfRangeException(nameof(engineKey), engineKey, $"Unknown engine key '{engineKey}'.");

    /// <summary>Canonical lowercase engine key for <paramref name="engine"/>.</summary>
    public static string KeyFor(VoiceEngine engine) =>
        ForOrNull(engine)?.Key ?? engine.ToString().ToLowerInvariant();

    /// <summary>Parse a canonical engine key into <see cref="VoiceEngine"/> (including dynamically registered test descriptors).</summary>
    public static bool TryParseEngine(string? engineKey, out VoiceEngine engine)
    {
        if (TryGet(engineKey, out var desc))
        {
            engine = desc.Engine;
            return true;
        }

        engine = VoiceEngine.Unspecified;
        return false;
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
