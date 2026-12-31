using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Ui;
using Xunit;

namespace VibeSuperTonic.Ui.Tests;

public sealed class Stage0BUiTests
{
    // ----------------------------------------- FirstRunView & MainWindow

    [AvaloniaFact]
    public void FirstRunView_offers_skip_to_open_licence_voices_without_accepting_OpenRAIL()
    {
        var view = new FirstRunView("/tmp", "/tmp", "/tmp/models");
        bool skipped = false;
        view.SkipToVoicesRequested += () => skipped = true;

        using var window = TestHelpers.HostInWindow(view);
        var skipBtn = TestHelpers.Descendants<Button>(view)
            .Single(b => (b.Content?.ToString() ?? "").Contains("Skip Supertonic", StringComparison.Ordinal));
        Assert.True(skipBtn.IsEnabled);

        skipBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.True(skipped);
    }

    [Fact]
    public void MainWindow_HasAnyInstalledEngine_recognises_non_Supertonic_installs()
    {
        using var tmp = new TempDirectory();
        string models = Path.Combine(tmp.Path, "models");
        Directory.CreateDirectory(models);

        Assert.False(MainWindow.HasAnyInstalledEngine(models));

        // Kokoro-only install (with model + voice pack) skips FirstRun; orphaned .onnx with 0 voices does not!
        Directory.CreateDirectory(Path.Combine(models, "kokoro", "voices"));
        File.WriteAllText(Path.Combine(models, "kokoro", "model.onnx"), "x");
        Assert.False(MainWindow.HasAnyInstalledEngine(models));

        File.WriteAllBytes(Path.Combine(models, "kokoro", "voices", "af_heart.bin"), new byte[64]);
        Assert.True(MainWindow.HasAnyInstalledEngine(models));

        // Partial real Phonon install (missing mimi_decoder.onnx / .onnx_data / tokenizer.json) does NOT skip FirstRun.
        using var tmp2 = new TempDirectory();
        string models2 = Path.Combine(tmp2.Path, "models");
        Directory.CreateDirectory(Path.Combine(models2, "phonon", "voices"));
        File.WriteAllText(Path.Combine(models2, "phonon", "model_int8.onnx"), "x");
        File.WriteAllBytes(Path.Combine(models2, "phonon", "voices", "ada.bin"), new byte[64]);
        Assert.False(MainWindow.HasAnyInstalledEngine(models2));

        File.WriteAllText(Path.Combine(models2, "phonon", "model_int8.onnx_data"), "x");
        File.WriteAllText(Path.Combine(models2, "phonon", "mimi_decoder.onnx"), "x");
        File.WriteAllText(Path.Combine(models2, "phonon", "mimi_decoder.onnx_data"), "x");
        File.WriteAllText(Path.Combine(models2, "phonon", "tokenizer.json"), "{}");
        Assert.True(MainWindow.HasAnyInstalledEngine(models2));
    }

    [Fact]
    public void L5_VoiceDownloadTracker_does_not_match_same_bare_id_across_different_explicit_engines()
    {
        var tracker = new VoiceDownloadTracker();
        Assert.True(tracker.TryBegin("kokoro:shared_name"));
        Assert.True(tracker.IsDownloading("kokoro:shared_name"));
        Assert.True(tracker.IsDownloading("shared_name"));
        Assert.False(tracker.IsDownloading("phonon:shared_name"));
        Assert.False(tracker.IsDownloading("piper:shared_name"));
    }

