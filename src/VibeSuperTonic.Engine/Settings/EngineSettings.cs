using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Engine.Settings;

/// <summary>
/// Engine-side snapshot of the per-process knobs. Persisted by the Control
/// Panel into <see cref="DataPaths.SettingsFilePath"/> (a JSON file under the
/// portable data root). The launcher writes; the engine reads. Cached by file
/// mtime — every <see cref="EngineSettingsCache.Resolve"/> call does one
/// <c>FileInfo.LastWriteTimeUtc</c> stat (microseconds), and reparses only
/// when the timestamp moves.
///
/// <para>Schema v10 supports cross-platform multi-engine configuration:
/// global defaults, <see cref="PerEngine"/> overlays (keyed by canonical engine
/// name: <c>supertonic</c>, <c>piper</c>, <c>kokoro</c>, <c>phonon</c>,
/// <c>bluetts</c>), and <see cref="PerVoice"/> overlays (bare <c>M1..F5</c> for
/// Supertonic, qualified <c>engine:bare</c> for all other engines).</para>
/// </summary>
internal sealed class EngineSettings
{
    public int    TotalStep           { get; set; } = SettingsSchema.DefaultTotalStep;
    public string Language            { get; set; } = SettingsSchema.DefaultLanguage;
    public float  EngineSpeed         { get; set; } = SettingsSchema.DefaultEngineSpeed;
    public float  DspRate             { get; set; } = SettingsSchema.DefaultDspRate;
    public string DefaultVoice        { get; set; } = SettingsSchema.DefaultVoice;
    public string? VoiceId            { get; set; }
    [JsonIgnore]
    public string EffectiveVoice => !string.IsNullOrWhiteSpace(VoiceId) ? VoiceId! : DefaultVoice;
    public float  VolumeTrimDb        { get; set; } = SettingsSchema.DefaultVolumeTrimDb;
    public int    MaxChunkChars       { get; set; } = SettingsSchema.DefaultMaxChunkChars;
    public int    MinChunkChars       { get; set; } = SettingsSchema.DefaultMinChunkChars;
    public int    InterChunkSilenceMs { get; set; } = SettingsSchema.DefaultInterChunkSilenceMs;
    public float  SynthesisSilenceSec { get; set; } = SettingsSchema.DefaultSynthesisSilenceSec;
    public float  RateClampCeiling    { get; set; } = SettingsSchema.DefaultRateClampCeiling;
    public int    OnnxThreads         { get; set; } = SettingsSchema.DefaultOnnxThreads;
    public int    OnnxInterOpThreads  { get; set; } = SettingsSchema.DefaultOnnxInterOpThreads;
    public bool   UseDirectML         { get; set; } = WindowsSettingsDefaults.DefaultUseDirectMl;
    public bool   GpuOnBattery        { get; set; } = WindowsSettingsDefaults.DefaultGpuOnBattery;
    public int    DirectMLDeviceId    { get; set; } = WindowsSettingsDefaults.DefaultDirectMlDeviceId;
    public int    TailSilenceMs       { get; set; } = WindowsSettingsDefaults.DefaultTailSilenceMs;

    // --- Schema v9 multilingual & audio parity settings ---
    public bool   AutoDetectLanguage  { get; set; } = false;
    public Dictionary<string, string>? LanguageVoices  { get; set; }
    public Dictionary<string, string>? ScriptLanguages { get; set; }
    public float  PitchSemitones      { get; set; } = 0f;
    public bool?  TrimChunkEdges      { get; set; }
    public bool?  TrimLeadingSilence  { get; set; }
    public TextCleanupOptions? TextCleanup { get; set; }

    // --- Schema v10 multi-engine additive settings ---
    public int?    MaxResidentModelMb { get; set; }
    public int?    IdleUnloadSeconds  { get; set; }
    public int?    MaxOptCacheMb      { get; set; }
    public string? Precision          { get; set; } = SettingsSchema.DefaultPrecision;
    public float?  CfgScale           { get; set; } = SettingsSchema.DefaultCfgScale;

