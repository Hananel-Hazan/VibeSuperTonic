using System.Reflection;
using System.Text.Json;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Windows.Common;
using Xunit;

namespace VibeSuperTonic.Launcher.Tests;

public sealed class Phase1WindowsContractTests
{
    [Fact]
    public void WindowsSapiVoices_TokenNameFor_preserves_legacy_Supertonic_and_qualifies_other_engines()
    {
        Assert.Equal("VibeSuperTonic_M1", WindowsSapiVoices.TokenNameFor("M1"));
        Assert.Equal("VibeSuperTonic_M1", WindowsSapiVoices.TokenNameFor("supertonic:M1"));
        Assert.Equal("VibeSuperTonic_kokoro_af_heart", WindowsSapiVoices.TokenNameFor("kokoro:af_heart"));
        Assert.Equal("VibeSuperTonic_piper_he_IL-shaul-phonikud", WindowsSapiVoices.TokenNameFor("piper:he_IL-shaul-phonikud"));
        Assert.Equal("VibeSuperTonic_phonon_alba", WindowsSapiVoices.TokenNameFor("phonon:alba"));
        Assert.Equal("VibeSuperTonic_bluetts_en_us_female_1", WindowsSapiVoices.TokenNameFor("bluetts:en_us_female_1"));
    }

    [Fact]
    public void WindowsSapiVoices_IsKnownOrValidVoiceId_rejects_unknown_Supertonic_styles_and_accepts_known_voices()
    {
        Assert.False(WindowsSapiVoices.IsKnownOrValidVoiceId("supertonic:Z9", null, out _));
        Assert.False(WindowsSapiVoices.IsKnownOrValidVoiceId("Z9", null, out _));

        Assert.True(WindowsSapiVoices.IsKnownOrValidVoiceId("f3", null, out string f3));
        Assert.Equal("F3", f3);

        Assert.True(WindowsSapiVoices.IsKnownOrValidVoiceId("supertonic:m2", null, out string m2));
        Assert.Equal("M2", m2);

        Assert.True(WindowsSapiVoices.IsKnownOrValidVoiceId("kokoro:af_heart", null, out string kokoro));
        Assert.Equal("kokoro:af_heart", kokoro);
    }

    [Fact]
    public void WindowsDataPaths_ResolveDataDir_resolves_relative_and_default_consistently()
    {
        string baseDir = @"C:\Portable\VibeSuperTonic";
        Assert.Equal(Path.Combine(baseDir, "data"), WindowsDataPaths.ResolveDataDir(null, baseDir));
        Assert.Equal(Path.Combine(baseDir, "data"), WindowsDataPaths.ResolveDataDir("", baseDir));
        Assert.Equal(Path.GetFullPath(Path.Combine(baseDir, @"..\shared")), WindowsDataPaths.ResolveDataDir(@"..\shared", baseDir));
    }

    [Fact]
    public void EngineSettings_VoiceId_and_DefaultVoice_remain_compatible()
    {
        var defaults = new EngineSettings();
        Assert.Equal(SettingsSchema.DefaultTotalStep, defaults.TotalStep);
        Assert.Equal(SettingsSchema.DefaultDspRate, defaults.DspRate);
        Assert.Equal(SettingsSchema.DefaultVoice, defaults.DefaultVoice);
        Assert.Equal(SettingsSchema.DefaultMaxChunkChars, defaults.MaxChunkChars);
        Assert.Equal(SettingsSchema.DefaultMinChunkChars, defaults.MinChunkChars);

        // Legacy fixture with only DefaultVoice set (no VoiceId)
        var legacyLoaded = JsonSerializer.Deserialize(
            """{ "SchemaVersion": 10, "DefaultVoice": "kokoro:af_heart" }""",
            EngineSettingsJsonContext.Default.EngineSettings);
        Assert.NotNull(legacyLoaded);
        Assert.Equal("kokoro:af_heart", legacyLoaded!.EffectiveVoice);

        // SetVoice sets VoiceId and keeps DefaultVoice synchronized
        defaults.SetVoice("kokoro:bf_emma");
        Assert.Equal("kokoro:bf_emma", defaults.VoiceId);
        Assert.Equal("kokoro:bf_emma", defaults.DefaultVoice);
        Assert.Equal("kokoro:bf_emma", defaults.EffectiveVoice);

        defaults.SetVoice("supertonic:F2");
        Assert.Equal("supertonic:F2", defaults.VoiceId);
        Assert.Equal("F2", defaults.DefaultVoice);
    }

    [Fact]
    public void Pronunciations_and_AtomicFile_write_cleanly_without_leftover_tmp_files()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vst-1d-atomic-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string target = Path.Combine(dir, "pronunciations.json");
            var cfg = new PronunciationsConfig
            {
                Enabled = true,
                Rules = [new PronunciationRule { Match = "API", Replace = "A P I", Enabled = true }],
            };
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(cfg, PronunciationsJsonContext.Default.PronunciationsConfig);
            Core.IO.AtomicFile.WriteAllBytes(target, bytes);