    [AvaloniaFact]
    public void L1_AboutTab_documents_Kokoro_and_Phonon_Apache_licences()
    {
        var about = new AboutTab();
        var window = new Window { Content = about };
        window.Show();
        try
        {
            string text = string.Join("\n", TestHelpers.Descendants<TextBlock>(about).Select(t => t.Text ?? ""));
            Assert.Contains("Kokoro", text, StringComparison.Ordinal);
            Assert.Contains("Phonon", text, StringComparison.Ordinal);
            Assert.Contains("Apache-2.0", text, StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }
    }

    // ----------------------------------------- Reader RTL & Hebrew word navigation

    [Fact]
    public void ReaderNavigation_detects_RTL_swaps_arrows_and_handles_Hebrew_niqqud_and_acronyms()
    {
        Assert.True(ReaderNavigation.IsRtlDocument("שלום עולם"));
        Assert.True(ReaderNavigation.IsRtlDocument("2026 — שלום עולם"));
        Assert.True(ReaderNavigation.IsRtlDocument("مرحبا بالعالم"));
        Assert.False(ReaderNavigation.IsRtlDocument("Hello world"));
        Assert.False(ReaderNavigation.IsRtlDocument("Hello שלום"));

        // RTL Left moves forward logically, Right moves backward logically.
        const string heb = "שָׁלוֹם צה\"ל עוֹלָם";
        int fwd = ReaderNavigation.NextOffset(heb, 0, Key.Left, KeyModifiers.Control, rtl: true);
        Assert.Equal("צה\"ל", heb.Substring(fwd, 4));

        int next = ReaderNavigation.NextOffset(heb, fwd, Key.Left, KeyModifiers.Control, rtl: true);
        Assert.Equal("עוֹלָם", heb[next..]);

        int back = ReaderNavigation.NextOffset(heb, next, Key.Right, KeyModifiers.Control, rtl: true);
        Assert.Equal(fwd, back);
    }

    [AvaloniaFact]
    public void ReaderTab_sets_RightToLeft_FlowDirection_for_Hebrew_and_LeftToRight_for_English()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        tab.Apply(SessionEvent.Preparing("שלום עולם, זו בדיקת קריאה בעברית.", 0));
        var textBlock = TestHelpers.GetPrivateField<SelectableTextBlock>(tab, "_text");
        Assert.Equal(FlowDirection.RightToLeft, textBlock.FlowDirection);
        Assert.Equal(TextAlignment.Right, textBlock.TextAlignment);

        tab.Apply(SessionEvent.Preparing("Hello world, this is English text.", 0));
        Assert.Equal(FlowDirection.LeftToRight, textBlock.FlowDirection);
        Assert.Equal(TextAlignment.Left, textBlock.TextAlignment);
    }

    // ----------------------------------------- VoicesTab multi-engine grouping & Hebrew Sample

