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
}
