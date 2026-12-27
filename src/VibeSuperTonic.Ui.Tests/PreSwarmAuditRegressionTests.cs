using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Ui;
using Xunit;

namespace VibeSuperTonic.Ui.Tests;

/// <summary>
/// Deterministic fail-before / pass-after regression tests for Pre-Swarm Audit
/// UI findings (MEDIUM-7, LOW-8).
/// </summary>
public sealed class PreSwarmAuditRegressionTests
{
    [Fact]
    public void ReaderNavigation_IsRtlDocument_ignores_BOM_and_non_spacing_combining_marks()
    {
        // U+FEFF (UTF-16 BOM) MUST NOT classify an English document as RTL!
        Assert.False(ReaderNavigation.IsRtlDocument("\uFEFFHello world"));
        Assert.True(ReaderNavigation.IsRtlDocument("\uFEFFשלום עולם"));

        // Leading non-spacing combining marks (e.g. Hebrew kamatz U+05B8) MUST be skipped
        // when scanning for the first strong directional character.
        Assert.False(ReaderNavigation.IsRtlDocument("\u05B8Hello world"));
        Assert.True(ReaderNavigation.IsRtlDocument("\u05B8שלום עולם"));

        // Zero-width format characters (e.g. ZWSP U+200B) MUST be skipped too.
        Assert.False(ReaderNavigation.IsRtlDocument("\u200BHello world"));
        Assert.True(ReaderNavigation.IsRtlDocument("\u200Bשלום עולם"));
    }

    [AvaloniaFact]
    public async Task StatusTab_shows_calibration_warning_from_EngineCapabilities_for_uncalibrated_voice()
    {
        using var tmp = new TempDirectory();
        var status = new StatusPayload(
            SpeechState.Idle, false, true, "piper:he_IL-shaul-phonikud", "he", "0.3.2",
            Engine: "piper", Precision: "fp32", ResidentModelMb: 200, MaxResidentModelMb: 1500,
            LoadedEngines: ["piper:he_il-shaul-phonikud"]);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Status => new Response { Ok = true, Status = status },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            RequestVerb.Voices => new Response
            {
                Ok = true,
                Voices = new VoicesPayload(
                    [TestHelpers.MakeVoice("piper:he_IL-shaul-phonikud", "piper", "shaul", isDefault: true, sampleRate: 22050) with { Calibrated = false }],
                    [], "/tmp/store"),
            },
            _ => new Response { Ok = true },
        });

        var reader = new ReaderTab(client);
        var tab = new StatusTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var body = TestHelpers.GetPrivateField<TextBlock>(tab, "_body");
        Assert.Contains("rate curve not yet measured", body.Text!);
    }

    [Fact]
    public void MainWindow_HasAnyInstalledEngine_ignores_unsafe_Piper_directory_names()
    {
        using var tmp = new TempDirectory();
        string modelsRoot = Path.Combine(tmp.Path, "models");
        string unsafeDir = Path.Combine(modelsRoot, "piper", "my voice");
        Directory.CreateDirectory(unsafeDir);
        File.WriteAllText(Path.Combine(unsafeDir, "my voice.onnx"), "fake");
        File.WriteAllText(Path.Combine(unsafeDir, "my voice.onnx.json"), "{}");

        Assert.False(MainWindow.HasAnyInstalledEngine(modelsRoot));

        string safeDir = Path.Combine(modelsRoot, "piper", "en_US-lessac-medium");
        Directory.CreateDirectory(safeDir);
        File.WriteAllText(Path.Combine(safeDir, "en_US-lessac-medium.onnx"), "fake");
        File.WriteAllText(Path.Combine(safeDir, "en_US-lessac-medium.onnx.json"), "{}");

        Assert.True(MainWindow.HasAnyInstalledEngine(modelsRoot));
    }

    [AvaloniaFact]
    public async Task StatusTab_resolves_sample_rate_for_ExpandsStylesAsVoices_engine()
    {
        using var tmp = new TempDirectory();
        var status = new StatusPayload(
            SpeechState.Idle, false, true, "M4", "en", "0.3.2",
            Engine: "supertonic", Precision: "fp32", ResidentModelMb: 650, MaxResidentModelMb: 1500,
            LoadedEngines: ["supertonic"]);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Status => new Response { Ok = true, Status = status },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            RequestVerb.Voices => new Response
            {
                Ok = true,
                Voices = new VoicesPayload(
                    [TestHelpers.MakeVoice("supertonic", "supertonic", "Supertonic", isDefault: false, sampleRate: 44100)],
                    [], "/tmp/store"),
            },
            _ => new Response { Ok = true },
        });

        var reader = new ReaderTab(client);
        var tab = new StatusTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var body = TestHelpers.GetPrivateField<TextBlock>(tab, "_body");
        Assert.Contains("44100 Hz", body.Text!);
    }

    [Fact]
    public void MainWindow_HasAnyInstalledEngine_ignores_padded_whitespace_Piper_directory_names()
    {
        using var tmp = new TempDirectory();
        string modelsRoot = Path.Combine(tmp.Path, "models");
        string paddedDir = Path.Combine(modelsRoot, "piper", " en_US-padded ");
        Directory.CreateDirectory(paddedDir);
        File.WriteAllText(Path.Combine(paddedDir, " en_US-padded .onnx"), "fake");
        File.WriteAllText(Path.Combine(paddedDir, " en_US-padded .onnx.json"), "{}");

        Assert.False(MainWindow.HasAnyInstalledEngine(modelsRoot));
    }

    [AvaloniaFact]
    public async Task StatusTab_does_not_treat_unknown_engine_as_ExpandsStylesAsVoices()
    {
        using var tmp = new TempDirectory();
        var status = new StatusPayload(
            SpeechState.Idle, false, true, "v1", "en", "0.3.2",
            Engine: "future_unknown_engine", Precision: "fp32", ResidentModelMb: 100, MaxResidentModelMb: 1500,
            LoadedEngines: []);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Status => new Response { Ok = true, Status = status },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            RequestVerb.Voices => new Response
            {
                Ok = true,
                Voices = new VoicesPayload(
                    [TestHelpers.MakeVoice("other_voice", "future_unknown_engine", "Other", isDefault: false, sampleRate: 16000)],
                    [], "/tmp/store"),
            },
            _ => new Response { Ok = true },
        });

        var reader = new ReaderTab(client);
        var tab = new StatusTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var body = TestHelpers.GetPrivateField<TextBlock>(tab, "_body");
        Assert.DoesNotContain("16000 Hz", body.Text!);
        Assert.Contains("unknown", body.Text!);
    }
}
