using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using VibeSuperTonic.Core.Settings;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Cross-platform Schema v9 foundation and review item #145 regression suite.
/// </summary>
public sealed class SettingsSchemaTests
{
    private sealed class FakeVoiceOverride : IWindowsMigratableVoiceOverride
    {
        public int TotalStep { get; set; } = 6;
        public float EngineSpeed { get; set; } = SettingsSchema.WindowsDefaultEngineSpeed;
        public float DspRate { get; set; } = 1.0f;
        public string DefaultVoice { get; set; } = "M1";
        public string Language { get; set; } = "en";
        public float VolumeTrimDb { get; set; } = 0f;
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
        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    private sealed class FakeWindowsSettings : IWindowsMigratableSettings
    {
        public int TotalStep { get; set; } = 6;
        public float EngineSpeed { get; set; } = SettingsSchema.WindowsDefaultEngineSpeed;
        public float DspRate { get; set; } = 1.0f;
        public string DefaultVoice { get; set; } = "M1";
        public string Language { get; set; } = "en";
        public float VolumeTrimDb { get; set; } = 0f;
        public int MaxChunkChars { get; set; } = 200;
        public int MinChunkChars { get; set; } = 100;
        public int InterChunkSilenceMs { get; set; } = SettingsSchema.DefaultInterChunkSilenceMs;
        public float SynthesisSilenceSec { get; set; } = 0.3f;
        public float RateClampCeiling { get; set; } = 1.05f;
        public int OnnxThreads { get; set; } = 0;
        public int OnnxInterOpThreads { get; set; } = 1;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? PitchSemitones { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? TrimChunkEdges { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? TrimLeadingSilence { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Precision { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? CfgScale { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? AutoDetectLanguage { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? LanguageVoices { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? ScriptLanguages { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ShortcutsMode { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? MprisEnabled { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? MprisShowTextSnippet { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TextCleanupOptions? TextCleanup { get; set; }
        public bool UseDirectML { get; set; } = true;
        public int SchemaVersion { get; set; } = 0;
        public Dictionary<string, FakeVoiceOverride> PerVoice { get; set; } = new();
        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

        [JsonIgnore]
        public IEnumerable<IWindowsMigratableVoiceOverride> VoiceOverrides => PerVoice.Values;

        public void ClearVoiceOverrides() => PerVoice.Clear();
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    [Fact]
    public void Linux_created_json_without_SchemaVersion_migrates_from_8_to_9_without_clobbering_fields()
    {
        // Linux 0.2.8-0.3.1 never wrote SchemaVersion. Loading on Windows used to
        // treat missing SchemaVersion as 0, wiping PerVoice, forcing UseDirectML=true,
        // and overwriting EngineSpeed=1.0 (#145).
        const string linuxJson = """
            {
              "VoiceId": "piper:de_DE-thorsten-high",
              "DefaultVoice": "F2",
              "UseDirectML": false,
              "EngineSpeed": 1.15,
              "PerVoice": {
                "F2": {
                  "TotalStep": 10,
                  "EngineSpeed": 1.25,
                  "DspRate": 1.35,
                  "DefaultVoice": "F2",
                  "Language": "de",
                  "VolumeTrimDb": 2.0
                }
              }
            }
            """;

        var loaded = JsonSerializer.Deserialize<FakeWindowsSettings>(linuxJson, JsonOpts)!;
        int startSchema = SettingsSchema.ResolveMigrationStartSchema(
            fileExists: true,
            fileJson: linuxJson,
            loadedSchemaVersion: loaded.SchemaVersion);

        Assert.Equal(8, startSchema);
        Assert.True(SettingsSchema.ApplyWindowsMigrations(loaded, startSchema));

        Assert.Equal(SettingsSchema.CurrentSchemaVersion, loaded.SchemaVersion);
        Assert.False(loaded.UseDirectML);
        Assert.Equal(1.15f, loaded.EngineSpeed, 3);
        Assert.Single(loaded.PerVoice);
        Assert.Equal(1.25f, loaded.PerVoice["F2"].EngineSpeed, 3);
        Assert.Equal(1.35f, loaded.PerVoice["F2"].DspRate, 3);
    }

    [Fact]
    public void Legacy_registry_SchemaVersion_is_preserved_when_settings_json_is_absent()
    {
        // When settings.json does not exist yet, ReadFromLegacyRegistry populates
        // loaded.SchemaVersion (e.g. 3). EnsureMigrated used to force schema = 0
        // whenever !fileExists (#145), wiping PerVoice and UseDirectML.
        var hydrated = new FakeWindowsSettings
        {
            SchemaVersion = 3,
            UseDirectML = false,
            Language = "fr",
            PerVoice =
            {
                ["M1"] = new FakeVoiceOverride { TotalStep = 12, DspRate = 1.4f },
            },
        };

        int startSchema = SettingsSchema.ResolveMigrationStartSchema(
            fileExists: false,
            fileJson: null,
            loadedSchemaVersion: hydrated.SchemaVersion);

        Assert.Equal(3, startSchema);
        Assert.True(SettingsSchema.ApplyWindowsMigrations(hydrated, startSchema));

        Assert.False(hydrated.UseDirectML);
        Assert.Single(hydrated.PerVoice);
        Assert.Equal("fr", hydrated.PerVoice["M1"].Language); // v5 -> v6 applied cleanly
        Assert.Equal(SettingsSchema.CurrentSchemaVersion, hydrated.SchemaVersion);
    }

    [Fact]
    public void Unknown_Extra_keys_on_PerVoice_survive_IsVoiceOverrideEffectivelyGlobal()
    {
        const string json = """
            {
              "SchemaVersion": 9,
              "TotalStep": 6,
              "EngineSpeed": 1.0,
              "DspRate": 1.0,
              "DefaultVoice": "M1",
              "Language": "en",
              "VolumeTrimDb": 0,
              "PerVoice": {
                "M1": {
                  "TotalStep": 6,
                  "EngineSpeed": 1.0,
                  "DspRate": 1.0,
                  "DefaultVoice": "M1",
                  "Language": "en",
                  "VolumeTrimDb": 0,
                  "FutureLinuxVoiceSetting": "preserve-me"
                },
                "M2": {
                  "TotalStep": 6,
                  "EngineSpeed": 1.0,
                  "DspRate": 1.0,
                  "DefaultVoice": "M1",
                  "Language": "en",
                  "VolumeTrimDb": 0
                }
              }
            }
            """;

        var s = JsonSerializer.Deserialize<FakeWindowsSettings>(json, JsonOpts)!;
        Assert.False(SettingsSchema.IsVoiceOverrideEffectivelyGlobal(s.PerVoice["M1"], s));
        Assert.True(SettingsSchema.IsVoiceOverrideEffectivelyGlobal(s.PerVoice["M2"], s));
    }

    [Fact]
    public void SchemaVersion_11_is_not_downgraded_by_stamp_upgrade_or_migration()
    {
        var jsonObj = (JsonObject)JsonNode.Parse("""{ "SchemaVersion": 11, "Provider": "cpu" }""")!;
        Assert.Equal(11, SettingsSchema.StampSchemaVersion(jsonObj));
        Assert.Equal(11, (int)jsonObj["SchemaVersion"]!);

        Assert.Equal(11, SettingsSchema.UpgradeSchemaVersion(11));

        var win = new FakeWindowsSettings { SchemaVersion = 11, InterChunkSilenceMs = 200 };
        int start = SettingsSchema.ResolveMigrationStartSchema(
            fileExists: true,
            fileJson: """{ "SchemaVersion": 11, "InterChunkSilenceMs": 200 }""",
            loadedSchemaVersion: 11);
        Assert.Equal(11, start);
        Assert.False(SettingsSchema.ApplyWindowsMigrations(win, start));
        Assert.Equal(11, win.SchemaVersion);
        Assert.Equal(200, win.InterChunkSilenceMs);
    }

    [Fact]
    public void Migration_v9_to_v10_is_strictly_additive_and_leaves_all_v9_values_untouched()
    {
        var v9 = new FakeWindowsSettings
        {
            SchemaVersion = 9,
            InterChunkSilenceMs = 200,
            RateClampCeiling = 1.3f,
            UseDirectML = false,
            EngineSpeed = 1.25f,
        };
        Assert.True(SettingsSchema.ApplyWindowsMigrations(v9, effectiveSchema: 9));
        Assert.Equal(10, v9.SchemaVersion);
        Assert.Equal(200, v9.InterChunkSilenceMs);
        Assert.Equal(1.3f, v9.RateClampCeiling, 3);
        Assert.False(v9.UseDirectML);
        Assert.Equal(1.25f, v9.EngineSpeed, 3);
    }

    [Fact]
    public void Migration_v8_to_v10_turns_untouched_InterChunkSilenceMs_200_into_0_and_keeps_custom_values()
    {
        var untouched = new FakeWindowsSettings { SchemaVersion = 8, InterChunkSilenceMs = 200 };
        Assert.True(SettingsSchema.ApplyWindowsMigrations(untouched, effectiveSchema: 8));
        Assert.Equal(0, untouched.InterChunkSilenceMs);
        Assert.Equal(SettingsSchema.CurrentSchemaVersion, untouched.SchemaVersion);

        var chosen = new FakeWindowsSettings { SchemaVersion = 8, InterChunkSilenceMs = 350 };
        Assert.True(SettingsSchema.ApplyWindowsMigrations(chosen, effectiveSchema: 8));
        Assert.Equal(350, chosen.InterChunkSilenceMs);
        Assert.Equal(SettingsSchema.CurrentSchemaVersion, chosen.SchemaVersion);
    }

    [Fact]
    public void Windows_defaults_keep_EngineSpeed_1_0_and_InterChunkSilenceMs_0()
    {
        var fresh = new FakeWindowsSettings();
        Assert.Equal(1.0f, fresh.EngineSpeed);
        Assert.Equal(0, fresh.InterChunkSilenceMs);
    }

    [Fact]
    public void TextCleanupOptions_preserves_unknown_nested_extension_keys()
    {
        const string json = """
            {
              "SchemaVersion": 9,
              "TextCleanup": {
                "Enabled": true,
                "Urls": "domain",
                "UrlLabel": "website",
                "FutureNestedRule": "keep"
              }
            }
            """;

        var parsed = JsonSerializer.Deserialize<FakeWindowsSettings>(json, JsonOpts)!;
        Assert.NotNull(parsed.TextCleanup);
        Assert.Equal("domain", parsed.TextCleanup!.Urls);
        Assert.Equal("website", parsed.TextCleanup.UrlLabel);
        Assert.NotNull(parsed.TextCleanup.Extra);
        Assert.True(parsed.TextCleanup.Extra!.ContainsKey("FutureNestedRule"));

        string roundTripped = JsonSerializer.Serialize(parsed, JsonOpts);
        var reparsed = (JsonObject)JsonNode.Parse(roundTripped)!;
        Assert.Equal("keep", (string)reparsed["TextCleanup"]!["FutureNestedRule"]!);
    }

    [Fact]
    public void IsVoiceOverrideEffectivelyGlobal_detects_v10_CfgScale_and_Precision_differences()
    {
        var global = new FakeWindowsSettings
        {
            SchemaVersion = 10,
            Precision = "int8",
            CfgScale = 4.0f,
        };

        var cfgDiff = new FakeVoiceOverride
        {
            Precision = "int8",
            CfgScale = 4.5f,
        };
        Assert.False(SettingsSchema.IsVoiceOverrideEffectivelyGlobal(cfgDiff, global));

        var precDiff = new FakeVoiceOverride
        {
            Precision = "fp32",
            CfgScale = 4.0f,
        };
        Assert.False(SettingsSchema.IsVoiceOverrideEffectivelyGlobal(precDiff, global));
    }

    [Fact]
    public void IsVoiceOverrideEffectivelyGlobal_returns_true_when_Precision_and_CfgScale_match_global()
    {
        var autoGlobal = new FakeWindowsSettings
        {
            SchemaVersion = 10,
            Precision = "auto",
            CfgScale = 4.0f,
        };

        Assert.True(SettingsSchema.IsVoiceOverrideEffectivelyGlobal(
            new FakeVoiceOverride { Precision = null, CfgScale = 4.0f }, autoGlobal));
        Assert.True(SettingsSchema.IsVoiceOverrideEffectivelyGlobal(
            new FakeVoiceOverride { Precision = "", CfgScale = null }, autoGlobal));
        Assert.True(SettingsSchema.IsVoiceOverrideEffectivelyGlobal(
            new FakeVoiceOverride { Precision = "auto", CfgScale = 4.0f }, autoGlobal));

        var nullGlobal = new FakeWindowsSettings
        {
            SchemaVersion = 10,
            Precision = null,
            CfgScale = null,
        };
        Assert.True(SettingsSchema.IsVoiceOverrideEffectivelyGlobal(
            new FakeVoiceOverride { Precision = "auto", CfgScale = null }, nullGlobal));
    }

    [Fact]
    public void Migration_v9_to_v10_preserves_Precision_and_CfgScale_on_global_and_overrides()
    {
        var v9 = new FakeWindowsSettings
        {
            SchemaVersion = 9,
            Precision = "int8",
            CfgScale = 3.5f,
            PerVoice =
            {
                ["bluetts:noa"] = new FakeVoiceOverride
                {
                    DefaultVoice = "noa",
                    Precision = "fp32",
                    CfgScale = 4.25f,
                },
            },
        };

        Assert.True(SettingsSchema.ApplyWindowsMigrations(v9, effectiveSchema: 9));
        Assert.Equal(SettingsSchema.CurrentSchemaVersion, v9.SchemaVersion);
        Assert.Equal("int8", v9.Precision);
        Assert.Equal(3.5f, v9.CfgScale!.Value, 3);
        Assert.Equal("fp32", v9.PerVoice["bluetts:noa"].Precision);
        Assert.Equal(4.25f, v9.PerVoice["bluetts:noa"].CfgScale!.Value, 3);
    }
}