    public Dictionary<string, VoiceOverride> PerEngine { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, VoiceOverride> PerVoice  { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>
    /// Resolve effective settings for <paramref name="voiceId"/> in canonical
    /// precedence order: Global -&gt; <see cref="PerEngine"/>[engine] -&gt;
    /// <see cref="PerVoice"/>[qualified/bare]. Engine-inapplicable keys
    /// (per <see cref="SettingsScope.AppliesTo"/>) are filtered out of scoped overlays.
    /// </summary>
    public EngineSettings ResolveFor(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return this;
        var parsed = Core.Synthesis.VoiceId.Parse(voiceId);
        string engineKey = SettingsScope.EngineNameFor(parsed);
        string voiceKey = SettingsScope.KeyFor(parsed);

        VoiceOverride? engOv = null;
        VoiceOverride? voiceOv = null;
        bool hasEngine = PerEngine is { Count: > 0 } && TryGetOverride(PerEngine, engineKey, out engOv);
        bool hasVoice = PerVoice is { Count: > 0 }
            && (TryGetOverride(PerVoice, voiceKey, out voiceOv)
                || TryGetOverride(PerVoice, parsed.ToString(), out voiceOv)
                || (parsed.Engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified
                    && TryGetOverride(PerVoice, parsed.Bare, out voiceOv)));
        if (!hasEngine && !hasVoice) return this;

        var merged = new EngineSettings
        {
            TotalStep           = TotalStep,
            Language            = Language,
            EngineSpeed         = EngineSpeed,
            DspRate             = DspRate,
            DefaultVoice        = DefaultVoice,
            VoiceId             = VoiceId,
            VolumeTrimDb        = VolumeTrimDb,
            MaxChunkChars       = MaxChunkChars,
            MinChunkChars       = MinChunkChars,
            InterChunkSilenceMs = InterChunkSilenceMs,
            SynthesisSilenceSec = SynthesisSilenceSec,
            RateClampCeiling    = RateClampCeiling,
            OnnxThreads         = OnnxThreads,
            OnnxInterOpThreads  = OnnxInterOpThreads,
            UseDirectML         = UseDirectML,
            GpuOnBattery        = GpuOnBattery,
            DirectMLDeviceId    = DirectMLDeviceId,
            TailSilenceMs       = TailSilenceMs,
            AutoDetectLanguage  = AutoDetectLanguage,
            LanguageVoices      = LanguageVoices,
            ScriptLanguages     = ScriptLanguages,
            PitchSemitones      = PitchSemitones,
            TrimChunkEdges      = TrimChunkEdges,
            TrimLeadingSilence  = TrimLeadingSilence,
            TextCleanup         = TextCleanup,
            MaxResidentModelMb  = MaxResidentModelMb,
            IdleUnloadSeconds   = IdleUnloadSeconds,
            MaxOptCacheMb       = MaxOptCacheMb,
            Precision           = Precision,
            CfgScale            = CfgScale,
        };

        if (hasEngine) ApplyOverlay(merged, engOv!, engineKey);
        if (hasVoice) ApplyOverlay(merged, voiceOv!, engineKey);
        return merged;
    }

    private static void ApplyOverlay(EngineSettings target, VoiceOverride pv, string engineKey)
    {
        if (pv.TotalStep != 0 && SettingsScope.AppliesTo("TotalStep", engineKey))
            target.TotalStep = pv.TotalStep;
        if (!string.IsNullOrWhiteSpace(pv.Language) && SettingsScope.AppliesTo("Language", engineKey))
            target.Language = pv.Language;
        if (pv.EngineSpeed > 0)
            target.EngineSpeed = pv.EngineSpeed;
        if (pv.DspRate > 0)
            target.DspRate = pv.DspRate;
        if (pv.VolumeTrimDb is { } vt)
            target.VolumeTrimDb = vt;
        if (pv.MaxChunkChars is > 0 and var mx)
            target.MaxChunkChars = mx;
        if (pv.MinChunkChars is > 0 and var mn)
            target.MinChunkChars = mn;
        if (pv.InterChunkSilenceMs is >= 0 and var ic)
            target.InterChunkSilenceMs = ic;
        if (pv.SynthesisSilenceSec is >= 0 and var ss)
            target.SynthesisSilenceSec = ss;
        if (pv.RateClampCeiling is > 0 and var rc && SettingsScope.AppliesTo("RateClampCeiling", engineKey))
            target.RateClampCeiling = rc;
        if (pv.OnnxThreads is { } ot)
            target.OnnxThreads = ot;
        if (pv.OnnxInterOpThreads is > 0 and var io)
            target.OnnxInterOpThreads = io;
        if (pv.PitchSemitones is { } ps)
            target.PitchSemitones = ps;
        if (pv.TrimChunkEdges is { } tce)
            target.TrimChunkEdges = tce;
        if (pv.TrimLeadingSilence is { } tls)
            target.TrimLeadingSilence = tls;
        if (!string.IsNullOrWhiteSpace(pv.Precision) && SettingsScope.AppliesTo("Precision", engineKey))
            target.Precision = pv.Precision;
        if (pv.CfgScale is > 0 and var cfg && SettingsScope.AppliesTo("CfgScale", engineKey))
            target.CfgScale = cfg;
    }

    private static bool TryGetOverride(Dictionary<string, VoiceOverride> map, string key, out VoiceOverride? ov)
    {
        if (map.TryGetValue(key, out ov) && ov is not null) return true;
        foreach (var kv in map)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value is not null)
            {
                ov = kv.Value;
                return true;
            }
        }
        ov = null;
        return false;
    }
}

