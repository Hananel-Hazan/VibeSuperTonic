using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.IO;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Launcher;

internal enum QualityPreset { Draft, Balanced, Quality, HiFi, Custom }

/// <summary>
/// Snapshot of all engine knobs. Persisted as JSON at
/// <see cref="DataPaths.SettingsFilePath"/> (default <c>&lt;BaseDir&gt;\data\settings.json</c>).
/// The engine reads the same file via mtime-based caching.
/// </summary>
internal sealed class EngineSettings : IWindowsMigratableSettings
{
    public QualityPreset Preset { get; set; } = QualityPreset.Quality;
    public int TotalStep { get; set; } = SettingsSchema.DefaultTotalStep;
    public float EngineSpeed { get; set; } = SettingsSchema.WindowsDefaultEngineSpeed;
    public float DspRate { get; set; } = SettingsSchema.DefaultDspRate;
    public string DefaultVoice { get; set; } = SettingsSchema.DefaultVoice;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VoiceId { get; set; }

    [JsonIgnore]
    public string EffectiveVoice => !string.IsNullOrWhiteSpace(VoiceId) ? VoiceId! : DefaultVoice;

    public void SetVoice(string canonicalVoiceId)
    {
        VoiceId = canonicalVoiceId;
        DefaultVoice = VibeSuperTonic.Core.Synthesis.VoiceId.TryParse(canonicalVoiceId, out var parsed)
                       && parsed.Engine == VoiceEngine.Supertonic
                       && !string.IsNullOrWhiteSpace(parsed.Bare)
            ? parsed.Bare
            : canonicalVoiceId;
    }

    /// <summary>
    /// Supertonic language code spoken when the SAPI client doesn't tag the
    /// text itself. Settable globally or per voice. A client that sends SSML
    /// <c>xml:lang</c> overrides it for the tagged fragment.
    /// </summary>
    public string Language { get; set; } = SettingsSchema.DefaultLanguage;
    public float VolumeTrimDb { get; set; } = SettingsSchema.DefaultVolumeTrimDb;

    public int MaxChunkChars { get; set; } = SettingsSchema.DefaultMaxChunkChars;
    public int MinChunkChars { get; set; } = SettingsSchema.DefaultMinChunkChars;
    public int InterChunkSilenceMs { get; set; } = SettingsSchema.DefaultInterChunkSilenceMs;
    public float SynthesisSilenceSec { get; set; } = SettingsSchema.DefaultSynthesisSilenceSec;
    public float RateClampCeiling { get; set; } = SettingsSchema.DefaultRateClampCeiling;
    public int OnnxThreads { get; set; } = SettingsSchema.DefaultOnnxThreads;
    public int OnnxInterOpThreads { get; set; } = SettingsSchema.DefaultOnnxInterOpThreads;
    public bool UseDirectML { get; set; } = WindowsSettingsDefaults.DefaultUseDirectMl;
    /// <summary>
    /// Keep DirectML on battery (default off). Global only: per-voice entries
    /// ignore it, and <see cref="EngineSettingsRegistry.IsEffectivelyGlobal"/>
    /// deliberately does not compare it. Same key as the Linux daemon's.
    /// </summary>
    public bool GpuOnBattery { get; set; } = WindowsSettingsDefaults.DefaultGpuOnBattery;
    public int DirectMLDeviceId { get; set; } = WindowsSettingsDefaults.DefaultDirectMlDeviceId;
    /// <summary>
    /// Silence after each utterance, in ms; negative scales it to the utterance
    /// (150–700 ms). Global only. Same key as the engine's.
    /// </summary>
    public int TailSilenceMs { get; set; } = WindowsSettingsDefaults.DefaultTailSilenceMs;

