using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;

namespace VibeSuperTonic.Core.Settings;

/// <summary>
/// Shared schema v10 constants, additive option models, and cross-platform
/// migration primitives for <c>data/settings.json</c>.
///
/// <para><b>Why this lives in Core.</b> Both the Linux UI (<c>SettingsFile</c>)
/// and the Windows Control Panel (<c>Launcher/EngineSettings</c>) write the same
/// portable <c>settings.json</c>. Before v9, Linux never wrote
/// <c>SchemaVersion</c>, so a Linux-created <c>settings.json</c> deserialised as
/// <c>SchemaVersion = 0</c> on Windows — triggering legacy v0→v3 migrations that
/// wiped <c>PerVoice</c>, forced <c>UseDirectML = true</c>, and overwrote
/// <c>EngineSpeed</c> (review item 145).</para>
///
/// <para><b>v9 → v10 is strictly additive:</b> introduces multi-engine keys
/// (<c>MaxResidentModelMb</c>, <c>IdleUnloadSeconds</c>, <c>MaxOptCacheMb</c>,
/// <c>Precision</c>, <c>CfgScale</c>) without mutating any existing v9 field.</para>
/// </summary>
public static class SettingsSchema
{
    /// <summary>Current on-disk <c>settings.json</c> schema version.</summary>
    public const int CurrentSchemaVersion = 10;

    /// <summary>
    /// Baseline schema assumed for an existing <c>settings.json</c> that omits
    /// <c>SchemaVersion</c>. Every Windows JSON file since v4 wrote an explicit
    /// <c>SchemaVersion</c>, so an existing JSON file without one was written by
    /// Linux (0.2.8–0.3.1) or created by hand and must migrate from <c>8 → 9</c>,
    /// never <c>0 → 9</c>.
    /// </summary>
    public const int UnstampedJsonSchemaVersion = 8;

    /// <summary>Windows default <c>EngineSpeed</c> since schema v3.</summary>
    public const float WindowsDefaultEngineSpeed = 1.0f;

    // --- Canonical cross-platform defaults (shared by Linux HostConfig & Windows Engine/Launcher) ---

    public const string DefaultVoice = "M1";
    public const string DefaultLanguage = SupertonicLanguages.Default;
    public const int DefaultTotalStep = 8;
    public const float DefaultEngineSpeed = 1.05f;
    public const float DefaultDspRate = 1.0f;
    public const float DefaultVolumeTrimDb = 0f;
    public const int DefaultMaxChunkChars = 200;
    public const int DefaultMinChunkChars = 100;
    public const float DefaultSynthesisSilenceSec = 0.3f;
    public const float DefaultRateClampCeiling = SpeechRate.DefaultCeiling;
    public const float DefaultPitchSemitones = 0f;
    public const bool DefaultTrimChunkEdges = true;
    public const bool DefaultTrimLeadingSilence = false;
    public const int DefaultMaxCpuPercent = CpuBudget.DefaultMaxCpuPercent;
    public const int DefaultOnnxThreads = CpuBudget.Auto;
    public const int DefaultOnnxInterOpThreads = CpuBudget.DefaultInterOp;
    public const string DefaultProvider = ProviderPreference.Auto;
    public const int DefaultMaxResidentModelMb64 = 2560;
    public const int DefaultMaxResidentModelMb32 = 750;
    public static int DefaultMaxResidentModelMb =>
        Environment.Is64BitProcess ? DefaultMaxResidentModelMb64 : DefaultMaxResidentModelMb32;
    public const int DefaultIdleUnloadSeconds = 300;
    public const int DefaultMaxOptCacheMb = 1536;
    public const string DefaultPrecision = EngineCapabilities.PrecisionAuto;
    public const float DefaultCfgScale = BlueTtsAssets.DefaultCfgScale;

    /// <summary>Cross-platform default <c>InterChunkSilenceMs</c> since schema v9 (Linux since 0.3.0).</summary>
    public const int DefaultInterChunkSilenceMs = 0;

    /// <summary>Legacy untouched Windows <c>InterChunkSilenceMs</c> default prior to schema v9.</summary>
    public const int LegacyWindowsInterChunkSilenceMs = 200;

    // --- Canonical JSON property names ---

