using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Engine.Settings;

/// <summary>
/// Engine-side snapshot of the per-process knobs. Persisted by the Control
/// Panel into <see cref="DataPaths.SettingsFilePath"/> (a JSON file under the
/// portable data root). The launcher writes; the engine reads. Cached by file
/// mtime — every <see cref="EngineSettingsCache.Resolve"/> call does one
/// <c>FileInfo.LastWriteTimeUtc</c> stat (microseconds), and reparses only
/// when the timestamp moves.
///
/// Pre-data-folder installs kept these values in
/// <c>HKCU\SOFTWARE\VibeSuperTonic\Settings</c> with a <c>Version</c> DWORD as
/// the cache key. The reload path falls back to that registry layout when
/// <c>settings.json</c> is missing — covers the window after an upgrade but
/// before the launcher has run its migration.
/// </summary>
internal sealed class EngineSettings
{
    public int    TotalStep           { get; set; } = 8;
    /// <summary>
    /// Supertonic language code used when the SAPI client doesn't tag the text
    /// with a language of its own. A fragment carrying an <c>xml:lang</c> (which
    /// reaches us as <c>SPVSTATE.LangID</c>) overrides this per fragment.
    /// </summary>
    public string Language            { get; set; } = SupertonicLanguages.Default;
    public float  EngineSpeed         { get; set; } = 1.05f;
    public float  DspRate             { get; set; } = 1.0f;
    public string DefaultVoice        { get; set; } = "M1";
    public float  VolumeTrimDb        { get; set; } = 0f;
    public int    MaxChunkChars       { get; set; } = 200;
    public int    MinChunkChars       { get; set; } = 100;
    public int    InterChunkSilenceMs { get; set; } = SettingsSchema.DefaultInterChunkSilenceMs;
    public float  SynthesisSilenceSec { get; set; } = 0.3f;
    public float  RateClampCeiling    { get; set; } = 1.05f;
    public int    OnnxThreads         { get; set; } = 0;
    public int    OnnxInterOpThreads  { get; set; } = 1;
    public bool   UseDirectML         { get; set; } = true;
    /// <summary>
    /// Keep DirectML on battery. Off by default: the CPU path runs several times
    /// faster than real time, and a GPU on a laptop is the difference between an
    /// afternoon and a lunch break. Global only — it is not a per-voice knob, so
    /// <see cref="ResolveFor"/> does not carry it. Same key as the Linux daemon's.
    /// </summary>
    public bool   GpuOnBattery        { get; set; } = false;
    public int    DirectMLDeviceId    { get; set; } = 0;
    /// <summary>
    /// Silence appended after each utterance, in ms. Negative (the default)
    /// scales it to the utterance, 150–700 ms; see <c>SapiEngine.TailPadMs</c>.
    /// Global only. Review item 51.
    /// </summary>
    public int    TailSilenceMs       { get; set; } = -1;

    // --- Schema v9 multilingual & audio parity settings ---
    public bool   AutoDetectLanguage  { get; set; } = false;
    public Dictionary<string, string>? LanguageVoices  { get; set; }
    public Dictionary<string, string>? ScriptLanguages { get; set; }
    public float  PitchSemitones      { get; set; } = 0f;
    public bool?  TrimChunkEdges      { get; set; }
    public bool?  TrimLeadingSilence  { get; set; }
    public TextCleanupOptions? TextCleanup { get; set; }

    public Dictionary<string, VoiceOverride> PerVoice { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Keys this build does not know about, carried through a read/write cycle
    /// unchanged.
    ///
    /// Without it, the deserializer drops unrecognised properties and whichever
    /// host saves last erases everything the other one added — the data folder is
    /// portable by design, so a USB stick, a dual-boot mount or a synced
    /// directory puts the Windows Control Panel and the Linux daemon on the same
    /// <c>settings.json</c>. It also protects a downgrade: an older build no
    /// longer silently strips a newer one's settings.
    ///
    /// <see cref="PerVoice"/> nests this same type, so per-voice overrides
    /// inherit the behaviour.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>Per-voice resolution: <c>PerVoice[id].Knob</c> if set, else <c>this.Knob</c>.</summary>
    public EngineSettings ResolveFor(string voiceId)
    {
        if (string.IsNullOrEmpty(voiceId) || PerVoice is null || PerVoice.Count == 0) return this;
        if (!TryGetVoiceOverride(voiceId, out var pv)) return this;
        return new EngineSettings
        {
            TotalStep           = pv.TotalStep != 0 ? pv.TotalStep : TotalStep,
            Language            = !string.IsNullOrWhiteSpace(pv.Language) ? pv.Language : Language,
            EngineSpeed         = pv.EngineSpeed > 0 ? pv.EngineSpeed : EngineSpeed,
            DspRate             = pv.DspRate > 0 ? pv.DspRate : DspRate,
            DefaultVoice        = pv.DefaultVoice ?? DefaultVoice,
            VolumeTrimDb        = pv.VolumeTrimDb ?? VolumeTrimDb,
            // Tier B: the voice's value only when it names one. A voice entry
            // used to be a whole EngineSettings, whose initialisers supplied
            // MaxChunkChars = 200 for a key the file did not have — so every
            // voice with a Tune-tab preset pinned the Advanced tab's knobs to
            // their defaults (review item 32).
            MaxChunkChars       = pv.MaxChunkChars is > 0 and var mx ? mx : MaxChunkChars,
            MinChunkChars       = pv.MinChunkChars is > 0 and var mn ? mn : MinChunkChars,
            InterChunkSilenceMs = pv.InterChunkSilenceMs is >= 0 and var ic ? ic : InterChunkSilenceMs,
            SynthesisSilenceSec = pv.SynthesisSilenceSec is >= 0 and var ss ? ss : SynthesisSilenceSec,
            RateClampCeiling    = pv.RateClampCeiling is > 0 and var rc ? rc : RateClampCeiling,
            OnnxThreads         = pv.OnnxThreads ?? OnnxThreads,
            OnnxInterOpThreads  = pv.OnnxInterOpThreads is > 0 and var io ? io : OnnxInterOpThreads,
            UseDirectML         = UseDirectML,
            GpuOnBattery        = GpuOnBattery,
            DirectMLDeviceId    = DirectMLDeviceId,
            TailSilenceMs       = TailSilenceMs,
            AutoDetectLanguage  = AutoDetectLanguage,
            LanguageVoices      = LanguageVoices,
            ScriptLanguages     = ScriptLanguages,
            PitchSemitones      = pv.PitchSemitones ?? PitchSemitones,
            TrimChunkEdges      = pv.TrimChunkEdges ?? TrimChunkEdges,
            TrimLeadingSilence  = pv.TrimLeadingSilence ?? TrimLeadingSilence,
            TextCleanup         = TextCleanup,
        };
    }

    private bool TryGetVoiceOverride(string voiceId, out VoiceOverride pv)
    {
        if (PerVoice.TryGetValue(voiceId, out pv!)) return true;
        foreach (var kv in PerVoice)
        {
            if (string.Equals(kv.Key, voiceId, StringComparison.OrdinalIgnoreCase))
            {
                pv = kv.Value;
                return true;
            }
        }
        pv = null!;
        return false;
    }
}

/// <summary>
/// One voice's entry under <c>PerVoice</c>. The Tune-tab (Tier A) knobs keep
/// the shapes they always had; the Advanced-tab (Tier B) knobs are nullable,
/// because a voice that does not name one has not chosen one, and a value type
/// cannot say so. The launcher writes the same shape.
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

