using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Ui;
using Xunit;

namespace VibeSuperTonic.Ui.Tests;

public sealed class Stage4BlueTtsUiTests
{
    [AvaloniaFact]
    public async Task VoicesTab_shows_BlueTTS_pack_strip_installs_Hebrew_pack_and_clones_local_WAV()
    {
        using var tmp = new TempDirectory();
        var recorded = new List<Request>();

        var payload = new VoicesPayload(
            [
                TestHelpers.MakeVoice(
                    "bluetts:adam", "bluetts", "Adam",
                    isDefault: true, languageCode: "en", language: "Multilingual (EN/HE/ES/IT/DE/RU)",
                    quality: "int8", sampleRate: 44100,
                    licence: "OpenRAIL-M", licenceClass: "rail") with { EstimatedRamMb = 475 },
            ],
            [
                TestHelpers.MakeVoice(
                    "bluetts:noa", "bluetts", "Noa",
                    languageCode: "he", language: "Multilingual (EN/HE/ES/IT/DE/RU)",
                    quality: "int8", sampleRate: 44100,
                    licence: "OpenRAIL-M", licenceClass: "rail") with { EstimatedRamMb = 475 },
            ],
            "/tmp/store",
            BlueTtsHebrewInstalled: false,
            BlueTtsClonerInstalled: false);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Voices => new Response { Ok = true, Voices = payload },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            _ => new Response { Ok = true },
        }, recorded);

        string wavPath = Path.Combine(tmp.Path, "sample.wav");
        File.WriteAllBytes(wavPath, new byte[64]);

        var tab = new VoicesTab(client)
        {
            ConfirmLicenceForTest = _ => Task.FromResult(true),
            PromptCloneForTest = clonerInstalled =>
            {
                Assert.False(clonerInstalled);
                return Task.FromResult<(string Name, string WavPath, bool AcceptLicence)?>(
                    ("custom_speaker", wavPath, true));
            },
        };

        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var actions = TestHelpers.GetPrivateField<StackPanel>(tab, "_blueTtsActions");
        Assert.True(actions.IsVisible);

        // 1. Click "Install BlueTTS Hebrew (RenikudPlus, 297 MB)"
        var heBtn = TestHelpers.GetPrivateField<Button>(tab, "_installBlueTtsHebrew");
        Assert.True(heBtn.IsVisible);
        heBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await TestHelpers.FlushAsync();

        var installHeReq = Assert.Single(recorded, r => r.Verb == RequestVerb.VoiceInstall && r.Voice == "bluetts:hebrew");
        Assert.True(installHeReq.AcceptLicence);

        // 2. Click "Clone Voice (BlueTTS)…"
        var cloneBtn = TestHelpers.GetPrivateField<Button>(tab, "_cloneBlueTtsVoice");
        Assert.True(cloneBtn.IsVisible);
        cloneBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await TestHelpers.FlushAsync();

        var cloneReq = Assert.Single(recorded, r => r.Verb == RequestVerb.VoiceClone);
        Assert.Equal("custom_speaker", cloneReq.Voice);
        Assert.Equal(Path.GetFullPath(wavPath), cloneReq.Text);
        Assert.True(cloneReq.AcceptLicence);

        // 3. M9: Sample button on BlueTTS row sends Language matching the sample sentence!
        var installedPanel = TestHelpers.GetPrivateField<StackPanel>(tab, "_installed");
        var sampleBtn = TestHelpers.Descendants<Button>(installedPanel).Single(b => b.Content?.ToString() == "Sample");
        sampleBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await TestHelpers.FlushAsync();
        var seekReq = Assert.Single(recorded, r => r.Verb == RequestVerb.Seek);
        Assert.Equal("bluetts:adam", seekReq.Voice);
        Assert.Equal("en", seekReq.Language);

        // 4. M8: Attempting to clone over built-in catalog voice "adam" is rejected before IPC!
        int countBefore = recorded.Count;
        tab.PromptCloneForTest = _ => Task.FromResult<(string Name, string WavPath, bool AcceptLicence)?>(("adam", wavPath, true));
        cloneBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await TestHelpers.FlushAsync();
        Assert.Equal(countBefore, recorded.Count);
    }

    [Fact]
    public void MainWindow_HasAnyInstalledEngine_gates_partial_real_BlueTTS_install()
    {
        using var tmp = new TempDirectory();
        string models = Path.Combine(tmp.Path, "models");
        string blueDir = BlueTtsAssets.DirectoryFor(models);
        string voicesDir = BlueTtsAssets.VoicesDirectoryFor(models);
        Directory.CreateDirectory(voicesDir);

        // Real BlueTTS marker without tts.json / vocab.json -> incomplete -> false.
        File.WriteAllText(Path.Combine(blueDir, BlueTtsAssets.DurationPredictorFileName), "x");
        File.WriteAllText(Path.Combine(blueDir, BlueTtsAssets.TextEncoderFileName), "x");
        File.WriteAllText(Path.Combine(blueDir, BlueTtsAssets.VectorEstimatorInt8FileName), "x");
        File.WriteAllText(Path.Combine(blueDir, BlueTtsAssets.VocoderFileName), "x");
        File.WriteAllText(Path.Combine(voicesDir, "adam.json"), "{}");
        Assert.False(MainWindow.HasAnyInstalledEngine(models));

        // Complete shared core unlocks FirstRun skip.
        File.WriteAllText(Path.Combine(blueDir, BlueTtsAssets.TtsConfigFileName), "{}");
        File.WriteAllText(Path.Combine(blueDir, BlueTtsAssets.VocabFileName), "{}");
        Assert.True(MainWindow.HasAnyInstalledEngine(models));
    }

    [AvaloniaFact]
    public void AboutTab_documents_BlueTTS_polyg2p_and_RenikudPlus_licences()
    {
        var about = new AboutTab();
        using var window = TestHelpers.HostInWindow(about);
        string text = string.Join("\n", TestHelpers.Descendants<TextBlock>(about).Select(t => t.Text ?? ""));
        Assert.Contains("BlueTTS", text, StringComparison.Ordinal);
        Assert.Contains("polyg2p", text, StringComparison.Ordinal);
        Assert.Contains("RenikudPlus", text, StringComparison.Ordinal);
        Assert.Contains("Apache-2.0", text, StringComparison.Ordinal);
    }
}