    // --- Additive schema v9 cross-platform keys (omitted when null) ---
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? AutoDetectLanguage { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? LanguageVoices { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? ScriptLanguages { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? PitchSemitones { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? TrimChunkEdges { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? TrimLeadingSilence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ShortcutsMode { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? MprisEnabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? MprisShowTextSnippet { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TextCleanupOptions? TextCleanup { get; set; }

    // --- Additive schema v10 multi-engine keys (omitted when null) ---
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? MaxResidentModelMb { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? IdleUnloadSeconds { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? MaxOptCacheMb { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Precision { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? CfgScale { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UpdateOptions? Updates { get; set; }

    /// <summary>
    /// Schema version of the on-disk format. Bumped when fields are added or
    /// semantics shift; <see cref="EngineSettingsRegistry.EnsureMigrated"/>
    /// applies behavior changes once per upgrade.
    /// </summary>
    public int SchemaVersion { get; set; } = 0;

    public Dictionary<string, VoiceOverride> PerEngine { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, VoiceOverride> PerVoice { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    IEnumerable<IWindowsMigratableVoiceOverride> IWindowsMigratableSettings.VoiceOverrides => PerVoice.Values;

    void IWindowsMigratableSettings.ClearVoiceOverrides() => PerVoice.Clear();

    /// <summary>
    /// Keys this build does not know about, carried through a read/write cycle
    /// unchanged.
    ///
    /// This one matters more than the engine's copy of it, because the launcher
    /// is the half that <em>writes</em>. Without it the deserializer drops
    /// unrecognised properties and Save() then persists the object it parsed, so
    /// every key the Linux daemon added is erased the next time the user touches
    /// a slider. The data folder is portable by design — a USB stick, a dual-boot
    /// mount, a synced directory — so the two hosts genuinely do share a file.
    ///
    /// <see cref="PerVoice"/> nests this same type, so per-voice overrides
    /// inherit the behaviour.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public void ApplyPreset(QualityPreset p)
    {
        Preset = p;
        switch (p)
        {
            case QualityPreset.Draft:    TotalStep = 4;  EngineSpeed = 1.00f; DspRate = 1.0f; break;
            case QualityPreset.Balanced: TotalStep = 6;  EngineSpeed = 1.00f; DspRate = 1.0f; break;
            case QualityPreset.Quality:  TotalStep = 8;  EngineSpeed = 1.00f; DspRate = 1.0f; break;
            case QualityPreset.HiFi:     TotalStep = 12; EngineSpeed = 1.00f; DspRate = 1.0f; break;
            case QualityPreset.Custom:   /* leave existing values */ break;
        }
    }

    public EngineSettings Clone()
    {
        var c = (EngineSettings)MemberwiseClone();
        c.PerEngine = PerEngine.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        c.PerVoice = PerVoice.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        c.LanguageVoices = LanguageVoices is null ? null : new Dictionary<string, string>(LanguageVoices, StringComparer.OrdinalIgnoreCase);
        c.ScriptLanguages = ScriptLanguages is null ? null : new Dictionary<string, string>(ScriptLanguages, StringComparer.OrdinalIgnoreCase);
        c.TextCleanup = TextCleanup?.Clone();
        c.Updates = Updates?.Clone();
        // Copied rather than shared: the UI clones settings to build an "edited"
        // candidate it may discard, and a shared dictionary would let a discarded
        // edit reach the live object. JsonElement itself is immutable, so a
        // shallow copy of the dictionary is enough.
        c.Extra = Extra is null ? null : new Dictionary<string, JsonElement>(Extra);
        return c;
    }

    /// <summary>
    /// Resolve effective settings for <paramref name="voiceId"/> in canonical order:
    /// Global -&gt; <see cref="PerEngine"/>[engine] -&gt; <see cref="PerVoice"/>[qualified/bare],
    /// filtering out engine-inapplicable knobs via <see cref="SettingsScope.AppliesTo"/>.
    /// </summary>
    public EngineSettings ResolveFor(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return Clone();
        var parsed = Core.Synthesis.VoiceId.Parse(voiceId);
        string engineKey = SettingsScope.EngineNameFor(parsed);
        string voiceKey = SettingsScope.KeyFor(parsed);

        var result = Clone();
        if (PerEngine.TryGetValue(engineKey, out var engOv))
            engOv.ApplyTo(result, engineKey);

        VoiceOverride? voiceOv = null;
        if (PerVoice.TryGetValue(voiceKey, out var exact))
            voiceOv = exact;
        else if (PerVoice.TryGetValue(parsed.ToString(), out var qual))
            voiceOv = qual;
        else if (parsed.Engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified
                 && PerVoice.TryGetValue(parsed.Bare, out var bare))
            voiceOv = bare;

        if (voiceOv is not null)
            voiceOv.ApplyTo(result, engineKey);
        return result;
    }
}

/// <summary>
/// One voice's entry under <c>PerVoice</c>: the Tune-tab (Tier A) knobs, and
/// the Advanced-tab (Tier B) knobs as nullable values that are absent unless
/// something set them for this voice.
///
/// <para>Until 0.3.0 an entry was a whole <see cref="EngineSettings"/>, and the
/// Tune tab filled its Tier B fields with copies of the globals. The engine
/// prefers a voice's value whenever there is one, so every voice with a preset
/// pinned the Advanced tab's knobs at whatever they were when the preset was
/// saved: raising Max chunk chars changed nothing for F1, with nothing on screen
/// to say so (review item 32). Nothing in the window sets Tier B per voice; a
/// hand-edited file still can, and the engine honours it.</para>
/// </summary>
internal sealed class VoiceOverride : IWindowsMigratableVoiceOverride
{
    // Nullable Tier A + Tier B properties so sparse JSON overlays written by Linux
    // or hand-edited files (e.g. {"kokoro": {"Precision": "int8"}}) inherit global
    // DspRate, VolumeTrimDb, TotalStep, and Language instead of stamping defaults.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public QualityPreset? Preset { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? TotalStep { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? EngineSpeed { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? DspRate { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DefaultVoice { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Language { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? VolumeTrimDb { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? MaxChunkChars { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? MinChunkChars { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? InterChunkSilenceMs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? SynthesisSilenceSec { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? RateClampCeiling { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? OnnxThreads { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? OnnxInterOpThreads { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? PitchSemitones { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? TrimChunkEdges { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? TrimLeadingSilence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Precision { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? CfgScale { get; set; }

    // Explicit legacy migration adapter (used only by SettingsSchema.ApplyWindowsMigrations for v0..v7).
    int IWindowsMigratableVoiceOverride.TotalStep { get => TotalStep ?? 6; set => TotalStep = value; }
    float IWindowsMigratableVoiceOverride.EngineSpeed { get => EngineSpeed ?? SettingsSchema.WindowsDefaultEngineSpeed; set => EngineSpeed = value; }
    float IWindowsMigratableVoiceOverride.DspRate { get => DspRate ?? 1.0f; set => DspRate = value; }
    string IWindowsMigratableVoiceOverride.DefaultVoice { get => DefaultVoice ?? "M1"; set => DefaultVoice = value; }
    string IWindowsMigratableVoiceOverride.Language { get => Language ?? SupertonicLanguages.Default; set => Language = value; }
    float IWindowsMigratableVoiceOverride.VolumeTrimDb { get => VolumeTrimDb ?? 0f; set => VolumeTrimDb = value; }

    /// <summary>Carried through unchanged; see <see cref="EngineSettings.Extra"/>.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>The Tier A knobs of <paramref name="s"/>, and no Tier B at all.</summary>
    public static VoiceOverride FromTierA(EngineSettings s) => new()
    {
        Preset = s.Preset, TotalStep = s.TotalStep, EngineSpeed = s.EngineSpeed, DspRate = s.DspRate,
        DefaultVoice = s.DefaultVoice, Language = s.Language, VolumeTrimDb = s.VolumeTrimDb,
        Precision = s.Precision, CfgScale = s.CfgScale,
    };

    /// <summary>
    /// Build a sparse overlay containing ONLY the knobs from <paramref name="edited"/> that
    /// differ from <paramref name="baseline"/> (and apply to <paramref name="engineKey"/>),
    /// so saving a scoped tweak never pins unrelated global defaults onto an engine or voice.
    /// </summary>
    public static VoiceOverride FromDiff(EngineSettings edited, EngineSettings baseline, string engineKey)
    {
        var ov = new VoiceOverride();
        if (SettingsScope.AppliesTo("TotalStep", engineKey))
        {
            if (edited.Preset != baseline.Preset) ov.Preset = edited.Preset;
            if (edited.TotalStep != baseline.TotalStep) ov.TotalStep = edited.TotalStep;
        }
        if (Math.Abs(edited.EngineSpeed - baseline.EngineSpeed) > 0.0001f) ov.EngineSpeed = edited.EngineSpeed;
        if (Math.Abs(edited.DspRate - baseline.DspRate) > 0.0001f) ov.DspRate = edited.DspRate;
        if (SettingsScope.AppliesTo("Language", engineKey)
            && !string.Equals(edited.Language, baseline.Language, StringComparison.OrdinalIgnoreCase))
            ov.Language = edited.Language;
        if (Math.Abs(edited.VolumeTrimDb - baseline.VolumeTrimDb) > 0.0001f) ov.VolumeTrimDb = edited.VolumeTrimDb;
        float basePitch = baseline.PitchSemitones ?? 0f;
        float editPitch = edited.PitchSemitones ?? 0f;
        if (Math.Abs(editPitch - basePitch) > 0.0001f) ov.PitchSemitones = editPitch;
        if (SettingsScope.AppliesTo("Precision", engineKey))
        {
            string editPrec = string.IsNullOrWhiteSpace(edited.Precision) ? EngineCapabilities.PrecisionAuto : edited.Precision;
            string basePrec = string.IsNullOrWhiteSpace(baseline.Precision) ? EngineCapabilities.PrecisionAuto : baseline.Precision;
            if (!string.Equals(editPrec, basePrec, StringComparison.OrdinalIgnoreCase))
                ov.Precision = editPrec;
        }
        if (SettingsScope.AppliesTo("CfgScale", engineKey))
        {
            float editCfg = edited.CfgScale ?? BlueTtsAssets.DefaultCfgScale;
            float baseCfg = baseline.CfgScale ?? BlueTtsAssets.DefaultCfgScale;
            if (Math.Abs(editCfg - baseCfg) > 0.01f)
                ov.CfgScale = editCfg;
        }
        return ov;
    }

    /// <summary>
    /// What this voice resolves to: <paramref name="global"/> with this entry's
    /// non-null knobs on top — the shape the Tune tab shows and edits.
    /// </summary>
    public EngineSettings Over(EngineSettings global)
    {
        var s = global.Clone();
        if (Preset is { } pr) s.Preset = pr;
        if (TotalStep is { } ts) s.TotalStep = ts;
        if (EngineSpeed is > 0 and var es) s.EngineSpeed = es;
        if (DspRate is > 0 and var dr) s.DspRate = dr;
        if (!string.IsNullOrWhiteSpace(DefaultVoice)) s.DefaultVoice = DefaultVoice;
        if (!string.IsNullOrWhiteSpace(Language)) s.Language = Language;
        if (VolumeTrimDb is { } vt) s.VolumeTrimDb = vt;
        if (MaxChunkChars is { } mx) s.MaxChunkChars = mx;
        if (MinChunkChars is { } mn) s.MinChunkChars = mn;
        if (InterChunkSilenceMs is { } ic) s.InterChunkSilenceMs = ic;
        if (SynthesisSilenceSec is { } ss) s.SynthesisSilenceSec = ss;
        if (RateClampCeiling is { } rc) s.RateClampCeiling = rc;
        if (OnnxThreads is { } ot) s.OnnxThreads = ot;
        if (OnnxInterOpThreads is { } io) s.OnnxInterOpThreads = io;
        if (PitchSemitones is { } ps) s.PitchSemitones = ps;
        if (TrimChunkEdges is { } tce) s.TrimChunkEdges = tce;
        if (TrimLeadingSilence is { } tls) s.TrimLeadingSilence = tls;
        if (!string.IsNullOrWhiteSpace(Precision)) s.Precision = Precision;
        if (CfgScale is > 0f and var cfg) s.CfgScale = cfg;
        return s;
    }

    internal void ApplyTo(EngineSettings target, string engineKey)
    {
        if (Preset is { } pr && SettingsScope.AppliesTo("TotalStep", engineKey))
            target.Preset = pr;
        if (TotalStep is > 0 and var ts && SettingsScope.AppliesTo("TotalStep", engineKey))
            target.TotalStep = ts;
        if (EngineSpeed is > 0 and var es) target.EngineSpeed = es;
        if (DspRate is > 0 and var dr) target.DspRate = dr;
        if (!string.IsNullOrWhiteSpace(Language) && SettingsScope.AppliesTo("Language", engineKey))
            target.Language = Language;
        if (VolumeTrimDb is { } vt) target.VolumeTrimDb = vt;
        if (MaxChunkChars is { } mx) target.MaxChunkChars = mx;
        if (MinChunkChars is { } mn) target.MinChunkChars = mn;
        if (InterChunkSilenceMs is { } ic) target.InterChunkSilenceMs = ic;
        if (SynthesisSilenceSec is { } ss) target.SynthesisSilenceSec = ss;
        if (RateClampCeiling is { } rc && SettingsScope.AppliesTo("RateClampCeiling", engineKey))
            target.RateClampCeiling = rc;
        if (OnnxThreads is { } ot) target.OnnxThreads = ot;
        if (OnnxInterOpThreads is { } io) target.OnnxInterOpThreads = io;
        if (PitchSemitones is { } ps) target.PitchSemitones = ps;
        if (TrimChunkEdges is { } tce) target.TrimChunkEdges = tce;
        if (TrimLeadingSilence is { } tls) target.TrimLeadingSilence = tls;
        if (!string.IsNullOrWhiteSpace(Precision) && SettingsScope.AppliesTo("Precision", engineKey))
            target.Precision = Precision;
        if (CfgScale is > 0f and var cfg && SettingsScope.AppliesTo("CfgScale", engineKey))
            target.CfgScale = cfg;
    }

    public VoiceOverride Clone()
    {
        var c = (VoiceOverride)MemberwiseClone();
        c.Extra = Extra is null ? null : new Dictionary<string, JsonElement>(Extra);
        return c;
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(EngineSettings))]
[JsonSerializable(typeof(TextCleanupOptions))]
[JsonSerializable(typeof(UpdateOptions))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class EngineSettingsJsonContext : JsonSerializerContext { }

/// <summary>
/// Read/write portal for the JSON settings file. Name kept for source compat —
/// historically this wrote to the registry; now it writes to
/// <see cref="DataPaths.SettingsFilePath"/>. Save() is atomic (tmp + rename).
/// </summary>
internal static class EngineSettingsRegistry
{
    private const string LegacyRegRoot = @"SOFTWARE\VibeSuperTonic\Settings";
    private const string LegacyDefaultSub = "Default";
    private const string LegacyPerVoiceSub = "PerVoice";
    private const int CurrentSchemaVersion = SettingsSchema.CurrentSchemaVersion;
    private static readonly object _writeGate = new();

    public static EngineSettings Load()
    {
        // No file, or one that does not parse: legacy registry, else built-in defaults.
        return TryLoadFile(DataPaths.SettingsFilePath) ?? ReadFromLegacyRegistry();
    }

    /// <summary>
    /// Loads settings strictly: returns <c>false</c> with a diagnostic message when
    /// <c>settings.json</c> exists on disk but fails to read or parse (#144).
    /// When the file is absent, succeeds with legacy registry values or defaults.
    /// </summary>
    public static bool TryLoadStrict(out EngineSettings? settings, out string? error) =>
        TryLoadStrictFromPath(DataPaths.SettingsFilePath, out settings, out error);

    internal static bool TryLoadStrictFromPath(string path, out EngineSettings? settings, out string? error)
    {
        if (!File.Exists(path))
        {
            settings = ReadFromLegacyRegistry();
            error = null;
            return true;
        }
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var parsed = JsonSerializer.Deserialize(fs, EngineSettingsJsonContext.Default.EngineSettings);
            if (parsed is null)
            {
                settings = null;
                error = $"settings.json deserialized to null: {path}";
                return false;
            }
            NormalizePerVoiceComparer(parsed);
            settings = parsed;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            settings = null;
            error = ex.Message;
            return false;
        }
    }

    private static void NormalizePerVoiceComparer(EngineSettings parsed)
    {
        parsed.PerEngine = parsed.PerEngine is null
            ? new Dictionary<string, VoiceOverride>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, VoiceOverride>(parsed.PerEngine, StringComparer.OrdinalIgnoreCase);
        parsed.PerVoice = parsed.PerVoice is null
            ? new Dictionary<string, VoiceOverride>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, VoiceOverride>(parsed.PerVoice, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The parsed file, or null when it is absent or does not parse.</summary>
    private static EngineSettings? TryLoadFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var parsed = JsonSerializer.Deserialize(fs, EngineSettingsJsonContext.Default.EngineSettings);
            if (parsed is not null) NormalizePerVoiceComparer(parsed);
            return parsed;
        }
        catch { return null; }
    }

    /// <summary>
    /// A settings.json that exists and does not parse: hand-edited into invalid
    /// JSON, or truncated. <see cref="Load"/> answers defaults for it, so anything
    /// that saves what it loaded would replace the user's file with defaults.
    /// </summary>
    internal static bool FileExistsButBroken(string path) => File.Exists(path) && TryLoadFile(path) is null;

    /// <summary>
    /// Before a save replaces a file that does not parse, keep a copy beside it
    /// (settings.json.broken-yyyyMMdd-HHmmss), so a hand edit with one stray
    /// comma is repairable rather than gone.
    /// </summary>
    private static void PreserveIfBroken(string path)
    {
        if (!FileExistsButBroken(path)) return;
        try
        {
            string copy = $"{path}.broken-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
            File.Copy(path, copy, overwrite: true);
            DiagLog.Write($"settings.json did not parse; kept a copy at {copy} before saving.");
        }
        catch (Exception ex) { DiagLog.Write($"settings.json did not parse and could not be copied aside: {ex.Message}"); }
    }

    public static void Save(EngineSettings s)
    {
        // Auto-clean: drop any per-voice entries that exactly match the global default.
        // Without this, a user who clicks Save while in "Per voice: X" mode (without
        // having changed any knob) creates a sticky snapshot — and a later global
        // change (e.g. DspRate 1.0 → 1.4) gets shadowed by that voice's stale 1.0
        // override, with no visible cause. Auto-cleaning keeps "no override" the
        // default state.
        var prunedPerEngine = new Dictionary<string, VoiceOverride>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in s.PerEngine)
        {
            if (!IsEffectivelyGlobal(kv.Value, s)) prunedPerEngine[kv.Key] = kv.Value;
        }
        s.PerEngine = prunedPerEngine;

        var prunedPerVoice = new Dictionary<string, VoiceOverride>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in s.PerVoice)
        {
            string engineKey = SettingsScope.EngineNameFor(VoiceId.Parse(kv.Key));
            var baseline = prunedPerEngine.TryGetValue(engineKey, out var engOv) ? engOv.Over(s) : s;
            if (!IsEffectivelyGlobal(kv.Value, baseline)) prunedPerVoice[kv.Key] = kv.Value;
        }
        s.PerVoice = prunedPerVoice;

        s.SchemaVersion = SettingsSchema.UpgradeSchemaVersion(s.SchemaVersion);

        DataPaths.EnsureExists();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(s, EngineSettingsJsonContext.Default.EngineSettings);
        PreserveIfBroken(DataPaths.SettingsFilePath);
        WriteReplacing(DataPaths.SettingsFilePath, bytes);
    }

    /// <summary>
    /// Write <paramref name="path"/> through a temporary file and a rename, so a
    /// reader sees the old file or the new one and never neither.
    ///
    /// <para>The fallback used to be delete-then-move, for when the rename fails
    /// under an anti-virus scan — and in that window the file did not exist, so
    /// every SAPI client reading it then fell back to the built-in defaults
    /// (review item 66). Now it retries the rename, then tries
    /// <see cref="File.Replace(string, string, string?)"/>, and if both fail it
    /// throws with the old file still in place.</para>
    /// </summary>
    internal static void WriteReplacing(string path, byte[] bytes)
    {
        lock (_writeGate)
        {
            AtomicFile.WriteAllBytes(path, bytes);
        }
    }

    // ------------------------------------------------ crash-tolerant restore
    //
    // Benchmark, Export and Tune all apply temporary settings, speak, and put the
    // user's values back in a finally block. A finally block is not enough: the
    // work happens in a child process, and if THIS process dies (or is killed, or
    // the box loses power) mid-run, the restore never executes and the user is
    // left synthesizing at whatever the dead run applied — silently, in every
    // SAPI client on the machine, until they next open the Tune tab. That is
    // exactly what a crashed Benchmark did in 0.2.7.5: it left settings pinned at
    // Draft/TotalStep=4.
    //
    // So the snapshot is also written to disk before the change, and reconciled
    // on the next launch. Belt and braces: the finally is the fast path, the
    // sidecar is the one that survives a process that never gets to run code
    // again.

    private static string PendingRestorePath => Path.Combine(DataPaths.DataDir, "settings.restore.json");

    /// <summary>
    /// Begins a temporary settings change. Dispose restores the snapshot taken
    /// here and clears the on-disk safety net. Always use with <c>using</c>.
    /// Refuses when <c>settings.json</c> exists on disk but fails to parse so a
    /// temporary run cannot silently replace a broken user file with defaults (#144).
    /// </summary>
    public static SettingsRestoreScope BeginTemporaryChange(IProgress<string>? log = null)
    {
        EnsureSettingsFileValidForTemporaryChange(DataPaths.SettingsFilePath);
        var snapshot = Load();
        try { ArmRestore(snapshot); }
        catch (Exception ex) { log?.Report($"WARNING: could not arm settings recovery: {ex.Message}"); }
        return new SettingsRestoreScope(snapshot, log);
    }

    internal static void EnsureSettingsFileValidForTemporaryChange(string path)
    {
        if (FileExistsButBroken(path))
        {
            throw new InvalidDataException(
                $"settings.json does not parse, so temporary settings cannot be applied safely: {path}. " +
                "Fix the file by hand, or delete it to start from the defaults, then retry.");
        }
    }

    private static void ArmRestore(EngineSettings snapshot)
    {
        DataPaths.EnsureExists();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, EngineSettingsJsonContext.Default.EngineSettings);
        WriteReplacing(PendingRestorePath, bytes);
    }

    internal static void DisarmRestore()
    {
        try { File.Delete(PendingRestorePath); } catch { }
    }

    /// <summary>
    /// Called once at launcher start. If a previous run died holding temporary
    /// settings, puts the user's values back. Returns true (with a human-readable
    /// <paramref name="detail"/>) when it actually recovered something.
    /// </summary>
    public static bool TryReconcilePendingRestore(out string? detail)
    {
        detail = null;
        string path = PendingRestorePath;
        if (!File.Exists(path)) return false;

        EngineSettings? snapshot = null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            snapshot = JsonSerializer.Deserialize(fs, EngineSettingsJsonContext.Default.EngineSettings);
        }
        catch { /* unreadable — treated as nothing to recover, and cleaned up below */ }

        if (snapshot is null) { DisarmRestore(); return false; }
        NormalizePerVoiceComparer(snapshot);

        var current = Load();
        // Nothing to say if the finally already put things back; the sidecar is
        // just stale in that case (a hard kill between Save and Delete).
        bool changed = current.TotalStep != snapshot.TotalStep
                    || current.Preset != snapshot.Preset
                    || Math.Abs(current.DspRate - snapshot.DspRate) > 0.0001f
                    || Math.Abs(current.EngineSpeed - snapshot.EngineSpeed) > 0.0001f
                    || Math.Abs(current.VolumeTrimDb - snapshot.VolumeTrimDb) > 0.0001f
                    || Math.Abs((current.PitchSemitones ?? 0f) - (snapshot.PitchSemitones ?? 0f)) > 0.0001f
                    || current.UseDirectML != snapshot.UseDirectML
                    || !string.Equals(current.EffectiveVoice, snapshot.EffectiveVoice, StringComparison.OrdinalIgnoreCase);

        // Only disarm after Save succeeds so a transient I/O lock preserves the
        // recovery sidecar for the next launch.
        try { Save(snapshot); }
        catch (Exception ex) { detail = $"failed: {ex.Message}"; return true; }
        DisarmRestore();

        if (!changed) return false;
        detail = $"preset {current.Preset}/steps {current.TotalStep} → {snapshot.Preset}/steps {snapshot.TotalStep}";
        return true;
    }

    /// <summary>
    /// True when the per-voice entry has the same effective values as the global
    /// snapshot and carries no unknown extension keys — meaning the override is
    /// doing nothing useful and should be pruned.
    /// </summary>
    internal static bool IsEffectivelyGlobal(VoiceOverride pv, EngineSettings global)
    {
        if (pv.Extra is { Count: > 0 }) return false;

        if (pv.Preset is { } pr && pr != global.Preset) return false;
        if (pv.TotalStep is { } ts && ts != global.TotalStep) return false;
        if (pv.EngineSpeed is { } es && Math.Abs(es - global.EngineSpeed) > 0.0001f) return false;
        if (pv.DspRate is { } dr && Math.Abs(dr - global.DspRate) > 0.0001f) return false;
        if (!string.IsNullOrWhiteSpace(pv.DefaultVoice)
            && !string.Equals(pv.DefaultVoice, global.DefaultVoice, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(pv.Language)
            && !string.Equals(pv.Language, global.Language, StringComparison.OrdinalIgnoreCase))
            return false;
        if (pv.VolumeTrimDb is { } vt && Math.Abs(vt - global.VolumeTrimDb) > 0.0001f) return false;

        if ((pv.MaxChunkChars ?? global.MaxChunkChars) != global.MaxChunkChars) return false;
        if ((pv.MinChunkChars ?? global.MinChunkChars) != global.MinChunkChars) return false;
        if ((pv.InterChunkSilenceMs ?? global.InterChunkSilenceMs) != global.InterChunkSilenceMs) return false;
        if (Math.Abs((pv.SynthesisSilenceSec ?? global.SynthesisSilenceSec) - global.SynthesisSilenceSec) > 0.0001f) return false;
        if (Math.Abs((pv.RateClampCeiling ?? global.RateClampCeiling) - global.RateClampCeiling) > 0.0001f) return false;
        if ((pv.OnnxThreads ?? global.OnnxThreads) != global.OnnxThreads) return false;
        if ((pv.OnnxInterOpThreads ?? global.OnnxInterOpThreads) != global.OnnxInterOpThreads) return false;

        float gPitch = global.PitchSemitones ?? 0f;
        if (Math.Abs((pv.PitchSemitones ?? gPitch) - gPitch) > 0.0001f) return false;

        bool gTrimEdges = global.TrimChunkEdges ?? true;
        if ((pv.TrimChunkEdges ?? gTrimEdges) != gTrimEdges) return false;

        bool gTrimLead = global.TrimLeadingSilence ?? false;
        if ((pv.TrimLeadingSilence ?? gTrimLead) != gTrimLead) return false;

        string gPrec = string.IsNullOrWhiteSpace(global.Precision) ? EngineCapabilities.PrecisionAuto : global.Precision;
        string pvPrec = string.IsNullOrWhiteSpace(pv.Precision) ? gPrec : pv.Precision;
        if (!string.Equals(pvPrec, gPrec, StringComparison.OrdinalIgnoreCase)) return false;

        float gCfg = global.CfgScale ?? BlueTtsAssets.DefaultCfgScale;
        float pvCfg = pv.CfgScale ?? gCfg;
        if (Math.Abs(pvCfg - gCfg) > 0.0001f) return false;

        return true;
    }

    /// <summary>
    /// One-shot per-build migration. Applies pending behavior changes:
    ///   v0 → v1: prune per-voice entries that match global (Save() does this now too).
    ///   v1 → v2: default UseDirectML=true on installs that haven't set it; nuke all
    ///            existing per-voice overrides (legacy stale snapshots).
    ///   v2 → v3: force EngineSpeed=1.0 — the Supertonic model truncates the last
    ///            phoneme above 1.0; we always render at 1.0 and route speedup
    ///            through DSP. Slider is also disabled in the Tune tab.
    ///   v3 → v4: settings now live in <see cref="DataPaths.SettingsFilePath"/>
    ///            (portable JSON file) instead of <c>HKCU\SOFTWARE\VibeSuperTonic\Settings</c>.
    ///            <see cref="Load"/> reads the legacy keys when the file is
    ///            missing; this migration writes them out as JSON, then deletes
    ///            the legacy subtree so the data root is the only source of truth.
    ///   v4 → v5: DSP path swapped from phase vocoder to Sonic (PSOLA). The
    ///            <c>VocoderMode</c> field was removed from the schema; existing
    ///            JSON entries deserialize harmlessly (ignored) and are dropped
    ///            on the next <see cref="Save"/>. Bumping the version triggers
    ///            one such Save here so the user's <c>settings.json</c> sheds
    ///            the stale field without waiting for a Tune-tab edit.
    ///   v5 → v6: <c>Language</c> added. Per-voice snapshots written before this
    ///            build deserialize with the field's default ("en"), which the
    ///            engine can't tell apart from a deliberate choice — so a user
    ///            who then sets the global language to German would find one
    ///            voice stubbornly speaking English with no visible cause.
    ///            Re-stamp every existing per-voice entry with the global value.
    ///   v6 → v7: per-voice entries become <see cref="VoiceOverride"/>, whose
    ///            Tier B knobs are absent unless set. Every entry written before
    ///            this build carries copies of the globals there — the Tune tab
    ///            put them in — so they are dropped, and the Advanced tab's
    ///            values reach every voice again (review item 32). So are the
    ///            per-voice DirectML keys, which the engine never read per voice.
    ///   v7 → v8: the default RateClampCeiling fell from 1.3 to 1.05 in 0.3.0
    ///            (above about 1.1 the model loses the edge words of short
    ///            sentences; spike/short-sentence-edges). Save() has always
    ///            written the global, so every existing file holds 1.3 whether
    ///            or not anyone chose it, and the new default would reach no
    ///            existing install. A stored 1.3 becomes 1.05; any other value
    ///            was a choice and is kept, and so are per-voice values.
    ///   v8 → v9: untouched Windows InterChunkSilenceMs=200 moves to 0 to match
    ///            Linux's 0.3.0 default; Linux-created files missing SchemaVersion
    ///            start at 8 rather than 0 (#145).
    /// Idempotent — re-running is a no-op once SchemaVersion &gt;= CurrentSchemaVersion.
    /// </summary>
    public static void EnsureMigrated()
    {
        DataPaths.EnsureExists();
        string path = DataPaths.SettingsFilePath;
        bool fileExists = File.Exists(path);

        // A file that does not parse is not schema 0. Migrating it would run
        // every step on the defaults Load() answers and save them over the
        // user's file, on every start of the Control Panel (review item 66,
        // the launcher's half). Leave it for the user to repair; the engine
        // keeps its last good settings meanwhile.
        if (fileExists && FileExistsButBroken(path))
        {
            DiagLog.Write($"settings.json does not parse; not migrating it: {path}");
            return;
        }

        string? fileJson = null;
        if (fileExists)
        {
            try { fileJson = File.ReadAllText(path); }
            catch { return; }
        }

        var s = Load();
        int schema = SettingsSchema.ResolveMigrationStartSchema(fileExists, fileJson, s.SchemaVersion);
        if (schema >= CurrentSchemaVersion && fileExists) return;

        SettingsSchema.ApplyWindowsMigrations(s, schema);
        Save(s);

        // Now that the JSON file is the source of truth, remove the legacy
        // registry subtree so the two never disagree. Voice tokens (HKLM) and
        // the CLSID InprocServer32 stay where they are — those are required by
        // the OS for COM activation.
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(LegacyRegRoot, throwOnMissingSubKey: false);
        }
        catch { /* legacy cleanup is best-effort */ }
    }

    public static void ResetToDefaults()
    {
        // "Default" preserves per-voice overrides — historically this wiped
        // them too. Keep parity with prior behavior: nuke everything.
        Save(new EngineSettings());
    }

    public static bool TrySetSingle(string key, string value, out string? error)
    {
        error = null;
        // Refuse rather than save. Load() answers defaults for a file that does
        // not parse, so saving here would write defaults plus this one key and
        // leave every other value the user had only in a .broken-* copy, with
        // exit 0. Measured on Windows 2026-11-20 (round 5c, item 66 step 5).
        string path = DataPaths.SettingsFilePath;
        if (FileExistsButBroken(path))
        {
            error = $"settings.json does not parse, so nothing was changed: {path}. "
                  + "Fix the file by hand, or delete it to start from the defaults, then run --set again.";
            return false;
        }
        var s = Load();
        if (!TryApplySetting(s, key, value, out error)) return false;
        try
        {
            Save(s);
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    /// <summary>
    /// Checks every <c>--set</c> pair against a scratch copy of the defaults, so
    /// nothing is written unless all of them are valid. Measured on Windows
    /// 2026-12-18: <c>--set totalstep=0</c> was refused but exited 1, the code
    /// for a broken file, rather than 2.
    /// </summary>
    internal static bool ValidateAll(IEnumerable<(string Key, string Value)> sets, out string? error)
    {
        var scratch = new EngineSettings();
        foreach (var (key, value) in sets)
        {
            if (!TryApplySetting(scratch, key, value, out error)) return false;
        }
        error = null;
        return true;
    }

    internal static bool TryApplySetting(EngineSettings s, string key, string value, out string? error)
    {
        error = null;
        try
        {
            static bool CheckIntRange(string name, int v, int min, int max, out string? err)
            {
                if (v < min || v > max) { err = $"{name} must be between {min} and {max} (got {v})"; return false; }
                err = null; return true;
            }

            static bool CheckFloatRange(string name, float v, float min, float max, out string? err)
            {
                if (float.IsNaN(v) || float.IsInfinity(v)) { err = $"{name}: that is not a number"; return false; }
                if (v < min || v > max) { err = $"{name} must be between {min.ToString("0.##", CultureInfo.InvariantCulture)} and {max.ToString("0.##", CultureInfo.InvariantCulture)} (got {v.ToString("0.###", CultureInfo.InvariantCulture)})"; return false; }
                err = null; return true;
            }

            switch (key.ToLowerInvariant())
            {
                case "preset":
                    if (!Enum.TryParse<QualityPreset>(value, ignoreCase: true, out var p) || !Enum.IsDefined(p))
                    { error = $"Unknown preset: {value}"; return false; }
                    s.ApplyPreset(p);
                    break;
                case "totalstep":
                {
                    int v = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (!CheckIntRange("TotalStep", v, 2, 24, out error)) return false;
                    s.TotalStep = v; s.Preset = QualityPreset.Custom;
                    break;
                }
                case "enginespeed":
                {
                    float v = float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                    if (!CheckFloatRange("EngineSpeed", v, 0.5f, 2.0f, out error)) return false;
                    s.EngineSpeed = v; s.Preset = QualityPreset.Custom;
                    break;
                }
                case "dsprate":
                {
                    float v = float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                    if (!CheckFloatRange("DspRate", v, 0.5f, 2.0f, out error)) return false;
                    s.DspRate = v;
                    break;
                }
                case "defaultvoice":
                case "voiceid":
                {
                    if (!Voices.IsKnownOrValidVoiceId(value, DataPaths.BaseDir, out string canonical))
                    {
                        error = $"Unknown voice: {value}. Supported: {string.Join(", ", Voices.All.Select(v => v.Id))}, or qualified engine:voice (e.g. kokoro:af_heart, phonon:alba, bluetts:en_us_female_1, piper:he_IL-shaul-phonikud)";
                        return false;
                    }
                    s.SetVoice(canonical);
                    break;
                }
                case "language":
                {
                    // Reject rather than silently coerce: a CLI --set is an explicit
                    // instruction, and "typo'd de-DE quietly became English" is a
                    // worse outcome here than an error the caller can read.
                    string want = value.Trim().ToLowerInvariant();
                    bool knownMulti = want is "na" or "he" or "zh" or "ja" or "en-us" or "en-gb";
                    if (!knownMulti && !SupertonicLanguages.All.Any(l => l.Code == want))
                    {
                        error = $"Unknown language: {value}. Supported: " +
                                string.Join(", ", SupertonicLanguages.All.Select(l => l.Code)) + ", he, zh, ja, en-us, en-gb";
                        return false;
                    }
                    s.Language = want;
                    break;
                }
                case "volumetrimdb":
                {
                    float v = float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                    if (!CheckFloatRange("VolumeTrimDb", v, -24f, 12f, out error)) return false;
                    s.VolumeTrimDb = v;
                    break;
                }
                case "maxchunkchars":
                {
                    int v = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (!CheckIntRange("MaxChunkChars", v, 40, 2000, out error)) return false;
                    s.MaxChunkChars = v;
                    break;
                }
                case "minchunkchars":
                {
                    int v = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (!CheckIntRange("MinChunkChars", v, 0, 2000, out error)) return false;
                    s.MinChunkChars = v;
                    break;
                }
                case "interchunksilencems":
                {
                    int v = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (!CheckIntRange("InterChunkSilenceMs", v, 0, 5000, out error)) return false;
                    s.InterChunkSilenceMs = v;
                    break;
                }
                case "synthesissilencesec":
                {
                    double v = double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                    if (KnobRanges.Check("SynthesisSilenceSec", v) is { } rangeErr)
                    { error = $"SynthesisSilenceSec {rangeErr}"; return false; }
                    s.SynthesisSilenceSec = (float)v;
                    break;
                }
                case "rateclampceiling":
                {
                    double v = double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                    if (KnobRanges.Check("RateClampCeiling", v) is { } rangeErr)
                    { error = $"RateClampCeiling {rangeErr}"; return false; }
                    s.RateClampCeiling = (float)v;
                    break;
                }
                case "onnxthreads":
                {
                    int v = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (!CheckIntRange("OnnxThreads", v, 0, 256, out error)) return false;
                    s.OnnxThreads = v;
                    break;
                }
                case "onnxinteropthreads":
                {
                    int v = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (KnobRanges.Check("OnnxInterOpThreads", v) is { } rangeErr)
                    { error = $"OnnxInterOpThreads {rangeErr}"; return false; }
                    s.OnnxInterOpThreads = v;
                    break;
                }
                case "usedirectml":         s.UseDirectML = bool.Parse(value); break;
                case "gpuonbattery":        s.GpuOnBattery = bool.Parse(value); break;
                case "directmldeviceid":
                {
                    int v = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (!CheckIntRange("DirectMLDeviceId", v, 0, 64, out error)) return false;
                    s.DirectMLDeviceId = v;
                    break;
                }
                case "tailsilencems":
                {
                    int v = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (!CheckIntRange("TailSilenceMs", v, -1, 5000, out error)) return false;
                    s.TailSilenceMs = v;
                    break;
                }
                case "pitchsemitones":
                {
                    double ps = double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                    if (KnobRanges.Check("PitchSemitones", ps) is { } rangeErr)
                    {
                        error = rangeErr;
                        return false;
                    }
                    s.PitchSemitones = Math.Abs(ps) < 0.0001 ? null : (float)ps;
                    break;
                }
                case "trimchunkedges":      s.TrimChunkEdges = bool.Parse(value); break;
                case "trimleadingsilence":  s.TrimLeadingSilence = bool.Parse(value); break;
                case "autodetectlanguage":  s.AutoDetectLanguage = bool.Parse(value); break;
                case "maxresidentmodelmb":
                {
                    int v = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (!CheckIntRange("MaxResidentModelMb", v, 256, 16384, out error)) return false;
                    s.MaxResidentModelMb = v;
                    break;
                }
                case "idleunloadseconds":
                {
                    int v = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (!CheckIntRange("IdleUnloadSeconds", v, 0, 86400, out error)) return false;
                    s.IdleUnloadSeconds = v;
                    break;
                }
                case "maxoptcachemb":
                {
                    int v = int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (!CheckIntRange("MaxOptCacheMb", v, 0, 4096, out error)) return false;
                    s.MaxOptCacheMb = v;
                    break;
                }
                case "precision":
                {
                    string norm = value.Trim().ToLowerInvariant();
                    if (norm is not ("auto" or "int8" or "fp32"))
                    {
                        error = $"Precision must be auto, int8, or fp32 (got {value})";
                        return false;
                    }
                    s.Precision = norm == "auto" ? null : norm;
                    break;
                }
                case "cfgscale":
                {
                    float v = float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                    if (!CheckFloatRange("CfgScale", v, 1.0f, 10.0f, out error)) return false;
                    s.CfgScale = v;
                    break;
                }
                default:               error = $"Unknown key: {key}"; return false;
            }
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    /// <summary>
    /// One-time hydration from <c>HKCU\SOFTWARE\VibeSuperTonic\Settings</c>.
    /// Engaged only when <c>settings.json</c> doesn't exist yet — first run
    /// after upgrading from a pre-portable build.
    /// </summary>
    private static EngineSettings ReadFromLegacyRegistry()
    {
        var s = new EngineSettings();
        try
        {
            using var settings = Registry.CurrentUser.OpenSubKey(LegacyRegRoot);
            if (settings is null) return s;
            using (var def = settings.OpenSubKey(LegacyDefaultSub))
                if (def is not null) ReadInto(s, def);
            using var pv = settings.OpenSubKey(LegacyPerVoiceSub);
            if (pv is not null)
            {
                foreach (var name in pv.GetSubKeyNames())
                {
                    using var voiceKey = pv.OpenSubKey(name);
                    if (voiceKey is null) continue;
                    var perVoice = new EngineSettings();
                    ReadInto(perVoice, voiceKey);
                    // Tier A only: the registry-era Tune tab copied the globals
                    // into every voice's Tier B, exactly as v7 undoes for JSON.
                    s.PerVoice[name] = VoiceOverride.FromTierA(perVoice);
                }
            }
            // Preserve old SchemaVersion so EnsureMigrated knows which steps to apply.
            if (settings.GetValue("SchemaVersion") is int sv) s.SchemaVersion = sv;
        }
        catch { /* fall through with defaults */ }
        return s;
    }

    private static void ReadInto(EngineSettings s, RegistryKey k)
    {
        if (k.GetValue("Preset") is string presetStr && Enum.TryParse<QualityPreset>(presetStr, true, out var p)) s.Preset = p;
        if (k.GetValue("TotalStep") is int ts) s.TotalStep = ts;
        if (k.GetValue("EngineSpeed") is string es) s.EngineSpeed = ParseFloat(es, s.EngineSpeed);
        if (k.GetValue("DspRate") is string dr) s.DspRate = ParseFloat(dr, s.DspRate);
        if (k.GetValue("DefaultVoice") is string dv) s.DefaultVoice = dv;
        if (k.GetValue("VolumeTrimDb") is string vt) s.VolumeTrimDb = ParseFloat(vt, s.VolumeTrimDb);
        if (k.GetValue("MaxChunkChars") is int mxc) s.MaxChunkChars = mxc;
        if (k.GetValue("MinChunkChars") is int mnc) s.MinChunkChars = mnc;
        if (k.GetValue("InterChunkSilenceMs") is int ics) s.InterChunkSilenceMs = ics;
        if (k.GetValue("SynthesisSilenceSec") is string sss) s.SynthesisSilenceSec = ParseFloat(sss, s.SynthesisSilenceSec);
        if (k.GetValue("RateClampCeiling") is string rcc) s.RateClampCeiling = ParseFloat(rcc, s.RateClampCeiling);
        if (k.GetValue("OnnxThreads") is int ot) s.OnnxThreads = ot;
        if (k.GetValue("OnnxInterOpThreads") is int iot) s.OnnxInterOpThreads = iot;
        if (k.GetValue("UseDirectML") is int udm) s.UseDirectML = udm != 0;
        if (k.GetValue("DirectMLDeviceId") is int did) s.DirectMLDeviceId = did;
    }

    private static float ParseFloat(string s, float fallback) =>
        float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
}

/// <summary>
/// Lifetime of a temporary settings change — see
/// <see cref="EngineSettingsRegistry.BeginTemporaryChange"/>. Restores the
/// snapshot on dispose and clears the on-disk recovery record. Idempotent, so a
/// caller that restores early can still dispose safely.
/// </summary>
internal sealed class SettingsRestoreScope : IDisposable
{
    private readonly IProgress<string>? _log;
    private bool _done;

    internal SettingsRestoreScope(EngineSettings snapshot, IProgress<string>? log)
    {
        Snapshot = snapshot;
        _log = log;
    }

    /// <summary>The settings as they were before the temporary change.</summary>
    public EngineSettings Snapshot { get; }

    public void Dispose()
    {
        if (_done) return;
        _done = true;
        try
        {
            EngineSettingsRegistry.Save(Snapshot);
            _log?.Report("Restored prior engine settings.");
        }
        catch (Exception ex)
        {
            _log?.Report($"WARNING: could not restore engine settings: {ex.Message}");
        }
        finally { EngineSettingsRegistry.DisarmRestore(); }
    }
}