/// <summary>
/// One engine or voice entry under <c>PerEngine</c> or <c>PerVoice</c>.
/// </summary>
internal sealed class VoiceOverride
{
    public int     TotalStep           { get; set; }
    public string? Language            { get; set; }
    public float   EngineSpeed         { get; set; }
    public float   DspRate             { get; set; }
    public string? DefaultVoice        { get; set; }
    public float?  VolumeTrimDb        { get; set; }

    public int?    MaxChunkChars       { get; set; }
    public int?    MinChunkChars       { get; set; }
    public int?    InterChunkSilenceMs { get; set; }
    public float?  SynthesisSilenceSec { get; set; }
    public float?  RateClampCeiling    { get; set; }
    public int?    OnnxThreads         { get; set; }
    public int?    OnnxInterOpThreads  { get; set; }
    public float?  PitchSemitones      { get; set; }
    public bool?   TrimChunkEdges      { get; set; }
    public bool?   TrimLeadingSilence  { get; set; }
    public string? Precision           { get; set; }
    public float?  CfgScale            { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public static VoiceOverride FromLegacy(EngineSettings s) => new()
    {
        TotalStep = s.TotalStep, Language = s.Language, EngineSpeed = s.EngineSpeed,
        DspRate = s.DspRate, DefaultVoice = s.DefaultVoice, VolumeTrimDb = s.VolumeTrimDb,
    };
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(EngineSettings))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class EngineSettingsJsonContext : JsonSerializerContext { }

internal static class EngineSettingsCache
{
    internal const string SettingsOverrideEnvVar = "VST_SETTINGS_OVERRIDE";
    private const string LegacyRegRoot = @"SOFTWARE\VibeSuperTonic\Settings";
    private const string DefaultSub    = "Default";
    private const string PerVoiceSub   = "PerVoice";

    private sealed record CachedState(
        string Path,
        long MtimeTicks,
        long Length,
        bool LoadedFromFile,
        EngineSettings Settings);

    private static readonly object _gate = new();
    private static CachedState? _state;

    internal static string ResolveSettingsPath()
    {
        string? overridePath = Environment.GetEnvironmentVariable(SettingsOverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            string trimmed = overridePath.Trim();
            try
            {
                if (File.Exists(trimmed))
                    return Path.GetFullPath(trimmed);
            }
            catch
            {
                if (File.Exists(trimmed))
                    return trimmed;
            }
        }
        return DataPaths.SettingsFilePath;
    }

    internal static void ClearCacheForTest()
    {
        lock (_gate)
        {
            Volatile.Write(ref _state, null);
        }
    }

    public static EngineSettings Resolve()
    {
        string path = ResolveSettingsPath();
        long mtimeTicks = DateTime.MinValue.Ticks;
        long length = -1;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
            {
                mtimeTicks = info.LastWriteTimeUtc.Ticks;
                length = info.Length;
            }
        }
        catch
        {
            mtimeTicks = DateTime.MinValue.Ticks;
            length = -1;
        }

        var snap = Volatile.Read(ref _state);
        if (snap is not null
            && snap.MtimeTicks == mtimeTicks
            && snap.Length == length
            && string.Equals(snap.Path, path, StringComparison.OrdinalIgnoreCase))
            return snap.Settings;

