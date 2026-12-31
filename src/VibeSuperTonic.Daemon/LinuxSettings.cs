using System.Text.Json;
using System.Text.Json.Serialization;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// The subset of <c>settings.json</c> the Linux daemon applies. Unknown keys
/// survive a read/write cycle untouched via <see cref="Extra"/>.
/// </summary>
public sealed class LinuxSettings
{
    public string DefaultVoice { get; set; } = SettingsSchema.DefaultVoice;

    /// <summary>
    /// Engine-qualified default voice (e.g. <c>piper:de_DE-thorsten-high</c>).
    /// Supersedes <see cref="DefaultVoice"/> when non-empty.
    /// </summary>
    public string VoiceId { get; set; } = "";
    public string Language { get; set; } = SettingsSchema.DefaultLanguage;
    public int TotalStep { get; set; } = SettingsSchema.DefaultTotalStep;
    public float EngineSpeed { get; set; } = SettingsSchema.DefaultEngineSpeed;
    public float DspRate { get; set; } = SettingsSchema.DefaultDspRate;
    public float VolumeTrimDb { get; set; } = SettingsSchema.DefaultVolumeTrimDb;
    public float RateClampCeiling { get; set; } = SettingsSchema.DefaultRateClampCeiling;
    public float SynthesisSilenceSec { get; set; } = SettingsSchema.DefaultSynthesisSilenceSec;
    public int MaxChunkChars { get; set; } = SettingsSchema.DefaultMaxChunkChars;
    public int MinChunkChars { get; set; } = SettingsSchema.DefaultMinChunkChars;

    /// <summary>Silence between consecutive sentences in milliseconds.</summary>
    public int InterChunkSilenceMs { get; set; } = SettingsSchema.DefaultInterChunkSilenceMs;

    /// <summary>Read CLIPBOARD when the PRIMARY selection is stale. Off by default.</summary>
    public bool ClipboardFallback { get; set; }

    /// <summary>Press Ctrl+C via portal when the Wayland selection has not changed. Off by default.</summary>
    public bool AutoCopy { get; set; }

    /// <summary>Percentage of logical processors ORT inference may use (default 20).</summary>
    public int MaxCpuPercent { get; set; } = SettingsSchema.DefaultMaxCpuPercent;

    /// <summary>Threads ORT may use to run independent operators concurrently (default 1).</summary>
    public int OnnxInterOpThreads { get; set; } = SettingsSchema.DefaultOnnxInterOpThreads;

    /// <summary>Execution provider preference: <c>auto</c>, <c>cpu</c>, or <c>gpu</c>.</summary>
    public string Provider { get; set; } = SettingsSchema.DefaultProvider;

    /// <summary>Allow GPU execution while running on battery. Off by default.</summary>
    public bool GpuOnBattery { get; set; }

    // --- Schema v9 multilingual, audio parity, controls & text cleanup settings ---
    public bool AutoDetectLanguage { get; set; }
    public Dictionary<string, string>? LanguageVoices { get; set; }
    public Dictionary<string, string>? ScriptLanguages { get; set; }
    public float PitchSemitones { get; set; } = SettingsSchema.DefaultPitchSemitones;
    public bool TrimChunkEdges { get; set; } = SettingsSchema.DefaultTrimChunkEdges;
    public bool? TrimLeadingSilence { get; set; }
    public string ShortcutsMode { get; set; } = "auto";
    public bool MprisEnabled { get; set; } = true;
    public bool MprisShowTextSnippet { get; set; }
    public bool EarconsEnabled { get; set; }
    public TextCleanupOptions? TextCleanup { get; set; }

    // --- Schema v10 multi-engine memory, cache & precision settings ---
    public int MaxResidentModelMb { get; set; } = SettingsSchema.DefaultMaxResidentModelMb;
    public int IdleUnloadSeconds { get; set; } = SettingsSchema.DefaultIdleUnloadSeconds;
    public int MaxOptCacheMb { get; set; } = SettingsSchema.DefaultMaxOptCacheMb;
    public string Precision { get; set; } = SettingsSchema.DefaultPrecision;
    public float CfgScale { get; set; } = SettingsSchema.DefaultCfgScale;
    public UpdateOptions? Updates { get; set; }

    /// <summary>
    /// Unknown keys (including Windows-only settings) preserved across read/write cycles.
    /// Source generation must stay in metadata mode so extension data is not dropped.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

[JsonSourceGenerationOptions(ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(LinuxSettings))]
[JsonSerializable(typeof(PronunciationsConfig))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(TextCleanupOptions))]
[JsonSerializable(typeof(UpdateOptions))]
internal partial class HostConfigJsonContext : JsonSerializerContext { }

internal static class SettingsJsonOptions
{
    public static JsonSerializerOptions Default => HostConfigJsonContext.Default.Options;
}
