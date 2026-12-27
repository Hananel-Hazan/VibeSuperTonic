using System.Text.Json;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Launcher.Integrity;
using Xunit;

namespace VibeSuperTonic.Launcher.Tests;

public sealed class MultiEngineLauncherTests
{
    [Fact]
    public void SchemaV10_PerEngineAndQualifiedPerVoice_ResolveInOrderAndFilterByCapability()
    {
        var s = new EngineSettings
        {
            TotalStep = 6,
            DspRate = 1.0f,
            Precision = "fp32",
            CfgScale = 3.0f,
            PerEngine =
            {
                ["kokoro"] = new VoiceOverride
                {
                    TotalStep = 14, // inapplicable to Kokoro — must be filtered out
                    DspRate = 1.15f,
                    Precision = "int8",
                },
                ["bluetts"] = new VoiceOverride
                {
                    TotalStep = 10,
                    CfgScale = 4.2f,
                    Precision = "int8",
                },
            },
            PerVoice =
            {
                ["kokoro:af_heart"] = new VoiceOverride
                {
                    DspRate = 1.25f,
                    VolumeTrimDb = -2f,
                },
                ["bluetts:en_us_female_1"] = new VoiceOverride
                {
                    TotalStep = 12,
                    CfgScale = 3.6f,
                },
            },
        };

        var kokoroResolved = s.ResolveFor("kokoro:af_heart");
        Assert.Equal(6, kokoroResolved.TotalStep); // filtered out from PerEngine["kokoro"]
        Assert.Equal(1.25f, kokoroResolved.DspRate, 3);
        Assert.Equal("int8", kokoroResolved.Precision);
        Assert.Equal(-2f, kokoroResolved.VolumeTrimDb, 3);

        var blueResolved = s.ResolveFor("bluetts:en_us_female_1");
        Assert.Equal(12, blueResolved.TotalStep);
        Assert.Equal(3.6f, blueResolved.CfgScale!.Value, 3);
        Assert.Equal("int8", blueResolved.Precision);
    }

    [Theory]
    [InlineData("maxresidentmodelmb", "1024")]
    [InlineData("idleunloadseconds", "180")]
    [InlineData("maxoptcachemb", "256")]
    [InlineData("precision", "int8")]
    [InlineData("precision", "fp32")]
    [InlineData("precision", "auto")]
    [InlineData("cfgscale", "3.5")]
    [InlineData("defaultvoice", "kokoro:af_heart")]
    [InlineData("defaultvoice", "phonon:alba")]
    [InlineData("defaultvoice", "bluetts:en_us_female_1")]
    [InlineData("defaultvoice", "piper:he_IL-shaul-phonikud")]
    [InlineData("language", "he")]
    [InlineData("language", "zh")]
    [InlineData("language", "ja")]
    public void TryApplySetting_AcceptsSchemaV10KeysAndQualifiedVoices(string key, string value)
    {
        var s = new EngineSettings();
        bool ok = EngineSettingsRegistry.TryApplySetting(s, key, value, out var err);
        Assert.True(ok, err);
        Assert.Null(err);
    }

    [Theory]
    [InlineData("maxresidentmodelmb", "100")]
    [InlineData("idleunloadseconds", "-1")]
    [InlineData("maxoptcachemb", "99999")]
    [InlineData("precision", "fp16")]
    [InlineData("cfgscale", "0.5")]
    [InlineData("cfgscale", "15.0")]
    [InlineData("defaultvoice", "kokoro:../escape")]
    [InlineData("defaultvoice", "supertonic:Z9")]
    public void TryApplySetting_RejectsInvalidSchemaV10Values(string key, string value)
    {
        var s = new EngineSettings();
        bool ok = EngineSettingsRegistry.TryApplySetting(s, key, value, out var err);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Fact]
    public void VoicesDiscoverInstalled_MapsAllEnginesWithExactLcidsAndSampleRates()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"vst-launcher-voices-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string models = Path.Combine(tmp, "models");

            // 1. Kokoro EN-US, EN-GB, ZH, JA
            Directory.CreateDirectory(Path.Combine(models, "kokoro", "voices"));
            File.WriteAllBytes(Path.Combine(models, "kokoro", "model_quantized.onnx"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "kokoro", "voices", "af_heart.bin"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "kokoro", "voices", "bf_emma.bin"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "kokoro", "voices", "zf_xiaobei.bin"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "kokoro", "voices", "jf_alpha.bin"), new byte[] { 1 });

            // 2. Phonon English
            Directory.CreateDirectory(Path.Combine(models, "phonon", "voices"));
            File.WriteAllBytes(Path.Combine(models, "phonon", "model_int8.onnx"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "phonon", "model_int8.onnx_data"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "phonon", "mimi_decoder.onnx"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "phonon", "mimi_decoder.onnx_data"), new byte[] { 1 });
            File.WriteAllText(Path.Combine(models, "phonon", "tokenizer.json"), "{}");
            File.WriteAllBytes(Path.Combine(models, "phonon", "voices", "alba.bin"), new byte[] { 1 });

