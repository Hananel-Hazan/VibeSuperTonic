using System.Reflection;
using System.Windows.Forms;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Launcher.Integrity;
using VibeSuperTonic.Launcher.Ui;
using Xunit;

namespace VibeSuperTonic.Launcher.Tests;

[Collection("LauncherLiveSettings")]
public sealed class Phase0DLauncherTests
{
    private static Registration.State EmptyState(string baseDir) => new(
        BaseDir: baseDir,
        X64ComHostPath: Path.Combine(baseDir, "engine", "x64", "VibeSuperTonic.Engine.comhost.dll"),
        X86ComHostPath: Path.Combine(baseDir, "engine", "x86", "VibeSuperTonic.Engine.comhost.dll"),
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
        ExpectedVoiceCount: 0);

    [Fact]
    public void Voices_ForRegistration_returns_empty_on_zero_voice_directory()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"vst-0d-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var voices = Voices.ForRegistration(tmp);
            Assert.Empty(voices);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Checks_ModelsCheck_requires_consent_and_VoiceStylesCheck_is_ok_on_zero_voice_install()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"vst-0d-checks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            File.WriteAllText(Path.Combine(tmp, "models-manifest.json"), """
                {
                  "version": "1",
                  "files": [
                    { "path": "models/onnx/tts.json", "url": "https://example.invalid/tts.json", "sha256": "0", "bytes": 10 }
                  ]
                }
                """);

            var state = EmptyState(tmp);

            var models = Checks.ModelsCheck(state);
            Assert.False(models.Ok);
            Assert.True(models.NeedsConsent);

            var styles = Checks.VoiceStylesCheck(state);
            Assert.True(styles.Ok);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Checks_BenchmarkCheck_does_not_throw_on_zero_voice_install_with_stored_benchmark()
    {
        string dataDir = DataPaths.DataDir;
        Directory.CreateDirectory(dataDir);
        string settingsPath = DataPaths.SettingsFilePath;
        string benchPath = DataPaths.BenchmarkFilePath;
        string? prevSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
        string? prevBench = File.Exists(benchPath) ? File.ReadAllText(benchPath) : null;

        try
        {
            File.WriteAllText(settingsPath, """{ "SchemaVersion": 10, "OnnxThreads": 0 }""");
            File.WriteAllText(benchPath, """
                {
                  "Threads": 4,
                  "Provider": "cpu",
                  "MeasuredUtc": "2026-12-30T00:00:00Z",
                  "Machine": {
                    "MachineId": "m-test",
                    "Cpu": "TestCPU",
                    "LogicalProcessors": 8,
                    "ModelSet": "fp",
                    "TotalStep": 6,
                    "VoiceId": "supertonic:M1",
                    "Language": "en",
                    "PowerState": "ac",
                    "EngineSpeed": 1.0,
                    "Engine": "supertonic",
                    "Precision": "fp32"
                  },
                  "Rows": [],
                  "Notes": [],
                  "WinnerRtf": 0.1
                }
                """);

            var benchMethod = typeof(Checks).GetMethod(
                "BenchmarkCheck",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(benchMethod);

            var ex = Record.Exception(() =>
            {
                var result = (CheckResult)benchMethod!.Invoke(null, null)!;
                Assert.True(result.Ok);
            });
            Assert.Null(ex);
        }
        finally
        {
            if (prevSettings is null) { try { File.Delete(settingsPath); } catch { } }
            else File.WriteAllText(settingsPath, prevSettings);
            if (prevBench is null) { try { File.Delete(benchPath); } catch { } }
            else File.WriteAllText(benchPath, prevBench);
        }
    }

    [Fact]
    public void ExportTab_disables_ForceDirectML_for_Phonon_and_Kokoro_INT8()
    {
        string dataDir = DataPaths.DataDir;
        Directory.CreateDirectory(dataDir);
        string settingsPath = DataPaths.SettingsFilePath;
        string? prevSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;

        try
        {
            File.WriteAllText(settingsPath, """{ "SchemaVersion": 10, "Precision": "int8" }""");

            using var tab = new ExportTab();
            var voicesField = typeof(ExportTab).GetField("_voices", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var pickerField = typeof(ExportTab).GetField("_voicePicker", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var forceDmlField = typeof(ExportTab).GetField("_forceDml", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var updateMethod = typeof(ExportTab).GetMethod("UpdateEngineControls", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var voices = new Voice[]
            {
                new("alba", "VibeSuperTonic Phonon alba", "Female", VoiceEngine.Phonon, QualifiedIdOverride: "phonon:alba", SampleRate: 24000),
                new("af_heart", "VibeSuperTonic Kokoro af_heart", "Female", VoiceEngine.Kokoro, QualifiedIdOverride: "kokoro:af_heart", SampleRate: 24000),
            };
            voicesField.SetValue(tab, (IReadOnlyList<Voice>)voices);

            var picker = (ComboBox)pickerField.GetValue(tab)!;
            var forceDml = (CheckBox)forceDmlField.GetValue(tab)!;
            picker.Items.Clear();
            foreach (var v in voices) picker.Items.Add(v.DisplayName);

            picker.SelectedIndex = 0; // phonon:alba
            updateMethod.Invoke(tab, null);
            Assert.False(forceDml.Enabled);

            picker.SelectedIndex = 1; // kokoro:af_heart with Precision = int8
            updateMethod.Invoke(tab, null);
            Assert.False(forceDml.Enabled);
        }
        finally
        {
            if (prevSettings is null) { try { File.Delete(settingsPath); } catch { } }
            else File.WriteAllText(settingsPath, prevSettings);
        }
    }

    [Theory]
    [InlineData("kokoro:af_heart")]
    [InlineData("piper:he_IL-shaul-phonikud")]
    [InlineData("phonon:alba")]
    public void InferenceReport_Build_omits_Quality_row_for_non_diffusion_engines(string defaultVoice)
    {
        string dataDir = DataPaths.DataDir;
        Directory.CreateDirectory(dataDir);
        string settingsPath = DataPaths.SettingsFilePath;
        string? prevSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;

        try
        {
            File.WriteAllText(settingsPath, $$"""{ "SchemaVersion": 10, "DefaultVoice": "{{defaultVoice}}" }""");
            var report = InferenceReport.Build();
            Assert.DoesNotContain(report.Configured, f => string.Equals(f.Label, "Quality", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (prevSettings is null) { try { File.Delete(settingsPath); } catch { } }
            else File.WriteAllText(settingsPath, prevSettings);
        }
    }

    [Fact]
    public void VoicesTab_DefaultPrecisionForHost_defaults_to_int8_when_x86_comhost_present_and_uses_supertonic3_licence()
    {
        Assert.Equal("https://huggingface.co/Supertone/supertonic-3", SupertonicVoiceInstaller.LicenceUrl);

        Assert.Equal(EngineCapabilities.PrecisionInt8, VoicesTab.DefaultPrecisionForHost(x86ComHostExists: true, "auto"));
        Assert.Equal(EngineCapabilities.PrecisionInt8, VoicesTab.DefaultPrecisionForHost(x86ComHostExists: true, null));
        Assert.Equal(EngineCapabilities.PrecisionFp32, VoicesTab.DefaultPrecisionForHost(x86ComHostExists: true, "fp32"));
        Assert.Equal(EngineCapabilities.PrecisionAuto, VoicesTab.DefaultPrecisionForHost(x86ComHostExists: false, "auto"));
        Assert.Equal(EngineCapabilities.PrecisionInt8, VoicesTab.DefaultPrecisionForHost(x86ComHostExists: false, "int8"));
    }

    [Fact]
    public void TuneTab_gates_EngineSpeed_by_EngineCapabilities_and_preserves_saved_non_unity_speed_on_reload()
    {
        string dataDir = DataPaths.DataDir;
        Directory.CreateDirectory(dataDir);
        string settingsPath = DataPaths.SettingsFilePath;
        string? prevSettings = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;

        try
        {
            File.WriteAllText(settingsPath, """
                {
                  "SchemaVersion": 10,
                  "EngineSpeed": 1.0,
                  "PerEngine": {
                    "kokoro": { "EngineSpeed": 1.25 }
                  }
                }
                """);

            using var tab = new TuneTab();
            var scopeBox = (ComboBox)typeof(TuneTab).GetField("_scope", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tab)!;
            var speedBar = (TrackBar)typeof(TuneTab).GetField("_engineSpeed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tab)!;

            int FindScope(string contains)
            {
                for (int i = 0; i < scopeBox.Items.Count; i++)
                {
                    if (scopeBox.Items[i]?.ToString()?.Contains(contains, StringComparison.OrdinalIgnoreCase) == true)
                        return i;
                }
                return -1;
            }

            // Global: locked at 1.00x (100..100, disabled).
            scopeBox.SelectedIndex = 0;
            Assert.False(speedBar.Enabled);
            Assert.Equal(100, speedBar.Minimum);
            Assert.Equal(100, speedBar.Maximum);

            // Kokoro: 50..200 enabled AND saved 1.25x is preserved as 125 (not clamped to 100!).
            int kokoroIdx = FindScope("Kokoro");
            Assert.True(kokoroIdx > 0);
            scopeBox.SelectedIndex = kokoroIdx;
            Assert.True(speedBar.Enabled);
            Assert.Equal(50, speedBar.Minimum);
            Assert.Equal(200, speedBar.Maximum);
            Assert.Equal(125, speedBar.Value);

            // Piper & BlueTTS: enabled 50..200.
            scopeBox.SelectedIndex = FindScope("Piper");
            Assert.True(speedBar.Enabled);
            scopeBox.SelectedIndex = FindScope("BlueTTS");
            Assert.True(speedBar.Enabled);

            // Supertonic & Phonon: locked at 100..100, disabled.
            scopeBox.SelectedIndex = FindScope("Supertonic");
            Assert.False(speedBar.Enabled);
            scopeBox.SelectedIndex = FindScope("Phonon");
            Assert.False(speedBar.Enabled);
        }
        finally
        {
            if (prevSettings is null) { try { File.Delete(settingsPath); } catch { } }
            else File.WriteAllText(settingsPath, prevSettings);
        }
    }

    [Fact]
    public void BenchmarkTab_disables_presetPicker_and_switches_sample_text_for_non_diffusion_and_non_English_voices()
    {
        using var tab = new BenchmarkTab();
        var voicesField = typeof(BenchmarkTab).GetField("_voices", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pickerField = typeof(BenchmarkTab).GetField("_voicePicker", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var presetsField = typeof(BenchmarkTab).GetField("_presetPicker", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var textField = typeof(BenchmarkTab).GetField("_text", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var onChangedMethod = typeof(BenchmarkTab).GetMethod("OnSelectedVoiceChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var voices = new Voice[]
        {
            new("M1", "VibeSuperTonic M1", "Male", VoiceEngine.Supertonic),
            new("af_heart", "VibeSuperTonic Kokoro af_heart", "Female", VoiceEngine.Kokoro, QualifiedIdOverride: "kokoro:af_heart"),
            new("he_IL-shaul-phonikud", "VibeSuperTonic Piper shaul", "Male", VoiceEngine.Piper,
                QualifiedIdOverride: "piper:he_IL-shaul-phonikud",
                LanguagesOverride: [new VoiceLanguage("40D", "Hebrew (Israel)", "he-IL")]),
            new("alba", "VibeSuperTonic Phonon alba", "Female", VoiceEngine.Phonon, QualifiedIdOverride: "phonon:alba"),
        };
        voicesField.SetValue(tab, (IReadOnlyList<Voice>)voices);

        var picker = (ComboBox)pickerField.GetValue(tab)!;
        var presets = (CheckedListBox)presetsField.GetValue(tab)!;
        var textBox = (TextBox)textField.GetValue(tab)!;
        picker.Items.Clear();
        foreach (var v in voices) picker.Items.Add(v.DisplayName);

        picker.SelectedIndex = 0; // Supertonic
        onChangedMethod.Invoke(tab, null);
        Assert.True(presets.Enabled);

        picker.SelectedIndex = 1; // Kokoro
        onChangedMethod.Invoke(tab, null);
        Assert.False(presets.Enabled);

        picker.SelectedIndex = 2; // Piper Hebrew
        onChangedMethod.Invoke(tab, null);
        Assert.False(presets.Enabled);
        Assert.Contains('ש', textBox.Text);

        picker.SelectedIndex = 3; // Phonon
        onChangedMethod.Invoke(tab, null);
        Assert.False(presets.Enabled);
    }
}
