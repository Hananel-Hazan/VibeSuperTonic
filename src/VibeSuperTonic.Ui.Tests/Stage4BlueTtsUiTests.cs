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

        var actions = TestHelpers.GetPrivateField<Panel>(tab, "_blueTtsActions");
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

    [AvaloniaFact]
    public async Task VoicesTab_cascades_language_and_tier_filters_by_engine_and_guides_BlueTTS_Hebrew_setup()
    {
        using var tmp = new TempDirectory();
        var payload = new VoicesPayload(
            [
                TestHelpers.MakeVoice("supertonic:F2", "supertonic", "F2", isDefault: true, language: "31 languages", sampleRate: 44100),
                TestHelpers.MakeVoice("piper:he_IL-shaul-phonikud", "piper", "shaul", languageCode: "he_IL", language: "Hebrew (Israel)", sampleRate: 22050),
            ],
            [
                TestHelpers.MakeVoice("piper:sr_RS-serbski_institut-medium", "piper", "serbski", installed: false, languageCode: "sr_RS", language: "Serbian (Serbia)", quality: "medium", sampleRate: 22050),
                TestHelpers.MakeVoice("piper:en_GB-cori-high", "piper", "cori", installed: false, languageCode: "en_GB", language: "English (United Kingdom)", quality: "high", sampleRate: 22050),
                TestHelpers.MakeVoice("kokoro:bf_emma", "kokoro", "Emma", installed: false, languageCode: "en_GB", language: "English (United Kingdom)", quality: "B-", sampleRate: 24000),
                TestHelpers.MakeVoice("phonon:default", "phonon", "default", installed: false, languageCode: "en_US", language: "English (General)", quality: null, sampleRate: 24000),
                TestHelpers.MakeVoice("bluetts:adam", "bluetts", "Adam", installed: false, languageCode: "en_US", language: "Multilingual (EN / HE / ES / IT / DE / RU)", quality: null, sampleRate: 44100),
            ],
            "/tmp/store",
            BlueTtsHebrewInstalled: true,
            BlueTtsClonerInstalled: false);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Voices => new Response { Ok = true, Voices = payload },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            _ => new Response { Ok = true },
        });

        var tab = new VoicesTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var engineFilter = TestHelpers.GetPrivateField<ComboBox>(tab, "_engineFilter");
        var language = TestHelpers.GetPrivateField<ComboBox>(tab, "_language");
        var quality = TestHelpers.GetPrivateField<ComboBox>(tab, "_quality");
        var available = TestHelpers.GetPrivateField<ItemsControl>(tab, "_availableList");
        var installed = TestHelpers.GetPrivateField<StackPanel>(tab, "_installed");
        var packStatus = TestHelpers.GetPrivateField<TextBlock>(tab, "_blueTtsPackStatus");
        var cloneBtn = TestHelpers.GetPrivateField<Button>(tab, "_cloneBlueTtsVoice");

        // Hebrew pack installed without any BlueTTS voice must explain the next step clearly.
        Assert.False(cloneBtn.IsEnabled);
        Assert.Contains("Download any BlueTTS voice below", packStatus.Text!, StringComparison.Ordinal);

        // Select Piper-only language & tier first, then switch engine to bluetts.
        language.SelectedItem = "Serbian (Serbia)";
        quality.SelectedItem = "medium";
        await TestHelpers.FlushAsync();

        engineFilter.SelectedItem = "bluetts";
        await TestHelpers.FlushAsync();

        // Language and tier dropdowns narrow strictly to BlueTTS and reset invalid prior selections.
        var blueLangs = ((IReadOnlyList<string>)language.ItemsSource!).ToList();
        Assert.Equal(["all languages", "Multilingual (EN / HE / ES / IT / DE / RU)"], blueLangs);
        Assert.Equal("all languages", language.SelectedItem);
        Assert.False(quality.IsEnabled);
        Assert.Equal("any tier", quality.SelectedItem);

        // BlueTTS available voice is immediately shown (never "nothing matches that filter.").
        var availTexts = TestHelpers.Descendants<TextBlock>(available).Select(t => t.Text ?? "").ToList();
        Assert.Contains("bluetts:adam", availTexts);
        Assert.DoesNotContain("nothing matches that filter.", availTexts);

        // Installed section explains there are no BlueTTS voices installed yet instead of going blank.
        var instTexts = TestHelpers.Descendants<TextBlock>(installed).Select(t => t.Text ?? "").ToList();
        Assert.Contains(instTexts, t => t.Contains("No BlueTTS voices installed yet", StringComparison.Ordinal));

        // Switching to kokoro preserves compatible English (United Kingdom) when picked under all engines.
        engineFilter.SelectedItem = "all engines";
        await TestHelpers.FlushAsync();
        language.SelectedItem = "English (United Kingdom)";
        await TestHelpers.FlushAsync();
        var ukTexts = TestHelpers.Descendants<TextBlock>(available).Select(t => t.Text ?? "").ToList();
        Assert.Contains("piper:en_GB-cori-high", ukTexts);
        Assert.Contains("kokoro:bf_emma", ukTexts);
        Assert.Contains("bluetts:adam", ukTexts); // multilingual BlueTTS speaks English!

        engineFilter.SelectedItem = "kokoro";
        await TestHelpers.FlushAsync();
        Assert.Equal("English (United Kingdom)", language.SelectedItem);
        var kokoroLangs = ((IReadOnlyList<string>)language.ItemsSource!).ToList();
        Assert.Equal(["all languages", "English (United Kingdom)"], kokoroLangs);
        Assert.True(quality.IsEnabled);
        Assert.Equal(["any tier", "B-"], ((IReadOnlyList<string>)quality.ItemsSource!).ToList());
    }
}
