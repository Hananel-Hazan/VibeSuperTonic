using VibeSuperTonic.Core.Settings;
using Xunit;

namespace VibeSuperTonic.Launcher.Tests;

public sealed class EngineSettingsTests
{
    [Theory]
    [InlineData("preset", "99")]
    [InlineData("preset", "turbo")]
    [InlineData("totalstep", "0")]
    [InlineData("totalstep", "1")]
    [InlineData("totalstep", "25")]
    [InlineData("enginespeed", "0.1")]
    [InlineData("enginespeed", "NaN")]
    [InlineData("dsprate", "5.0")]
    [InlineData("dsprate", "Infinity")]
    [InlineData("volumetrimdb", "-30")]
    [InlineData("volumetrimdb", "20")]
    [InlineData("maxchunkchars", "10")]
    [InlineData("minchunkchars", "-5")]
    [InlineData("interchunksilencems", "-1")]
    [InlineData("synthesissilencesec", "2.5")]
    [InlineData("rateclampceiling", "13")]
    [InlineData("onnxthreads", "-1")]
    [InlineData("onnxthreads", "500")]
    [InlineData("onnxinteropthreads", "0")]
    [InlineData("onnxinteropthreads", "99")]
    [InlineData("directmldeviceid", "-1")]
    [InlineData("tailsilencems", "-5")]
    [InlineData("pitchsemitones", "9.0")]
    [InlineData("language", "xx-invalid")]
    [InlineData("defaultvoice", "Z9")]
    [InlineData("nonexistentkey", "1")]
    public void TryApplySetting_RejectsOutOfRangeOrInvalidValues(string key, string value)
    {
        var s = new EngineSettings();
        bool ok = EngineSettingsRegistry.TryApplySetting(s, key, value, out var err);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Fact]
    public void ValidateAll_refuses_the_whole_list_when_any_value_is_bad()
    {
        Assert.True(EngineSettingsRegistry.ValidateAll(new[] { ("totalstep", "8"), ("onnxthreads", "2") }, out var none));
        Assert.Null(none);
        // A good pair before a bad one: refused as a whole, so --set writes nothing
        // and exits 2 (2026-12-18 Windows VM pass: totalstep=0 exited 1).
        Assert.False(EngineSettingsRegistry.ValidateAll(new[] { ("onnxthreads", "2"), ("totalstep", "0") }, out var err));
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Fact]
    public void TryApplySetting_AcceptsValidBoundaryValues()
    {
        var s = new EngineSettings();
        Assert.True(EngineSettingsRegistry.TryApplySetting(s, "preset", "Quality", out _));
        Assert.Equal(QualityPreset.Quality, s.Preset);
        Assert.Equal(8, s.TotalStep);

        Assert.True(EngineSettingsRegistry.TryApplySetting(s, "totalstep", "16", out _));
        Assert.Equal(16, s.TotalStep);
        Assert.Equal(QualityPreset.Custom, s.Preset);

        Assert.True(EngineSettingsRegistry.TryApplySetting(s, "rateclampceiling", "1.05", out _));
        Assert.Equal(1.05f, s.RateClampCeiling, 3);

        Assert.True(EngineSettingsRegistry.TryApplySetting(s, "onnxthreads", "0", out _));
        Assert.Equal(0, s.OnnxThreads);

        Assert.True(EngineSettingsRegistry.TryApplySetting(s, "tailsilencems", "-1", out _));
        Assert.Equal(-1, s.TailSilenceMs);

        Assert.True(EngineSettingsRegistry.TryApplySetting(s, "pitchsemitones", "-2.5", out _));
        Assert.Equal(-2.5f, s.PitchSemitones!.Value, 3);

        Assert.True(EngineSettingsRegistry.TryApplySetting(s, "pitchsemitones", "0", out _));
        Assert.Null(s.PitchSemitones);

        Assert.True(EngineSettingsRegistry.TryApplySetting(s, "defaultvoice", "f3", out _));
        Assert.Equal("F3", s.DefaultVoice);
    }