    [AvaloniaFact]
    public async Task VoicesTab_groups_multi_engine_voices_shows_RAM_badges_and_samples_Hebrew_in_Hebrew()
    {
        using var tmp = new TempDirectory();
        var recorded = new List<Request>();
        var payload = new VoicesPayload(
            [
                TestHelpers.MakeVoice("supertonic:M1", "supertonic", "Supertonic", isDefault: true, language: "32 languages", sampleRate: 44100),
                TestHelpers.MakeVoice("piper:he_IL-shaul-medium", "piper", "shaul", languageCode: "he_IL", language: "Hebrew (Israel)", sampleRate: 22050),
                TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", languageCode: "en_US", language: "English (US)", sampleRate: 24000),
            ],
            [
                TestHelpers.MakeVoice("piper:en_US-lessac-medium", "piper", "lessac", installed: false, languageCode: "en_US", language: "English (US)", sampleRate: 22050),
                TestHelpers.MakeVoice("phonon:en_default", "phonon", "en_default", installed: false, languageCode: "en_US", language: "English", sampleRate: 24000),
            ],
            "/tmp/store");

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Voices => new Response { Ok = true, Voices = payload },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            _ => new Response { Ok = true },
        }, recorded);

        var tab = new VoicesTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var installed = TestHelpers.GetPrivateField<StackPanel>(tab, "_installed");
        var texts = TestHelpers.Descendants<TextBlock>(installed).Select(t => t.Text ?? "").ToList();

        // Engine group headers present AND RAM badges rendered!
        Assert.Contains(texts, t => t.StartsWith("Supertonic (", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.StartsWith("Piper (", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.StartsWith("Kokoro (", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("MB RAM", StringComparison.Ordinal));

        // Remove button present for Kokoro, Piper, and Supertonic!
        var kokoroRow = installed.Children.OfType<Panel>()
            .Single(r => r.Children.OfType<TextBlock>().Any(t => t.Text == "kokoro:af_heart"));
        Assert.Contains(TestHelpers.Descendants<Button>(kokoroRow), b => b.Content?.ToString() == "Remove");

        var stRow = installed.Children.OfType<Panel>()
            .Single(r => r.Children.OfType<TextBlock>().Any(t => t.Text == "supertonic:M1"));
        Assert.Contains(TestHelpers.Descendants<Button>(stRow), b => b.Content?.ToString() == "Remove");

        // Sampling the Hebrew Piper voice sends Hebrew text, NOT English!
        var hebRow = installed.Children.OfType<Panel>()
            .Single(r => r.Children.OfType<TextBlock>().Any(t => t.Text == "piper:he_IL-shaul-medium"));
        var sampleBtn = TestHelpers.Descendants<Button>(hebRow).Single(b => b.Content?.ToString() == "Sample");
        sampleBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await TestHelpers.FlushAsync();

        var seekReq = Assert.Single(recorded, r => r.Verb == RequestVerb.Seek);
        Assert.Contains('ש', seekReq.Text!);

        // Filtering by engine narrows both Installed and Available lists.
        var engineFilter = TestHelpers.GetPrivateField<ComboBox>(tab, "_engineFilter");
        engineFilter.SelectedItem = "kokoro";
        await TestHelpers.FlushAsync();
        Assert.Single(installed.Children.OfType<Panel>());
    }

    // ----------------------------------------- TuneTab capability-driven knobs

    [AvaloniaFact]
    public async Task TuneTab_enables_knobs_from_EngineCapabilities_and_sends_localized_test_text()
    {
        using var tmp = new TempDirectory();
        var recorded = new List<Request>();
        var voices = new VoicesPayload(
            [
                TestHelpers.MakeVoice("bluetts:he_default", "bluetts", "he_default", isDefault: true, languageCode: "he_IL", language: "Hebrew / English", sampleRate: 44100),
                TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", languageCode: "en_US", language: "English (US)", sampleRate: 24000),
            ],
            [],
            "/tmp/store");

        var cfg = TestHelpers.MakeConfig(tmp.Path) with { Voice = "bluetts:he_default", Language = "he" };
        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Voices => new Response { Ok = true, Voices = voices },
            RequestVerb.Config => new Response { Ok = true, Config = cfg },
            _ => new Response { Ok = true },
        }, recorded);

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        var precision = TestHelpers.GetPrivateField<ComboBox>(tab, "_precision");
        var scope = TestHelpers.GetPrivateField<ComboBox>(tab, "_scope");

        // Under Engine scope ("All BlueTTS voices"): supports CfgScale, Precision, TotalStep, Language; does NOT support RateClampCeiling!
        scope.SelectedItem = ((IReadOnlyList<PickerRow>)scope.ItemsSource!).Single(r => r.Value == "Engine");
        await TestHelpers.FlushAsync();

        Assert.True(fields["CfgScale"].IsEnabled);
        Assert.True(precision.IsEnabled);
        Assert.True(fields["TotalStep"].IsEnabled);
        Assert.True(fields["Language"].IsEnabled);
        Assert.False(fields["RateClampCeiling"].IsEnabled);

        // Save & Test for BlueTTS (Hebrew) sends Hebrew text!
        var testBtn = TestHelpers.FindButton(tab, "Save & test");
        testBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await TestHelpers.FlushAsync(8);

        var seekReq = Assert.Single(recorded, r => r.Verb == RequestVerb.Seek);
        Assert.Contains('ק', seekReq.Text!);

        // Switch engine to Kokoro -> Precision enabled; CfgScale, TotalStep, Language disabled!
        var engineCombo = TestHelpers.GetPrivateField<ComboBox>(tab, "_engine");
        var kokoroRow = ((IReadOnlyList<PickerRow>)engineCombo.ItemsSource!).Single(r => r.Value == "kokoro");
        engineCombo.SelectedItem = kokoroRow;
        await TestHelpers.FlushAsync();

        Assert.True(precision.IsEnabled);
        Assert.False(fields["CfgScale"].IsEnabled);
        Assert.False(fields["TotalStep"].IsEnabled);
        Assert.False(fields["Language"].IsEnabled);
    }

    // ----------------------------------------- StatusTab & ExportTab multi-engine

    [AvaloniaFact]
    public async Task StatusTab_displays_engine_precision_and_resident_RAM_without_spurious_language_for_Kokoro()
    {
        using var tmp = new TempDirectory();
        var status = new StatusPayload(
            SpeechState.Idle, false, true, "kokoro:af_heart", "en", "0.3.2",
            Engine: "kokoro", Precision: "int8", ResidentModelMb: 220, MaxResidentModelMb: 1500,
            LoadedEngines: ["kokoro:int8"]);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Status => new Response { Ok = true, Status = status },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            RequestVerb.Voices => new Response
            {
                Ok = true,
                Voices = new VoicesPayload(
                    [TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", isDefault: true, sampleRate: 24000)],
                    [], "/tmp/store"),
            },
            _ => new Response { Ok = true },
        });

        var reader = new ReaderTab(client);
        var tab = new StatusTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var body = TestHelpers.GetPrivateField<TextBlock>(tab, "_body");
        Assert.Contains("(kokoro, int8)", body.Text!);
        Assert.DoesNotContain("/ en", body.Text!);
        Assert.DoesNotContain("steps", body.Text!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("~220 / 1500 MB budget", body.Text!);
        Assert.Contains("kokoro:int8", body.Text!);
    }

    [AvaloniaFact]
    public async Task ExportTab_groups_voices_by_engine_and_filters_with_engine_combo()
    {
        var voices = new VoicesPayload(
            [
                TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", sampleRate: 24000),
                TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, sampleRate: 44100),
                TestHelpers.MakeVoice("piper:he_IL-shaul-medium", "piper", "shaul", sampleRate: 22050),
            ],
            [], "/tmp/store");

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Voices => new Response { Ok = true, Voices = voices },
            _ => new Response { Ok = true },
        });

        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var voiceCombo = TestHelpers.GetPrivateField<ComboBox>(tab, "_voice");
        var engineFilter = TestHelpers.GetPrivateField<ComboBox>(tab, "_engineFilter");

        // Wait for async Voices refresh to populate the combo (ItemsSource starts non-null with Default).
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (((voiceCombo.ItemsSource as IReadOnlyList<string>)?.Count ?? 0) < 4 && DateTime.UtcNow < deadline)
        {
            await TestHelpers.FlushAsync();
            await Task.Delay(15);
        }
        Assert.NotNull(voiceCombo.ItemsSource);

        var allItems = ((IReadOnlyList<string>)voiceCombo.ItemsSource!).ToList();
        // Ordered by EngineCapabilities.All: Default, Supertonic, Piper, Kokoro!
        Assert.Equal(4, allItems.Count);
        Assert.Equal("supertonic:M1", allItems[1]);
        Assert.Equal("piper:he_IL-shaul-medium", allItems[2]);
        Assert.Equal("kokoro:af_heart", allItems[3]);

        // Filter to kokoro only -> Default + kokoro:af_heart.
        engineFilter.SelectedItem = "kokoro";
        await TestHelpers.FlushAsync();
        var filtered = ((IReadOnlyList<string>)voiceCombo.ItemsSource!).ToList();
        Assert.Equal(2, filtered.Count);
        Assert.Equal("kokoro:af_heart", filtered[1]);
    }

    [AvaloniaFact]
    public async Task TuneTab_honors_typed_language_for_BlueTTS_SaveAndTest_and_skips_validation_of_disabled_fields()
    {
        using var tmp = new TempDirectory();
        var recorded = new List<Request>();
        var voices = new VoicesPayload(
            [
                TestHelpers.MakeVoice("bluetts:he_default", "bluetts", "he_default", isDefault: true, languageCode: "he_IL", language: "Hebrew / English", sampleRate: 44100),
            ],
            [],
            "/tmp/store");

        var cfg = TestHelpers.MakeConfig(tmp.Path) with { Voice = "bluetts:he_default", Language = "de" };
        // Seed a bogus out-of-range value in RateClampCeiling (disabled on BlueTTS) to confirm Save ignores disabled boxes!
        File.WriteAllText(Path.Combine(tmp.Path, "settings.json"), """
            {
              "VoiceId": "bluetts:he_default",
              "Language": "de",
              "RateClampCeiling": 99
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Voices => new Response { Ok = true, Voices = voices },
            RequestVerb.Config => new Response { Ok = true, Config = cfg },
            _ => new Response { Ok = true },
        }, recorded);

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var scope = TestHelpers.GetPrivateField<ComboBox>(tab, "_scope");
        scope.SelectedItem = ((IReadOnlyList<PickerRow>)scope.ItemsSource!).Single(r => r.Value == "Engine");
        await TestHelpers.FlushAsync();

        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        Assert.False(fields["RateClampCeiling"].IsEnabled);
        Assert.Equal("de", fields["Language"].Text);

        // Save & test must succeed despite RateClampCeiling=99 in disabled box AND speak German (not Hebrew)!
        var testBtn = TestHelpers.FindButton(tab, "Save & test");
        testBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await TestHelpers.FlushAsync(8);

        var seekReq = Assert.Single(recorded, r => r.Verb == RequestVerb.Seek);
        Assert.Equal(VoiceSampleText.ForLanguage("de", tuneTest: true), seekReq.Text);
    }

    [AvaloniaFact]
    public async Task ExportTab_initializes_voice_ItemsSource_immediately_and_survives_rapid_refreshes()
    {
        int voiceCalls = 0;
        var voices = new VoicesPayload(
            [TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", sampleRate: 24000)],
            [], "/tmp/store");

        var client = TestHelpers.CreateFakeClient(req =>
        {
            if (req.Verb == RequestVerb.Voices)
            {
                Interlocked.Increment(ref voiceCalls);
                return new Response { Ok = true, Voices = voices };
            }
            return new Response { Ok = true };
        });

        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        var voiceCombo = TestHelpers.GetPrivateField<ComboBox>(tab, "_voice");

        // Even BEFORE attaching to visual tree or running RefreshAsync, ItemsSource is initialized (never null)!
        Assert.NotNull(voiceCombo.ItemsSource);
        Assert.Single((IReadOnlyList<string>)voiceCombo.ItemsSource!);

        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync(6);
        Assert.True(Volatile.Read(ref voiceCalls) >= 1);
        Assert.Equal(2, ((IReadOnlyList<string>)voiceCombo.ItemsSource!).Count);
    }

    [Fact]
    public void DaemonClient_ResolveDaemonCommand_launches_AppImage_daemon_outside_UI_FUSE_mount()
    {
        const string img = "/home/me/Apps/VibeSuperTonic.AppImage";
        const string mountDir = "/tmp/.mount_VibeSu123456/usr/lib/vibesupertonic";

        // Inside an AppImage, must launch `<AppImage> daemon` so closing the UI does
        // not unmount the squashfs backing the running daemon's shared libraries (SIGBUS).
        var appImgPlan = DaemonClient.ResolveDaemonCommand(
            overrideExe: null,
            appImageEnv: img,
            baseDir: mountDir,
            flatpak: null,
            fileExists: p => p == img || p == Path.Combine(mountDir, "vibesupertonicd"));
        Assert.Null(appImgPlan.Error);
        Assert.Equal(img, appImgPlan.FileName);
        Assert.Equal(["daemon"], appImgPlan.Arguments);

        // Explicit VST_DAEMON override still wins.
        var overridePlan = DaemonClient.ResolveDaemonCommand(
            overrideExe: "/custom/vibesupertonicd",
            appImageEnv: img,
            baseDir: mountDir,
            flatpak: null,
            fileExists: p => p == "/custom/vibesupertonicd");
        Assert.Null(overridePlan.Error);
        Assert.Equal("/custom/vibesupertonicd", overridePlan.FileName);
        Assert.Empty(overridePlan.Arguments);

        // Outside an AppImage, launches the sibling binary as before.
        var tarballPlan = DaemonClient.ResolveDaemonCommand(
            overrideExe: null,
            appImageEnv: null,
            baseDir: "/opt/vibesupertonic",
            flatpak: null,
            fileExists: p => p == "/opt/vibesupertonic/vibesupertonicd");
        Assert.Null(tarballPlan.Error);
        Assert.Equal("/opt/vibesupertonic/vibesupertonicd", tarballPlan.FileName);
        Assert.Empty(tarballPlan.Arguments);
    }
}