    public const string SchemaVersionKey = "SchemaVersion";
    public const string AutoDetectLanguageKey = "AutoDetectLanguage";
    public const string LanguageVoicesKey = "LanguageVoices";
    public const string ScriptLanguagesKey = "ScriptLanguages";
    public const string PitchSemitonesKey = "PitchSemitones";
    public const string TrimChunkEdgesKey = "TrimChunkEdges";
    public const string TrimLeadingSilenceKey = "TrimLeadingSilence";
    public const string ShortcutsModeKey = "ShortcutsMode";
    public const string MprisEnabledKey = "MprisEnabled";
    public const string MprisShowTextSnippetKey = "MprisShowTextSnippet";
    public const string TextCleanupKey = "TextCleanup";

    // --- Schema v10 multi-engine additive keys ---

    public const string MaxResidentModelMbKey = "MaxResidentModelMb";
    public const string IdleUnloadSecondsKey = "IdleUnloadSeconds";
    public const string MaxOptCacheMbKey = "MaxOptCacheMb";
    public const string PrecisionKey = "Precision";
    public const string CfgScaleKey = "CfgScale";
    public const string UpdatesKey = "Updates";

    /// <summary>Valid values for <see cref="ShortcutsModeKey"/>.</summary>
    public static readonly string[] ShortcutsModes = ["auto", "portal", "desktop", "off"];

    private static readonly JsonDocumentOptions LenientJson = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly string[] LegacyV7PerVoiceExtraKeys =
    [
        "UseDirectML", "DirectMLDeviceId", "GpuOnBattery", "SchemaVersion", "PerVoice",
    ];

    /// <summary>
    /// Stamp <c>SchemaVersion</c> on a JSON settings tree to at least
    /// <see cref="CurrentSchemaVersion"/>, without downgrading a higher version
    /// written by a newer release.
    /// </summary>
    public static int StampSchemaVersion(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);

        bool hadExplicit = TryReadExplicitSchemaVersion(root, out int existing, out string? existingKey);
        if (existingKey is not null && !string.Equals(existingKey, SchemaVersionKey, StringComparison.Ordinal))
            root.Remove(existingKey);