            // 3. Phonikud-Piper Hebrew (pure C# — must include Hebrew 40D; espeak voice must be skipped on Windows)
            Directory.CreateDirectory(Path.Combine(models, "phonikud"));
            File.WriteAllBytes(Path.Combine(models, "phonikud", "phonikud-1.0.int8.onnx"), new byte[] { 1 });
            File.WriteAllText(Path.Combine(models, "phonikud", "tokenizer.json"), "{}");

            string heDir = Path.Combine(models, "piper", "he_IL-shaul-phonikud");
            Directory.CreateDirectory(heDir);
            File.WriteAllBytes(Path.Combine(heDir, "he_IL-shaul-phonikud.onnx"), new byte[] { 1 });
            File.WriteAllText(Path.Combine(heDir, "he_IL-shaul-phonikud.onnx.json"),
                """{"audio":{"sample_rate":22050},"phoneme_type":"phonikud","phoneme_id_map":{"_":[0],"^":[1],"$":[2]}}""");

            string espeakDir = Path.Combine(models, "piper", "en_US-lessac-medium");
            Directory.CreateDirectory(espeakDir);
            File.WriteAllBytes(Path.Combine(espeakDir, "en_US-lessac-medium.onnx"), new byte[] { 1 });
            File.WriteAllText(Path.Combine(espeakDir, "en_US-lessac-medium.onnx.json"),
                """{"audio":{"sample_rate":22050},"espeak":{"voice":"en-us"},"phoneme_type":"espeak","phoneme_id_map":{"_":[0],"^":[1],"$":[2]}}""");