        lock (_gate)
        {
            snap = _state;
            if (snap is not null
                && snap.MtimeTicks == mtimeTicks
                && snap.Length == length
                && string.Equals(snap.Path, path, StringComparison.OrdinalIgnoreCase))
                return snap.Settings;

            var loaded = TryLoadFile(path, out bool transientIoError);
            if (loaded is null)
            {
                if (transientIoError)
                {
                    if (snap is not null) return snap.Settings;
                    var fallback = ReadFromLegacyRegistry();
                    Volatile.Write(ref _state, new CachedState(path, DateTime.MinValue.Ticks, -1, false, fallback));
                    return fallback;
                }
                if (snap is { LoadedFromFile: true }
                    && string.Equals(snap.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    var kept = snap with { MtimeTicks = mtimeTicks, Length = length };
                    Volatile.Write(ref _state, kept);
                    return kept.Settings;
                }
            }

            var resolved = loaded ?? ReadFromLegacyRegistry();
            var next = new CachedState(path, mtimeTicks, length, loaded is not null, resolved);
            Volatile.Write(ref _state, next);
            return resolved;
        }
    }

    private static EngineSettings? TryLoadFile(string path, out bool transientIoError)
    {
        transientIoError = false;
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var parsed = JsonSerializer.Deserialize(fs, EngineSettingsJsonContext.Default.EngineSettings);
            if (parsed is not null)
            {
                parsed.PerEngine = parsed.PerEngine is null
                    ? new Dictionary<string, VoiceOverride>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, VoiceOverride>(parsed.PerEngine, StringComparer.OrdinalIgnoreCase);
                parsed.PerVoice = parsed.PerVoice is null
                    ? new Dictionary<string, VoiceOverride>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, VoiceOverride>(parsed.PerVoice, StringComparer.OrdinalIgnoreCase);
                return parsed;
            }
        }
        catch (IOException) { transientIoError = true; }
        catch (UnauthorizedAccessException) { transientIoError = true; }
        catch { /* malformed JSON — treated as broken */ }
        return null;
    }

    private static EngineSettings ReadFromLegacyRegistry()
    {
        var s = new EngineSettings();
        try
        {
            using var settings = Registry.CurrentUser.OpenSubKey(LegacyRegRoot);
            if (settings is null) return s;
            using (var def = settings.OpenSubKey(DefaultSub))
                if (def is not null) ReadInto(s, def);
            using var pv = settings.OpenSubKey(PerVoiceSub);
            if (pv is not null)
            {
                foreach (var name in pv.GetSubKeyNames())
                {
                    using var voiceKey = pv.OpenSubKey(name);
                    if (voiceKey is null) continue;
                    var perVoice = new EngineSettings();
                    ReadInto(perVoice, voiceKey);
                    s.PerVoice[name] = VoiceOverride.FromLegacy(perVoice);
                }
            }
        }
        catch { /* fall through with defaults */ }
        return s;
    }

    private static void ReadInto(EngineSettings s, RegistryKey k)
    {
        if (k.GetValue("TotalStep")           is int    ts)  s.TotalStep = ts;
        if (k.GetValue("EngineSpeed")         is string es)  s.EngineSpeed = ParseFloat(es, s.EngineSpeed);
        if (k.GetValue("DspRate")             is string dr)  s.DspRate = ParseFloat(dr, s.DspRate);
        if (k.GetValue("DefaultVoice")        is string dv)  s.DefaultVoice = dv;
        if (k.GetValue("VolumeTrimDb")        is string vt)  s.VolumeTrimDb = ParseFloat(vt, s.VolumeTrimDb);
        if (k.GetValue("MaxChunkChars")       is int    mxc) s.MaxChunkChars = mxc;
        if (k.GetValue("MinChunkChars")       is int    mnc) s.MinChunkChars = mnc;
        if (k.GetValue("InterChunkSilenceMs") is int    ics) s.InterChunkSilenceMs = ics;
        if (k.GetValue("SynthesisSilenceSec") is string sss) s.SynthesisSilenceSec = ParseFloat(sss, s.SynthesisSilenceSec);
        if (k.GetValue("RateClampCeiling")    is string rcc) s.RateClampCeiling = ParseFloat(rcc, s.RateClampCeiling);
        if (k.GetValue("OnnxThreads")         is int    ot)  s.OnnxThreads = ot;
        if (k.GetValue("OnnxInterOpThreads")  is int    iot) s.OnnxInterOpThreads = iot;
        if (k.GetValue("UseDirectML")         is int    udm) s.UseDirectML = udm != 0;
        if (k.GetValue("DirectMLDeviceId")    is int    did) s.DirectMLDeviceId = did;
    }

    private static float ParseFloat(string s, float fallback) =>
        float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
}