        int stamped = hadExplicit && existing > CurrentSchemaVersion
            ? existing
            : CurrentSchemaVersion;
        root[SchemaVersionKey] = stamped;
        return stamped;
    }

    /// <summary>
    /// Return the higher of <paramref name="current"/> and <see cref="CurrentSchemaVersion"/>
    /// so saving never downgrades a file written by a newer release.
    /// </summary>
    public static int UpgradeSchemaVersion(int current) =>
        current > CurrentSchemaVersion ? current : CurrentSchemaVersion;

    /// <summary>
    /// Inspect <paramref name="root"/> for an explicit integer <c>SchemaVersion</c>
    /// property (matched case-insensitively).
    /// </summary>
    public static bool TryReadExplicitSchemaVersion(JsonObject root, out int schemaVersion) =>
        TryReadExplicitSchemaVersion(root, out schemaVersion, out _);

    private static bool TryReadExplicitSchemaVersion(JsonObject root, out int schemaVersion, out string? matchedKey)
    {
        ArgumentNullException.ThrowIfNull(root);

        foreach (var (key, value) in root)
        {
            if (!string.Equals(key, SchemaVersionKey, StringComparison.OrdinalIgnoreCase))
                continue;

            matchedKey = key;
            if (value is not null && TryParseSchemaInt(value, out schemaVersion))
                return true;

            schemaVersion = 0;
            return false;
        }

        matchedKey = null;
        schemaVersion = 0;
        return false;
    }

    private static bool TryParseSchemaInt(JsonNode node, out int result)
    {
        switch (node.GetValueKind())
        {
            case JsonValueKind.Number:
                return int.TryParse(
                    node.ToJsonString(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out result);
            case JsonValueKind.String:
                return int.TryParse(
                    node.GetValue<string>(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out result);
            default:
                result = 0;
                return false;
        }
    }

    /// <summary>
    /// Effective schema version of an existing <c>settings.json</c> object: its
    /// explicit <c>SchemaVersion</c> when present, or
    /// <see cref="UnstampedJsonSchemaVersion"/> (<c>8</c>) when absent.
    /// </summary>
    public static int EffectiveFileSchemaVersion(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        return TryReadExplicitSchemaVersion(root, out int explicitVersion)
            ? explicitVersion
            : UnstampedJsonSchemaVersion;
    }

    /// <summary>
    /// Effective schema version of an existing <c>settings.json</c> payload.
    /// Returns <see cref="UnstampedJsonSchemaVersion"/> (<c>8</c>) when the root
    /// JSON object omits <c>SchemaVersion</c>.
    /// </summary>
    public static int EffectiveFileSchemaVersion(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return UnstampedJsonSchemaVersion;

        if (JsonNode.Parse(json, documentOptions: LenientJson) is not JsonObject root)
            throw new InvalidDataException("settings.json root is not a JSON object.");

        return EffectiveFileSchemaVersion(root);
    }

    /// <summary>
    /// Starting schema version for <c>EnsureMigrated</c>:
    /// <list type="bullet">
    ///   <item>When <paramref name="fileExists"/> is true, inspects <paramref name="fileJson"/> so a
    ///   Linux-created file missing <c>SchemaVersion</c> starts at <c>8</c> rather than <c>0</c>.</item>
    ///   <item>When <paramref name="fileExists"/> is false, preserves <paramref name="loadedSchemaVersion"/>
    ///   hydrated from the legacy Windows registry instead of discarding it to <c>0</c> (review item 145).</item>
    /// </list>
    /// </summary>
    public static int ResolveMigrationStartSchema(bool fileExists, string? fileJson, int loadedSchemaVersion) =>
        fileExists ? EffectiveFileSchemaVersion(fileJson ?? "") : loadedSchemaVersion;

    /// <summary>
    /// True when a per-voice override carries no differences from <paramref name="global"/>
    /// and no unknown extension keys in <see cref="IWindowsMigratableVoiceOverride.Extra"/>.
    /// </summary>
    public static bool IsVoiceOverrideEffectivelyGlobal(
        IWindowsMigratableVoiceOverride pv,
        IWindowsMigratableSettings global)
    {
        ArgumentNullException.ThrowIfNull(pv);
        ArgumentNullException.ThrowIfNull(global);

        if (pv.Extra is { Count: > 0 }) return false;

        float gPitch = global.PitchSemitones ?? 0f;
        float pvPitch = pv.PitchSemitones ?? gPitch;
        if (Math.Abs(pvPitch - gPitch) > 0.0001f) return false;

        bool gTrimEdges = global.TrimChunkEdges ?? true;
        if ((pv.TrimChunkEdges ?? gTrimEdges) != gTrimEdges) return false;

        bool gTrimLead = global.TrimLeadingSilence ?? false;
        if ((pv.TrimLeadingSilence ?? gTrimLead) != gTrimLead) return false;

        string gPrec = string.IsNullOrWhiteSpace(global.Precision)
            ? EngineCapabilities.PrecisionAuto
            : global.Precision.Trim();
        string pvPrec = string.IsNullOrWhiteSpace(pv.Precision)
            ? gPrec
            : pv.Precision.Trim();
        if (!string.Equals(pvPrec, gPrec, StringComparison.OrdinalIgnoreCase)) return false;

        float gCfg = global.CfgScale ?? BlueTtsAssets.DefaultCfgScale;
        float pvCfg = pv.CfgScale ?? gCfg;
        if (Math.Abs(pvCfg - gCfg) > 0.0001f) return false;

        return pv.TotalStep == global.TotalStep
            && Math.Abs(pv.EngineSpeed - global.EngineSpeed) <= 0.0001f
            && Math.Abs(pv.DspRate - global.DspRate) <= 0.0001f
            && pv.DefaultVoice == global.DefaultVoice
            && pv.Language == global.Language
            && Math.Abs(pv.VolumeTrimDb - global.VolumeTrimDb) <= 0.0001f
            && (pv.MaxChunkChars ?? global.MaxChunkChars) == global.MaxChunkChars
            && (pv.MinChunkChars ?? global.MinChunkChars) == global.MinChunkChars
            && (pv.InterChunkSilenceMs ?? global.InterChunkSilenceMs) == global.InterChunkSilenceMs
            && Math.Abs((pv.SynthesisSilenceSec ?? global.SynthesisSilenceSec) - global.SynthesisSilenceSec) <= 0.0001f
            && Math.Abs((pv.RateClampCeiling ?? global.RateClampCeiling) - global.RateClampCeiling) <= 0.0001f
            && (pv.OnnxThreads ?? global.OnnxThreads) == global.OnnxThreads
            && (pv.OnnxInterOpThreads ?? global.OnnxInterOpThreads) == global.OnnxInterOpThreads;
    }

    /// <summary>
    /// Apply Windows schema migrations from <paramref name="effectiveSchema"/> up to
    /// <see cref="CurrentSchemaVersion"/>, preserving higher versions untouched.
    /// </summary>
    /// <returns>True when migrations were applied; false when already at or above <see cref="CurrentSchemaVersion"/>.</returns>
    public static bool ApplyWindowsMigrations(IWindowsMigratableSettings settings, int effectiveSchema)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (effectiveSchema >= CurrentSchemaVersion)
        {
            settings.SchemaVersion = UpgradeSchemaVersion(Math.Max(settings.SchemaVersion, effectiveSchema));
            return false;
        }

        if (effectiveSchema < 2)
        {
            settings.UseDirectML = true;
            settings.ClearVoiceOverrides();
        }
        if (effectiveSchema < 3)
        {
            settings.EngineSpeed = WindowsDefaultEngineSpeed;
            foreach (var pv in settings.VoiceOverrides)
                pv.EngineSpeed = WindowsDefaultEngineSpeed;
        }
        if (effectiveSchema < 6)
        {
            foreach (var pv in settings.VoiceOverrides)
                pv.Language = settings.Language;
        }
        if (effectiveSchema < 7)
        {
            foreach (var pv in settings.VoiceOverrides)
            {
                pv.MaxChunkChars = null;
                pv.MinChunkChars = null;
                pv.InterChunkSilenceMs = null;
                pv.SynthesisSilenceSec = null;
                pv.RateClampCeiling = null;
                pv.OnnxThreads = null;
                pv.OnnxInterOpThreads = null;
                if (pv.Extra is not null)
                {
                    foreach (string k in LegacyV7PerVoiceExtraKeys)
                        pv.Extra.Remove(k);
                    if (pv.Extra.Count == 0) pv.Extra = null;
                }
            }
        }
        if (effectiveSchema < 8 && Math.Abs(settings.RateClampCeiling - 1.3f) < 0.001f)
        {
            settings.RateClampCeiling = 1.05f;
        }
        if (effectiveSchema < 9 && settings.InterChunkSilenceMs == LegacyWindowsInterChunkSilenceMs)
        {
            settings.InterChunkSilenceMs = DefaultInterChunkSilenceMs;
        }

        settings.SchemaVersion = UpgradeSchemaVersion(settings.SchemaVersion);
        return true;
    }
}