    [Fact]
    public void TryLoadStrictFromPath_AndTemporaryChangeRefusal_CatchBrokenJson()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"vst-launcher-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string brokenPath = Path.Combine(tmpDir, "settings.json");
            File.WriteAllText(brokenPath, "{ \"TotalStep\": 8, broken ::: ");

            Assert.True(EngineSettingsRegistry.FileExistsButBroken(brokenPath));
            Assert.False(EngineSettingsRegistry.TryLoadStrictFromPath(brokenPath, out var loaded, out var err));
            Assert.Null(loaded);
            Assert.False(string.IsNullOrWhiteSpace(err));

            Assert.Throws<InvalidDataException>(() =>
                EngineSettingsRegistry.EnsureSettingsFileValidForTemporaryChange(brokenPath));

            string validPath = Path.Combine(tmpDir, "valid.json");
            File.WriteAllText(validPath, "{ \"TotalStep\": 10, \"Language\": \"de\" }");
            Assert.False(EngineSettingsRegistry.FileExistsButBroken(validPath));
            Assert.True(EngineSettingsRegistry.TryLoadStrictFromPath(validPath, out var okSettings, out var okErr));
            Assert.Null(okErr);
            Assert.Equal(10, okSettings!.TotalStep);
            Assert.Equal("de", okSettings.Language);
            EngineSettingsRegistry.EnsureSettingsFileValidForTemporaryChange(validPath);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WindowsMigrations_AndVoiceOverrideInheritance_WorkAsExpected()
    {
        var s = new EngineSettings
        {
            SchemaVersion = 6,
            RateClampCeiling = 1.3f,
            InterChunkSilenceMs = 200,
            MaxChunkChars = 90,
            PerVoice =
            {
                ["M1"] = new VoiceOverride
                {
                    Preset = QualityPreset.Draft,
                    TotalStep = 4,
                    MaxChunkChars = 200,
                    OnnxThreads = 6,
                },
            },
        };

        SettingsSchema.ApplyWindowsMigrations(s, 6);

        Assert.Equal(1.05f, s.RateClampCeiling, 3);
        Assert.Equal(0, s.InterChunkSilenceMs);
        Assert.Null(s.PerVoice["M1"].MaxChunkChars);
        Assert.Null(s.PerVoice["M1"].OnnxThreads);

        var resolved = s.PerVoice["M1"].Over(s);
        Assert.Equal(4, resolved.TotalStep);
        Assert.Equal(90, resolved.MaxChunkChars);
    }

    [Fact]
    public void UpdateOptions_RoundTripsThroughJsonAndDeepClones()
    {
        var original = new EngineSettings
        {
            Updates = new UpdateOptions
            {
                Mode = UpdateModes.Notify,
                CheckIntervalHours = 72,
                IncludePrereleases = true,
                AutoCleanupAfterUpdate = false,
                SkippedVersion = "0.5.0",
            },
        };

        var cloned = original.Clone();
        cloned.Updates!.SkippedVersion = "0.6.0";
        Assert.Equal("0.5.0", original.Updates.SkippedVersion);

        string json = System.Text.Json.JsonSerializer.Serialize(
            original, EngineSettingsJsonContext.Default.EngineSettings);
        var loaded = System.Text.Json.JsonSerializer.Deserialize(
            json, EngineSettingsJsonContext.Default.EngineSettings);

        Assert.NotNull(loaded?.Updates);
        Assert.Equal(UpdateModes.Notify, loaded!.Updates!.EffectiveMode);
        Assert.Equal(72, loaded.Updates.EffectiveIntervalHours);
        Assert.True(loaded.Updates.IncludePrereleases);
        Assert.False(loaded.Updates.AutoCleanupAfterUpdate);
        Assert.Equal("0.5.0", loaded.Updates.SkippedVersion);
    }
}