            // 4. BlueTTS V3 + Hebrew RenikudPlus pack
            Directory.CreateDirectory(Path.Combine(models, "bluetts", "voices"));
            Directory.CreateDirectory(Path.Combine(models, "bluetts", "polyg2p_data"));
            Directory.CreateDirectory(Path.Combine(models, "bluetts", "renikud"));
            File.WriteAllBytes(Path.Combine(models, "bluetts", "duration_predictor_style.onnx"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "bluetts", "text_encoder.onnx"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "bluetts", "vector_estimator.int8.onnx"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "bluetts", "vocoder.onnx"), new byte[] { 1 });
            File.WriteAllText(Path.Combine(models, "bluetts", "tts.json"), "{}");
            File.WriteAllText(Path.Combine(models, "bluetts", "vocab.json"), "{}");
            File.WriteAllBytes(Path.Combine(models, "bluetts", "polyg2p_data", "en.lex"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "bluetts", "polyg2p_data", "en.g2p"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "bluetts", "polyg2p_data", "en-large.g2p"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(models, "bluetts", "renikud", "model_int8.onnx"), new byte[] { 1 });
            File.WriteAllText(Path.Combine(models, "bluetts", "voices", "en_us_female_1.json"), "{}");

            var found = Voices.DiscoverInstalled(tmp);

            // Must NOT include espeak-backed Piper voice on Windows pure-MIT ZIP.
            Assert.DoesNotContain(found, v => v.Id == "en_US-lessac-medium");

            var he = Assert.Single(found, v => v.QualifiedId == "piper:he_IL-shaul-phonikud");
            Assert.Equal("40D", he.PrimaryHexLcid);
            Assert.Equal("VibeSuperTonic_piper_he_IL-shaul-phonikud", he.TokenName);
            Assert.Equal(22_050, he.SampleRate);

            Assert.Equal("409", Assert.Single(found, v => v.QualifiedId == "kokoro:af_heart").PrimaryHexLcid);
            Assert.Equal("809", Assert.Single(found, v => v.QualifiedId == "kokoro:bf_emma").PrimaryHexLcid);
            Assert.Equal("804", Assert.Single(found, v => v.QualifiedId == "kokoro:zf_xiaobei").PrimaryHexLcid);
            Assert.Equal("411", Assert.Single(found, v => v.QualifiedId == "kokoro:jf_alpha").PrimaryHexLcid);

            var ph = Assert.Single(found, v => v.QualifiedId == "phonon:alba");
            Assert.Equal("409", ph.PrimaryHexLcid);
            Assert.Equal(24_000, ph.SampleRate);

            var bt = Assert.Single(found, v => v.QualifiedId == "bluetts:en_us_female_1");
            Assert.Contains("40D", bt.LanguageSemicolonList);
            Assert.Contains("409", bt.LanguageSemicolonList);
            Assert.Equal(44_100, bt.SampleRate);

            // Non-Supertonic engines must satisfy ModelsCheck + VoiceStylesCheck WITHOUT Supertonic OpenRAIL-M.
            var state = new Registration.State(
                BaseDir: tmp,
                X64ComHostPath: Path.Combine(tmp, "engine", "x64", "VibeSuperTonic.Engine.comhost.dll"),
                X86ComHostPath: Path.Combine(tmp, "engine", "x86", "VibeSuperTonic.Engine.comhost.dll"),
                X86ComHostExists: false,
                X64RuntimeInstalled: true,
                X86RuntimeInstalled: false,
                X86Available: false,
                TokensComplete: true,
                ClsidX64Correct: true,
                ClsidX86Correct: true,
                BaseDirRecorded: true,
                X86TokensPresent: false,
                ClsidX86Registered: false,
                ExpectedVoiceCount: found.Count);

            Assert.True(Checks.ModelsCheck(state).Ok);
            Assert.True(Checks.VoiceStylesCheck(state).Ok);
            // BlueTTS is installed but polyg2p.dll is missing -> BlueTtsPolyg2pCheck must flag error!
            Assert.False(Checks.BlueTtsPolyg2pCheck(state).Ok);

            Directory.CreateDirectory(Path.Combine(tmp, "engine", "x64"));
            File.WriteAllBytes(Path.Combine(tmp, "engine", "x64", "polyg2p.dll"), new byte[] { 0x4D, 0x5A });
            Assert.True(Checks.BlueTtsPolyg2pCheck(state).Ok);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SettingsJsonRoundTrip_PreservesPerEngineAndV10Fields()
    {
        var original = new EngineSettings
        {
            MaxResidentModelMb = 2048,
            IdleUnloadSeconds = 120,
            MaxOptCacheMb = 256,
            Precision = "int8",
            CfgScale = 3.5f,
            PerEngine =
            {
                ["kokoro"] = new VoiceOverride { DspRate = 1.2f, Precision = "int8" },
            },
        };

        string json = JsonSerializer.Serialize(original, EngineSettingsJsonContext.Default.EngineSettings);
        var roundTripped = JsonSerializer.Deserialize(json, EngineSettingsJsonContext.Default.EngineSettings);
        Assert.NotNull(roundTripped);
        Assert.Equal(2048, roundTripped!.MaxResidentModelMb);
        Assert.Equal(120, roundTripped.IdleUnloadSeconds);
        Assert.Equal(256, roundTripped.MaxOptCacheMb);
        Assert.Equal("int8", roundTripped.Precision);
        Assert.Equal(3.5f, roundTripped.CfgScale!.Value, 3);
        Assert.True(roundTripped.PerEngine.ContainsKey("kokoro"));
        Assert.Equal("int8", roundTripped.PerEngine["kokoro"].Precision);
    }

    [Fact]
    public void SparsePerEngineOverlay_InheritsGlobalDspRateAndVolumeAndStaysSparseOnRoundTrip()
    {
        const string sparseJson = """
            {
              "SchemaVersion": 10,
              "DspRate": 1.45,
              "VolumeTrimDb": -3.0,
              "Language": "he",
              "PerEngine": {
                "kokoro": {
                  "Precision": "int8"
                }
              }
            }
            """;

        var loaded = JsonSerializer.Deserialize(sparseJson, EngineSettingsJsonContext.Default.EngineSettings);
        Assert.NotNull(loaded);

        var kokoroOv = loaded!.PerEngine["kokoro"];
        Assert.Null(kokoroOv.DspRate);
        Assert.Null(kokoroOv.VolumeTrimDb);
        Assert.Null(kokoroOv.TotalStep);
        Assert.Null(kokoroOv.Language);
        Assert.Equal("int8", kokoroOv.Precision);
        Assert.False(EngineSettingsRegistry.IsEffectivelyGlobal(kokoroOv, loaded));

        // Resolving Kokoro must inherit global DspRate and VolumeTrimDb rather than resetting them to 1.0 / 0.
        var resolved = loaded.ResolveFor("kokoro:af_heart");
        Assert.Equal(1.45f, resolved.DspRate, 3);
        Assert.Equal(-3.0f, resolved.VolumeTrimDb, 3);
        Assert.Equal("int8", resolved.Precision);

        // Re-serializing must stay sparse (no fabricated DspRate/TotalStep/VolumeTrimDb stamped onto PerEngine["kokoro"]).
        string reserialized = JsonSerializer.Serialize(loaded, EngineSettingsJsonContext.Default.EngineSettings);
        using var doc = JsonDocument.Parse(reserialized);
        var kokoroNode = doc.RootElement.GetProperty("PerEngine").GetProperty("kokoro");
        Assert.Equal("int8", kokoroNode.GetProperty("Precision").GetString());
        Assert.False(kokoroNode.TryGetProperty("DspRate", out _));
        Assert.False(kokoroNode.TryGetProperty("VolumeTrimDb", out _));
        Assert.False(kokoroNode.TryGetProperty("TotalStep", out _));
    }

    [Fact]
    public void VoiceOverride_FromDiff_CanOverrideNonDefaultGlobalPrecisionAndCfgScaleBackToDefaults()
    {
        var global = new EngineSettings
        {
            Precision = "fp32",
            CfgScale = 4.2f,
            DspRate = 1.25f,
        };

        // User edits PerEngine["bluetts"] back to default auto precision and 4.0 CFG scale.
        var edited = global.Clone();
        edited.Precision = null; // UI maps "auto" -> null
        edited.CfgScale = null;  // UI maps DefaultCfgScale (4.0) -> null

        var diff = VoiceOverride.FromDiff(edited, global, "bluetts");
        Assert.Equal(EngineCapabilities.PrecisionAuto, diff.Precision);
        Assert.Equal(BlueTtsAssets.DefaultCfgScale, diff.CfgScale!.Value, 2);
        Assert.Null(diff.DspRate); // unchanged from global -> stays sparse
        Assert.False(EngineSettingsRegistry.IsEffectivelyGlobal(diff, global));

        global.PerEngine["bluetts"] = diff;
        var resolved = global.ResolveFor("bluetts:en_us_female_1");
        Assert.Equal(EngineCapabilities.PrecisionAuto, resolved.Precision);
        Assert.Equal(BlueTtsAssets.DefaultCfgScale, resolved.CfgScale!.Value, 2);
        Assert.Equal(1.25f, resolved.DspRate, 3);
    }

    [Fact]
    public void InferenceReport_DescribeBenchmarkApplicability_matches_non_supertonic_policies()
    {
        Assert.Equal("yes", VibeSuperTonic.Launcher.Integrity.InferenceReport.DescribeBenchmarkApplicability(
            VoiceEngine.Supertonic, "fp32", gpuEligible: true, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: false, staleReasons: []));

        string phonon = VibeSuperTonic.Launcher.Integrity.InferenceReport.DescribeBenchmarkApplicability(
            VoiceEngine.Phonon, "int8", gpuEligible: false, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: false, staleReasons: []);
        Assert.NotEqual("yes", phonon);
        Assert.StartsWith("no for the active voice", phonon);

        string kokoroInt8 = VibeSuperTonic.Launcher.Integrity.InferenceReport.DescribeBenchmarkApplicability(
            VoiceEngine.Kokoro, "int8", gpuEligible: false, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: false, staleReasons: []);
        Assert.NotEqual("yes", kokoroInt8);
        Assert.StartsWith("no for the active voice", kokoroInt8);

        string blueTts = VibeSuperTonic.Launcher.Integrity.InferenceReport.DescribeBenchmarkApplicability(
            VoiceEngine.BlueTts, "int8", gpuEligible: true, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: false, staleReasons: []);
        Assert.StartsWith("provider only —", blueTts);
    }

    [Fact]
    public void InferenceReport_ResolveActiveEngine_recognizes_unqualified_phonikud_piper_only()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"vst-ir-eng-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string heDir = Path.Combine(tmp, "piper", "he_IL-shaul-phonikud");
            Directory.CreateDirectory(heDir);
            File.WriteAllBytes(Path.Combine(heDir, "he_IL-shaul-phonikud.onnx"), [1]);
            File.WriteAllText(Path.Combine(heDir, "he_IL-shaul-phonikud.onnx.json"),
                """{"audio":{"sample_rate":22050},"phoneme_type":"phonikud","phoneme_id_map":{"_":[0],"^":[1],"$":[2]}}""");

            string esDir = Path.Combine(tmp, "piper", "en_US-lessac-medium");
            Directory.CreateDirectory(esDir);
            File.WriteAllBytes(Path.Combine(esDir, "en_US-lessac-medium.onnx"), [1]);
            File.WriteAllText(Path.Combine(esDir, "en_US-lessac-medium.onnx.json"),
                """{"audio":{"sample_rate":22050},"espeak":{"voice":"en-us"},"phoneme_type":"espeak","phoneme_id_map":{"_":[0],"^":[1],"$":[2]}}""");

            Assert.Equal(VoiceEngine.Piper,
                InferenceReport.ResolveActiveEngine(VoiceId.Parse("he_IL-shaul-phonikud"), tmp));
            Assert.Equal(VoiceEngine.Supertonic,
                InferenceReport.ResolveActiveEngine(VoiceId.Parse("en_US-lessac-medium"), tmp));
            Assert.Equal(VoiceEngine.Supertonic,
                InferenceReport.ResolveActiveEngine(VoiceId.Parse("M1"), tmp));
            Assert.Equal(VoiceEngine.Phonon,
                InferenceReport.ResolveActiveEngine(VoiceId.Parse("phonon:alba"), tmp));
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }
}