            Assert.True(File.Exists(target));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

            var snap = new SessionSnapshot
            {
                SchemaVersion = WindowsTelemetry.SchemaVersion,
                Pid = 4242,
                ProcessName = "vst-test",
                IsActive = true,
                VoiceId = "kokoro:af_heart",
                Engine = "kokoro",
                Precision = "int8",
                Provider = ExecutionProviders.Cpu,
                SampleTimeUtc = DateTime.UtcNow,
            };
            string snapPath = Path.Combine(dir, "4242.json");
            WindowsTelemetry.WriteSnapshot(snapPath, snap);
            var readBack = WindowsTelemetry.ReadSnapshot(snapPath);
            Assert.NotNull(readBack);
            Assert.Equal("kokoro", readBack!.Engine);
            Assert.Equal("int8", readBack.Precision);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WindowsMachineFacts_Current_stamps_requested_engine_and_precision()
    {
        string tmpModels = Path.Combine(Path.GetTempPath(), $"vst-1d-facts-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpModels);
        try
        {
            var m = WindowsMachineFacts.Current(
                modelsRoot: tmpModels,
                totalStep: 8,
                voice: "kokoro:af_heart",
                language: "en-us",
                engine: "kokoro",
                precision: "int8",
                idleCpuPercent: 5.0);

            Assert.False(string.IsNullOrWhiteSpace(m.MachineId));
            Assert.Equal("kokoro", m.Engine);
            Assert.Equal("int8", m.Precision);
            Assert.Equal("kokoro:af_heart", m.Voice);
        }
        finally
        {
            try { Directory.Delete(tmpModels, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Engine_reflection_contracts_for_TestHarness_are_preserved()
    {
        string? engineDll = FindBuiltEngineAssembly();
        if (engineDll is null)
            return; // Engine assembly not present next to Launcher.Tests output in this invocation

        var asm = Assembly.LoadFrom(engineDll);

        var adapterType = asm.GetType("VibeSuperTonic.Engine.Synth.SupertonicAdapter");
        Assert.NotNull(adapterType);

        const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        var watchdogConst = adapterType!.GetField("SynthCallWatchdogMs", StaticAny);
        Assert.NotNull(watchdogConst);
        Assert.True(watchdogConst!.IsLiteral && !watchdogConst.IsInitOnly);
        Assert.IsType<int>(watchdogConst.GetRawConstantValue());

        var reloadConst = adapterType.GetField("CpuReloadBudgetMs", StaticAny);
        Assert.NotNull(reloadConst);
        Assert.True(reloadConst!.IsLiteral && !reloadConst.IsInitOnly);
        Assert.IsType<int>(reloadConst.GetRawConstantValue());

        foreach (string fieldName in new[]
        {
            "_testInjectDeviceLossOnNextCall",
            "_testInjectHangOnNextCall",
            "_testHangRelease",
            "_useDmlLatchedOff",
            "_resetRequestedFlag",
        })
        {
            Assert.NotNull(adapterType.GetField(fieldName, StaticAny));
        }

        foreach (string propName in new[] { "DeviceLossCount", "LastDeviceEvent", "DmlLatchedOff" })
        {
            Assert.NotNull(adapterType.GetProperty(propName, StaticAny));
        }

        var sapiType = asm.GetType("VibeSuperTonic.Engine.SapiEngine");
        Assert.NotNull(sapiType);

        var hardTimeoutConst = sapiType!.GetField("SynthHardTimeoutMs", StaticAny);
        Assert.NotNull(hardTimeoutConst);
        Assert.True(hardTimeoutConst!.IsLiteral && !hardTimeoutConst.IsInitOnly);
        Assert.IsType<int>(hardTimeoutConst.GetRawConstantValue());

        Assert.NotNull(sapiType.GetField("_testSynthHardTimeoutMs", StaticAny));
    }

    private static string? FindBuiltEngineAssembly()
    {
        string inBase = Path.Combine(AppContext.BaseDirectory, "VibeSuperTonic.Engine.dll");
        if (File.Exists(inBase)) return inBase;

        for (DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string engineBin = Path.Combine(dir.FullName, "src", "VibeSuperTonic.Engine", "bin");
            if (!Directory.Exists(engineBin)) continue;

            return Directory.EnumerateFiles(engineBin, "VibeSuperTonic.Engine.dll", SearchOption.AllDirectories)
                .Where(p => p.Contains("win-x64", StringComparison.OrdinalIgnoreCase)
                            || p.Contains("net10.0-windows", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        return null;
    }
}