/// <summary>
/// Options under <c>settings.json → TextCleanup</c> for smart speech text
/// cleanup (URLs, Markdown, fenced code blocks, emails, dividers, hashes/paths,
/// citations, emojis/ligatures, and code identifiers).
///
/// <para>Carries <see cref="Extra"/> (<c>[JsonExtensionData]</c>) so unknown
/// nested keys added by newer builds survive read/write cycles on older hosts.</para>
/// </summary>
public sealed class TextCleanupOptions
{
    public bool Enabled { get; set; } = true;

    public string CodeBlocks { get; set; } = "label";
    public string CodeBlockLabel { get; set; } = "code block";

    public bool TimestampsAndQuotes { get; set; } = false;
    public bool Markdown { get; set; } = true;

    public string Urls { get; set; } = "label";
    public string UrlLabel { get; set; } = "URL link";

    public string Emails { get; set; } = "label";
    public string EmailLabel { get; set; } = "email address";

    public bool Dividers { get; set; } = true;

    public string HashesAndPaths { get; set; } = "short";
    public string UuidLabel { get; set; } = "ID";
    public string HashLabel { get; set; } = "hash";

    public bool Citations { get; set; } = false;
    public bool EmojisAndLigatures { get; set; } = true;
    public bool SplitIdentifiers { get; set; } = false;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public TextCleanupOptions Clone()
    {
        var copy = (TextCleanupOptions)MemberwiseClone();
        copy.Extra = Extra is null ? null : new Dictionary<string, JsonElement>(Extra);
        return copy;
    }
}