    /// <summary>Carried through unchanged; see <see cref="EngineSettings.Extra"/>.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>
    /// A pre-portable registry entry. Its Tier B values are dropped: the Tune
    /// tab that wrote them copied the globals into every voice, so they record
    /// nothing the user chose for that voice.
    /// </summary>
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
    private const string LegacyRegRoot = @"SOFTWARE\VibeSuperTonic\Settings";
    private const string DefaultSub    = "Default";
    private const string PerVoiceSub   = "PerVoice";

    private sealed record CachedState(
        string Path,
        long MtimeTicks,
        bool LoadedFromFile,
        EngineSettings Settings);

    private static readonly object _gate = new();
    private static CachedState? _state;

    /// <summary>
    /// Returns the latest settings, reloading only when <c>settings.json</c>'s
    /// path or mtime has moved (or on first call).
    /// </summary>
    public static EngineSettings Resolve()
    {
        string path = DataPaths.SettingsFilePath;
        long mtimeTicks;
        try { mtimeTicks = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : DateTime.MinValue.Ticks; }
        catch { mtimeTicks = DateTime.MinValue.Ticks; }

        // Single atomic immutable snapshot read: prevents torn (path, mtime, settings)
        // observations across both x86 and x64 hosts.
        var snap = Volatile.Read(ref _state);
        if (snap is not null
            && snap.MtimeTicks == mtimeTicks
            && string.Equals(snap.Path, path, StringComparison.OrdinalIgnoreCase))
            return snap.Settings;

        lock (_gate)
        {
            snap = _state;
            if (snap is not null
                && snap.MtimeTicks == mtimeTicks
                && string.Equals(snap.Path, path, StringComparison.OrdinalIgnoreCase))
                return snap.Settings;

            var loaded = TryLoadFile(path, out bool transientIoError);
            if (loaded is null)
            {
                if (transientIoError)
                {
                    // Transient I/O lock (e.g. anti-virus scan or concurrent replace):
                    // keep current settings AND do NOT advance mtime so the next Speak
                    // retries once the lock clears (#144).
                    if (snap is not null) return snap.Settings;
                    var fallback = ReadFromLegacyRegistry();
                    Volatile.Write(ref _state, new CachedState(path, DateTime.MinValue.Ticks, false, fallback));
                    return fallback;
                }
                if (snap is { LoadedFromFile: true }
                    && string.Equals(snap.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    // A file this process read successfully is now missing or
                    // malformed JSON. Keep the settings in force rather than dropping
                    // every voice to built-in defaults mid-session (review item 66).
                    // Remember the mtime so the broken file is not re-parsed on every Speak.
                    var kept = snap with { MtimeTicks = mtimeTicks };
                    Volatile.Write(ref _state, kept);
                    return kept.Settings;
                }
            }

            var resolved = loaded ?? ReadFromLegacyRegistry();
            var next = new CachedState(path, mtimeTicks, loaded is not null, resolved);
            Volatile.Write(ref _state, next);
            return resolved;
        }
    }

    /// <summary>The parsed file, or null when it is absent or does not parse.</summary>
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

    /// <summary>
    /// Read the pre-portable layout from <c>HKCU\SOFTWARE\VibeSuperTonic\Settings</c>.
    /// Engaged only when the JSON file is missing — used during the upgrade
    /// window before the launcher has run its registry → file migration.
    /// </summary>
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
        // No Language here on purpose: this reader only serves pre-portable
        // installs (settings.json missing), and the registry layout predates
        // multilingual support — the value can never be present.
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