/// <summary>Valid values for <see cref="UpdateOptions.Mode"/>.</summary>
public static class UpdateModes
{
    /// <summary>Never check in the background; manual checks only.</summary>
    public const string Off = "off";

    /// <summary>Check GitHub automatically on schedule and ask before updating (default).</summary>
    public const string Notify = "notify";

    /// <summary>
    /// Check GitHub automatically and, for self-updatable installs (AppImage),
    /// download, verify, apply, and restart when idle.
    /// </summary>
    public const string Auto = "auto";

    public static readonly string[] All = [Off, Notify, Auto];

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Notify;
        string trimmed = raw.Trim().ToLowerInvariant();
        return trimmed is Off or Notify or Auto ? trimmed : Notify;
    }
}

/// <summary>
/// Options under <c>settings.json → Updates</c> controlling GitHub release checks,
/// update behaviour, and automatic post-update file hygiene.
///
/// <para>Carries <see cref="Extra"/> (<c>[JsonExtensionData]</c>) so unknown nested
/// keys added by newer builds survive read/write cycles on older hosts.</para>
/// </summary>
public sealed class UpdateOptions
{
    public const int DefaultCheckIntervalHours = 24;
    public const int MinCheckIntervalHours = 1;
    public const int MaxCheckIntervalHours = 720;

    public string Mode { get; set; } = UpdateModes.Notify;
    public int CheckIntervalHours { get; set; } = DefaultCheckIntervalHours;
    public bool IncludePrereleases { get; set; }
    public bool AutoCleanupAfterUpdate { get; set; } = true;
    public bool KeepRollbackBackup { get; set; }
    public string? SkippedVersion { get; set; }
    public string? Repository { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public int EffectiveIntervalHours =>
        Math.Clamp(CheckIntervalHours <= 0 ? DefaultCheckIntervalHours : CheckIntervalHours,
            MinCheckIntervalHours, MaxCheckIntervalHours);

    public string EffectiveMode => UpdateModes.Normalize(Mode);

    public UpdateOptions Clone()
    {
        var copy = (UpdateOptions)MemberwiseClone();
        copy.Extra = Extra is null ? null : new Dictionary<string, JsonElement>(Extra);
        return copy;
    }
}

/// <summary>Adapter surface for <see cref="SettingsSchema.IsVoiceOverrideEffectivelyGlobal"/> and <see cref="SettingsSchema.ApplyWindowsMigrations"/>.</summary>
public interface IWindowsMigratableVoiceOverride
{
    int TotalStep { get; set; }
    float EngineSpeed { get; set; }
    float DspRate { get; set; }
    string DefaultVoice { get; set; }
    string Language { get; set; }
    float VolumeTrimDb { get; set; }
    int? MaxChunkChars { get; set; }
    int? MinChunkChars { get; set; }
    int? InterChunkSilenceMs { get; set; }
    float? SynthesisSilenceSec { get; set; }
    float? RateClampCeiling { get; set; }
    int? OnnxThreads { get; set; }
    int? OnnxInterOpThreads { get; set; }
    float? PitchSemitones { get; set; }
    bool? TrimChunkEdges { get; set; }
    bool? TrimLeadingSilence { get; set; }
    string? Precision { get; set; }
    float? CfgScale { get; set; }
    Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>Adapter surface for <see cref="SettingsSchema.ApplyWindowsMigrations"/>.</summary>
public interface IWindowsMigratableSettings
{
    int TotalStep { get; set; }
    float EngineSpeed { get; set; }
    float DspRate { get; set; }
    string DefaultVoice { get; set; }
    string Language { get; set; }
    float VolumeTrimDb { get; set; }
    int MaxChunkChars { get; set; }
    int MinChunkChars { get; set; }
    int InterChunkSilenceMs { get; set; }
    float SynthesisSilenceSec { get; set; }
    float RateClampCeiling { get; set; }
    int OnnxThreads { get; set; }
    int OnnxInterOpThreads { get; set; }
    float? PitchSemitones { get; set; }
    bool? TrimChunkEdges { get; set; }
    bool? TrimLeadingSilence { get; set; }
    string? Precision { get; set; }
    float? CfgScale { get; set; }
    bool UseDirectML { get; set; }
    int SchemaVersion { get; set; }
    IEnumerable<IWindowsMigratableVoiceOverride> VoiceOverrides { get; }
    void ClearVoiceOverrides();
}
