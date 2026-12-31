using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Core.Updates;
using VibeSuperTonic.Ui.Controls;
using VibeSuperTonic.Ui.Services;
using VibeSuperTonic.Ui.Views.Voices;
using Xunit;

namespace VibeSuperTonic.Ui.Tests;

public sealed class UniversalLayoutOverflowTests
{
    private const string LongPiperId = "piper:en_US-libritts_r_multilingual_extended_speaker_pack-medium";
    private const string LongNcPiperId = "piper:en_US-libritts_r_noncommercial_extended_catalog_voice-high";
    private const string LongBlueTtsId = "bluetts:custom_cloned_long_speaker_profile_01";

    public static IEnumerable<object[]> ViewportSizes() =>
    [
        [900d, 700d],
        [720d, 520d],
        [1280d, 800d],
    ];

    private static IReadOnlyList<string> Build109Speakers() =>
        Enumerable.Range(0, 109)
            .Select(i => $"Speaker_{i:D3}_Long_Descriptive_Voice_Profile_Name")
            .ToList();

    private static VoicesPayload BuildWorstCaseVoices(string storeRoot)
    {
        var speakers = Build109Speakers();
        return new VoicesPayload(
            [
                TestHelpers.MakeVoice(
                    LongPiperId, "piper", "LibriTTS-R Multilingual Extended",
                    isDefault: true,
                    languageCode: "en_US",
                    language: "English (United States)",
                    quality: "medium",
                    sampleRate: 22050,
                    bytes: 78_000_000,
                    licence: "MIT",
                    licenceClass: "mit",
                    speakers: 109,
                    speakerNames: speakers) with
                {
                    MeasurementStatus = MeasurementStatusExtensions.MeasuredString,
                    MeasurementSummary = "cpu, 8 threads, 84 ms, 0.19x RTF",
                },
                TestHelpers.MakeVoice(
                    LongBlueTtsId, "bluetts", "Custom Cloned Long Speaker Profile (cloned)",
                    languageCode: "en",
                    language: "Multilingual (EN/HE/ES/IT/DE/RU)",
                    quality: "int8",
                    sampleRate: 44100,
                    bytes: 185_000_000,
                    licence: "OpenRAIL-M",
                    licenceClass: "rail") with
                {
                    MeasurementStatus = MeasurementStatusExtensions.NeedsMeasurementString,
                },
            ],
            [
                TestHelpers.MakeVoice(
                    LongNcPiperId, "piper", "NonCommercial Extended Catalog Voice",
                    installed: false,
                    languageCode: "en_US",
                    language: "English (United States)",
                    quality: "high",
                    sampleRate: 22050,
                    bytes: 112_000_000,
                    licence: "CC-BY-NC-4.0 Non-Commercial Research Licence — attribution required",
                    licenceUrl: "https://example.org/licences/cc-by-nc-4.0/full-legal-text-for-research-voices",
                    licenceClass: "nc"),
                TestHelpers.MakeVoice(
                    "piper:de_DE-thorsten_emotional_extended_catalog-medium", "piper", "Thorsten Emotional",
                    installed: false,
                    languageCode: "de_DE",
                    language: "German (Germany)",
                    quality: "medium",
                    sampleRate: 22050,
                    bytes: 64_000_000,
                    licence: "MIT",
                    licenceClass: "mit"),
            ],
            storeRoot,
            CatalogRevision: "2026-12-31",
            BlueTtsHebrewInstalled: false,
            BlueTtsClonerInstalled: false);
    }

    private static ShortcutsPayload BuildShortcutsPayload(string desktop, string sandboxKind) => new(
        Mode: "auto",
        ActiveBackend: string.IsNullOrEmpty(sandboxKind) ? desktop : "sandbox",
        PortalVersion: 0,
        Desktop: desktop,
        SandboxKind: sandboxKind,
        HasDesktopBindings: true,
        AutostartEnabled: true,
        AutostartBackend: "xdg-autostart",
        SetupCommand: "/app/bin/sandbox-setup.sh bind",
        StatusNote: "Worst-case long status note explaining hotkey registration across desktop environments.",
        Bindings: ShortcutActions.All
            .Select(a => new ShortcutBindingEntry(a.Id, a.Label, a.DefaultDisplayShortcut, a.DefaultDisplayShortcut, a.CtlCommandArgs))
            .ToList());

    private static InstallCheck BuildWorstCaseInstallCheck() => new(
        Changes:
        [
            new InstallChange("app moved from /opt/old-vibesupertonic to /home/user/Apps/VibeSuperTonic", InstallImpact.Benchmark | InstallImpact.Calibration),
            new InstallChange("model store moved from /home/user/.local/share/vst to /mnt/fast/vst-models", InstallImpact.Benchmark),
        ],
        BenchmarkStale:
        [
            "measured on an older CPU configuration",
            "the model set has changed since it was measured",
        ],
        BrokenLaunchers:
        [
            "/usr/local/bin/vibesupertonic-launcher",
        ]);

    private static UpdateCheckResult BuildWorstCaseUpdateCheck() => new(
        Ok: true,
        CurrentVersion: "0.4.0",
        InstallKind: InstallKind.LinuxAppImage,
        ManagedExternally: false,
        CanSelfUpdate: true,
        UpdateAvailable: true,
        Skipped: false,
        FromCache: false,
        LatestVersion: "0.5.0",
        ReleaseUrl: "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/tag/v0.5.0",
        StatusMessage: "New release available");

    private static DaemonClient CreateWorstCaseClient(
        string dataDir,
        VoicesPayload voices,
        ShortcutsPayload shortcuts,
        Func<Request, Action<Response>, CancellationToken, Task<Response?>>? stream = null)
    {
        return TestHelpers.CreateAsyncFakeClient(
            (req, _) => Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Config => new Response
                {
                    Ok = true,
                    Config = TestHelpers.MakeConfig(dataDir, "cpu", 8, "benchmark") with
                    {
                        Voice = LongPiperId,
                        Install = BuildWorstCaseInstallCheck(),
                        ScreenReaderSteppedAside = true,
                    },
                },
                RequestVerb.Voices => new Response { Ok = true, Voices = voices },
                RequestVerb.Status => new Response
                {
                    Ok = true,
                    Status = TestHelpers.MakeStatus(
                        SpeechState.Speaking,
                        "Testing worst-case layout overflow across all tabs and banners.",
                        0, 7,
                        voice: LongPiperId,
                        version: "0.4.0"),
                },
                RequestVerb.Shortcuts => new Response { Ok = true, Shortcuts = shortcuts },
                RequestVerb.UpdateCheck => new Response { Ok = true, Update = BuildWorstCaseUpdateCheck() },
                RequestVerb.Diagnostics => new Response
                {
                    Ok = true,
                    Diagnostics = new SessionSnapshot
                    {
                        SchemaVersion = 1,
                        Pid = 4242,
                        ProcessName = "vibesupertonicd",
                        IsActive = true,
                        VoiceId = LongPiperId,
                        Engine = "piper",
                        Precision = "fp32",
                        Provider = "cpu",
                        OnnxThreads = 8,
                        ResidentModelMb = 320,
                        MaxResidentModelMb = 1500,
                        LoadedEngines = "piper",
                        RollingRtf = 0.19,
                        LastRtf = 0.18,
                        SampleTimeUtc = DateTime.UtcNow,
                    },
                },
                _ => new Response { Ok = true },
            }),
            stream);
    }

    private static void SeedWorstCaseFiles(string dir)
    {
        SettingsFile.Write(Path.Combine(dir, "settings.json"), new JsonObject
        {
            ["Voice"] = LongPiperId,
            ["LanguageVoices"] = new JsonObject
            {
                ["he"] = LongBlueTtsId,
                ["en"] = LongPiperId,
            },
        });
        File.WriteAllText(Path.Combine(dir, "pronunciations.json"), """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "Dr.", "Replace": "Doctor", "WholeWord": true, "CaseSensitive": true, "Notes": "Academic title expansion" },
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "SI mass unit" }
              ]
            }
            """);
    }

    private static async Task StartActiveSweepAsync(
        DaemonClient client,
        TaskCompletionSource<bool> sweepEntered,
        TaskCompletionSource<bool> releaseSweep,
        List<Task> backgroundTasks)
    {
        var coord = MeasurementCoordinator.For(client);
        await coord.RefreshVoicesAsync();
        var task = coord.MeasurePendingAsync(force: false);
        backgroundTasks.Add(task);
        await sweepEntered.Task;
        await TestHelpers.FlushAsync(4);
    }

    private static Func<Request, Action<Response>, CancellationToken, Task<Response?>> CreateGatedBenchmarkStream(
        TaskCompletionSource<bool> sweepEntered,
        TaskCompletionSource<bool> releaseSweep) =>
        async (req, onReply, ct) =>
        {
            string voice = req.Voice ?? LongBlueTtsId;
            onReply(new Response
            {
                Ok = true,
                BenchmarkStep = new BenchmarkStepEvent(voice, "bluetts", "warming_up", 1, 3, "cpu, 4 threads (long warm-up step description)", "cpu"),
            });
            onReply(new Response
            {
                Ok = true,
                Progress = new BenchmarkProgress(1, 3, new BenchmarkRow("cpu, 4 threads", 4, "cpu", 112.0, 0.23, 2.0, 0.14)),
                BenchmarkStep = new BenchmarkStepEvent(voice, "bluetts", "measuring_row", 1, 3, "cpu, 4 threads", "cpu", 112.0, 0.23),
            });
            sweepEntered.TrySetResult(true);
            try { await releaseSweep.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { }
            return new Response { Ok = false, Error = "cancelled" };
        };

    [AvaloniaTheory]
    [MemberData(nameof(ViewportSizes))]
    public async Task All_8_tabs_individually_fit_viewport_without_overflow_or_overlap(double width, double height)
    {
        using var tmp = new TempDirectory();
        SeedWorstCaseFiles(tmp.Path);
        var voices = BuildWorstCaseVoices(tmp.Path);
        var sweepEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSweep = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bgTasks = new List<Task>();

        var client = CreateWorstCaseClient(
            tmp.Path,
            voices,
            BuildShortcutsPayload("cinnamon", ""),
            CreateGatedBenchmarkStream(sweepEntered, releaseSweep));

        try
        {
            // 1. ReaderTab
            var reader = new ReaderTab(client);
            reader.ApplySnapshot(TestHelpers.MakeStatus(
                SpeechState.Speaking,
                "Long worst-case reading text with multiple sentences to verify ReaderTab layout and wrapping at narrow viewports.",
                0, 4, voice: LongPiperId));
            reader.ShowNotice("Sample notice message that wraps across lines when narrow.");
            using (var scope = TestHelpers.HostInWindow(reader, width, height))
            {
                await TestHelpers.FlushAsync(6);
                scope.Window.UpdateLayout();
                AssertLayoutValid(scope.Window, $"ReaderTab@{width}x{height}");
            }

            // 2. VoicesTab with active download ProgressBar at available index 0..2 + NON-COMMERCIAL + 109-speaker installed
            var voicesTab = new VoicesTab(client);
            voicesTab.TrackerForTest.TryBegin(LongNcPiperId);
            voicesTab.TrackerForTest.Update(new VoiceProgress(LongNcPiperId, "Downloading voice model…", 45_000_000, 100_000_000));
            using (var scope = TestHelpers.HostInWindow(voicesTab, width, height))
            {
                await TestHelpers.FlushAsync(6);
                scope.Window.UpdateLayout();

                var speakerCombo = TestHelpers.FindByName<ComboBox>(voicesTab.InstalledPanelForTest, $"Speaker for {LongPiperId}");
                Assert.True(speakerCombo.IsEffectivelyVisible);
                Assert.Equal(109, speakerCombo.ItemCount);

                var realizedBars = TestHelpers.Descendants<ProgressBar>(voicesTab.AvailableListForTest)
                    .Where(p => p.IsEffectivelyVisible)
                    .ToList();
                Assert.True(realizedBars.Count >= 1, $"Expected >=1 visible ProgressBar in AvailableList at {width}x{height}.");
                var visibleTexts = TestHelpers.Descendants<TextBlock>(voicesTab.AvailableListForTest)
                    .Where(t => t.IsEffectivelyVisible)
                    .Select(t => t.Text ?? "")
                    .ToList();
                Assert.Contains(visibleTexts, t => t.Contains("NON-COMMERCIAL use only", StringComparison.Ordinal));

                AssertLayoutValid(scope.Window, $"VoicesTab@{width}x{height}");
            }

            // 3. TuneTab with all 7 Expanders expanded, 109-speaker combo, and active MeasurementDashboardPanel
            await StartActiveSweepAsync(client, sweepEntered, releaseSweep, bgTasks);
            var tuneTab = new TuneTab(client);
            using (var scope = TestHelpers.HostInWindow(tuneTab, width, height))
            {
                await TestHelpers.FlushAsync(6);
                scope.Window.UpdateLayout();

                var expanders = TestHelpers.Descendants<Expander>(tuneTab).ToList();
                Assert.Equal(7, expanders.Count);
                Assert.All(expanders, e => Assert.True(e.IsExpanded));
                Assert.True(tuneTab.LayoutForTest.Speaker.IsEffectivelyVisible);
                Assert.True(tuneTab.LayoutForTest.Dashboard.ProgressBarForTest.IsVisible);

                AssertLayoutValid(scope.Window, $"TuneTab@{width}x{height}");
            }

            // 4. PronunciationsTab
            var pronTab = new PronunciationsTab(client);
            using (var scope = TestHelpers.HostInWindow(pronTab, width, height))
            {
                await TestHelpers.FlushAsync(6);
                scope.Window.UpdateLayout();
                AssertLayoutValid(scope.Window, $"PronunciationsTab@{width}x{height}");
            }

            // 5. ExportTab with Mp3 selected (lossy _bitrate + _formatNote visible)
            var exportTab = new ExportTab(client, reader) { DetectFfmpeg = () => (null, null) };
            using (var scope = TestHelpers.HostInWindow(exportTab, width, height))
            {
                await TestHelpers.FlushAsync(6);
                var formatCombo = TestHelpers.FindByName<ComboBox>(exportTab, "Output format");
                formatCombo.SelectedItem = ExportFormat.Mp3;
                await TestHelpers.FlushAsync(4);
                scope.Window.UpdateLayout();
                AssertLayoutValid(scope.Window, $"ExportTab(Mp3)@{width}x{height}");
            }

            // 6. ShortcutsTab: CinnamonLiveEdit AND SandboxedHostCommand
            var shortcutsCinnamon = new ShortcutsTab(client);
            using (var scope = TestHelpers.HostInWindow(shortcutsCinnamon, width, height))
            {
                await TestHelpers.FlushAsync(6);
                scope.Window.UpdateLayout();
                Assert.Contains(TestHelpers.Descendants<Button>(shortcutsCinnamon),
                    b => b.IsEffectivelyVisible && string.Equals(b.Content?.ToString(), "Set", StringComparison.Ordinal));
                AssertLayoutValid(scope.Window, $"ShortcutsTab(Cinnamon)@{width}x{height}");
            }

            var sandboxClient = CreateWorstCaseClient(tmp.Path, voices, BuildShortcutsPayload("gnome", "snap"));
            var shortcutsSandbox = new ShortcutsTab(sandboxClient);
            using (var scope = TestHelpers.HostInWindow(shortcutsSandbox, width, height))
            {
                await TestHelpers.FlushAsync(6);
                scope.Window.UpdateLayout();
                Assert.True(TestHelpers.FindByName<TextBox>(shortcutsSandbox, "Host setup command").IsEffectivelyVisible);
                Assert.True(TestHelpers.FindButton(shortcutsSandbox, "Copy setup command").IsEffectivelyVisible);
                AssertLayoutValid(scope.Window, $"ShortcutsTab(Sandbox)@{width}x{height}");
            }

            // 7. StatusTab
            var statusTab = new StatusTab(client, reader);
            using (var scope = TestHelpers.HostInWindow(statusTab, width, height))
            {
                await TestHelpers.FlushAsync(6);
                scope.Window.UpdateLayout();
                AssertLayoutValid(scope.Window, $"StatusTab@{width}x{height}");
            }

            // 8. AboutTab
            var aboutTab = new AboutTab(client);
            using (var scope = TestHelpers.HostInWindow(aboutTab, width, height))
            {
                await TestHelpers.FlushAsync(6);
                scope.Window.UpdateLayout();
                AssertLayoutValid(scope.Window, $"AboutTab@{width}x{height}");
            }
        }
        finally
        {
            releaseSweep.TrySetResult(true);
            MeasurementCoordinator.For(client).Cancel();
            await Task.WhenAll(bgTasks);
        }
    }

    [AvaloniaTheory]
    [MemberData(nameof(ViewportSizes))]
    public async Task FirstRunView_and_all_4_banners_solo_fit_viewport(double width, double height)
    {
        var firstRun = new FirstRunView("/tmp/app", "/tmp/store", "/tmp/store/very/long/models/path/for/layout/check");
        using (var scope = TestHelpers.HostInWindow(firstRun, width, height))
        {
            await TestHelpers.FlushAsync(4);
            scope.Window.UpdateLayout();
            AssertLayoutValid(scope.Window, $"FirstRunView@{width}x{height}");
        }

        var installBanner = new InstallBanner();
        installBanner.Show(BuildWorstCaseInstallCheck());
        using (var scope = TestHelpers.HostInWindow(installBanner, width, height))
        {
            await TestHelpers.FlushAsync(4);
            scope.Window.UpdateLayout();
            AssertLayoutValid(scope.Window, $"InstallBanner@{width}x{height}");
        }

        var updateBanner = new UpdateBanner();
        updateBanner.Show(BuildWorstCaseUpdateCheck());
        using (var scope = TestHelpers.HostInWindow(updateBanner, width, height))
        {
            await TestHelpers.FlushAsync(4);
            scope.Window.UpdateLayout();
            AssertLayoutValid(scope.Window, $"UpdateBanner@{width}x{height}");
        }

        var offlineBar = new EngineOfflineBar(() => null);
        offlineBar.Show(true);
        using (var scope = TestHelpers.HostInWindow(offlineBar, width, height))
        {
            await TestHelpers.FlushAsync(4);
            scope.Window.UpdateLayout();
            AssertLayoutValid(scope.Window, $"EngineOfflineBar@{width}x{height}");
        }

        var screenReaderBar = new ScreenReaderBar();
        screenReaderBar.Show(true);
        using (var scope = TestHelpers.HostInWindow(screenReaderBar, width, height))
        {
            await TestHelpers.FlushAsync(4);
            scope.Window.UpdateLayout();
            AssertLayoutValid(scope.Window, $"ScreenReaderBar@{width}x{height}");
        }
    }

    [AvaloniaTheory]
    [MemberData(nameof(ViewportSizes))]
    public async Task MainWindow_with_all_4_banners_visible_and_all_8_tabs_cycled_fits_viewport(double width, double height)
    {
        using var tmp = new TempDirectory();
        SeedWorstCaseFiles(tmp.Path);
        var voices = BuildWorstCaseVoices(tmp.Path);
        var client = CreateWorstCaseClient(tmp.Path, voices, BuildShortcutsPayload("cinnamon", ""));

        var window = new MainWindow(client)
        {
            Width = width,
            Height = height,
        };
        window.Show();
        client.RaiseConnectedChanged(true);
        client.RaiseSnapshotted(TestHelpers.MakeStatus(SpeechState.Speaking, "MainWindow layout test", 0, 4, voice: LongPiperId, version: "0.4.0"));
        await TestHelpers.FlushAsync(6);

        // Force all 4 banners visible simultaneously
        window.BannerForTest.Show(BuildWorstCaseInstallCheck());
        window.UpdateBannerForTest.Show(BuildWorstCaseUpdateCheck());
        window.OfflineBarForTest.Show(true);
        window.ScreenReaderBarForTest.Show(true);

        Assert.True(window.BannerForTest.IsVisible);
        Assert.True(window.UpdateBannerForTest.IsVisible);
        Assert.True(window.OfflineBarForTest.IsVisible);
        Assert.True(window.ScreenReaderBarForTest.IsVisible);

        try
        {
            for (int tabIndex = 0; tabIndex < window.TabsForTest.ItemCount; tabIndex++)
            {
                window.TabsForTest.SelectedIndex = tabIndex;
                await TestHelpers.FlushAsync(6);
                window.UpdateLayout();
                AssertLayoutValid(window, $"MainWindow(4Banners,Tab={tabIndex})@{width}x{height}");
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [MemberData(nameof(ViewportSizes))]
    public async Task Modal_dialogs_clamp_to_owner_bounds_and_keep_action_buttons_visible(double width, double height)
    {
        var owner = new Window { Width = width, Height = height };
        owner.Show();
        await TestHelpers.FlushAsync(4);

        try
        {
            var ncVoice = TestHelpers.MakeVoice(
                LongNcPiperId, "piper", "NonCommercial Extended Catalog Voice",
                installed: false,
                languageCode: "en_US",
                language: "English (United States)",
                quality: "high",
                sampleRate: 22050,
                bytes: 112_000_000,
                licence: "CC-BY-NC-4.0 Non-Commercial Research Licence — full legal notice for model evaluation and attribution requirements across platforms",
                licenceUrl: "https://example.org/licences/cc-by-nc-4.0/very/long/url/that/wraps/across/multiple/lines/on/narrow/screens",
                licenceClass: "nc");

            // Production path via BuildWindow + ShowDialog(owner) — NO test-side size overrides
            var licenceDialog = LicenceConfirmDialog.BuildWindow(ncVoice);
            var showTask = licenceDialog.ShowDialog(owner);
            await TestHelpers.FlushAsync(6);
            licenceDialog.UpdateLayout();
            try
            {
                double expectedMaxH = Math.Min(600, height - 40);
                Assert.True(licenceDialog.MaxHeight <= expectedMaxH + 0.5,
                    $"LicenceConfirmDialog MaxHeight {licenceDialog.MaxHeight} exceeded clamp {expectedMaxH}.");
                Assert.True(licenceDialog.Bounds.Width <= width + 0.5,
                    $"LicenceConfirmDialog width {licenceDialog.Bounds.Width} exceeded owner {width}.");
                Assert.True(licenceDialog.Bounds.Height <= height + 0.5,
                    $"LicenceConfirmDialog height {licenceDialog.Bounds.Height} exceeded owner {height}.");
                var sv = Assert.IsType<ScrollViewer>(licenceDialog.Content);
                Assert.True(sv.MaxHeight <= expectedMaxH + 0.5,
                    $"LicenceConfirmDialog ScrollViewer.MaxHeight {sv.MaxHeight} exceeded clamp {expectedMaxH}.");
                Assert.True(TestHelpers.FindButton(licenceDialog, "Download").IsEffectivelyVisible);
                Assert.True(TestHelpers.FindButton(licenceDialog, "Cancel").IsEffectivelyVisible);
                AssertLayoutValid(licenceDialog, $"LicenceConfirmDialog@{width}x{height}");
            }
            finally
            {
                licenceDialog.Close();
                await showTask;
            }

            // Production path for BlueTtsCloneDialog via BuildWindow + ShowDialog(owner) — NO test-side size overrides
            var cloneDialog = BlueTtsCloneDialog.BuildWindow(clonerInstalled: false, _ => true);
            var cloneTask = cloneDialog.ShowDialog(owner);
            await TestHelpers.FlushAsync(6);
            cloneDialog.UpdateLayout();
            try
            {
                double expectedMaxH = Math.Min(600, height - 40);
                Assert.True(cloneDialog.MaxHeight <= expectedMaxH + 0.5,
                    $"BlueTtsCloneDialog MaxHeight {cloneDialog.MaxHeight} exceeded clamp {expectedMaxH}.");
                Assert.True(cloneDialog.Bounds.Width <= width + 0.5,
                    $"BlueTtsCloneDialog width {cloneDialog.Bounds.Width} exceeded owner {width}.");
                Assert.True(cloneDialog.Bounds.Height <= height + 0.5,
                    $"BlueTtsCloneDialog height {cloneDialog.Bounds.Height} exceeded owner {height}.");
                var sv = Assert.IsType<ScrollViewer>(cloneDialog.Content);
                Assert.True(sv.MaxHeight <= expectedMaxH + 0.5,
                    $"BlueTtsCloneDialog ScrollViewer.MaxHeight {sv.MaxHeight} exceeded clamp {expectedMaxH}.");
                Assert.True(TestHelpers.FindButton(cloneDialog, "Clone voice").IsEffectivelyVisible);
                Assert.True(TestHelpers.FindButton(cloneDialog, "Cancel").IsEffectivelyVisible);
                AssertLayoutValid(cloneDialog, $"BlueTtsCloneDialog@{width}x{height}");
            }
            finally
            {
                cloneDialog.Close();
                await cloneTask;
            }
        }
        finally
        {
            owner.Close();
        }
    }

    private static void AssertLayoutValid(Window window, string context)
    {
        // 1. Zero horizontal StackPanels and zero wrapped TextBlocks inside horizontal StackPanels
        var horizontalStacks = TestHelpers.Descendants<StackPanel>(window)
            .Where(sp => sp.Orientation == Orientation.Horizontal && sp.IsEffectivelyVisible)
            .ToList();
        Assert.True(horizontalStacks.Count == 0,
            $"{context} contained {horizontalStacks.Count} horizontal StackPanel(s).");

        foreach (var tb in TestHelpers.Descendants<TextBlock>(window)
                     .Where(t => t.TextWrapping == TextWrapping.Wrap && t.IsEffectivelyVisible))
        {
            bool hasHorizAncestor = tb.GetVisualAncestors()
                .OfType<StackPanel>()
                .Any(sp => sp.Orientation == Orientation.Horizontal);
            Assert.False(hasHorizAncestor,
                $"Wrapped TextBlock '{tb.Text}' had horizontal StackPanel ancestor in {context}.");
        }

        // 2. Collect deduplicated top-level effectively visible interactive controls
        var collected = new List<Control>();
        var seen = new HashSet<Control>();
        foreach (var visual in window.GetVisualDescendants())
        {
            if (visual is not Control ctrl) continue;
            if (!IsTargetInteractiveControl(ctrl)) continue;
            if (!ctrl.IsEffectivelyVisible) continue;
            if (IsInternalTemplatePart(ctrl)) continue;
            if (seen.Add(ctrl))
                collected.Add(ctrl);
        }

        var clippedRects = new List<(Control Ctrl, Rect VisibleRect)>();

        foreach (var ctrl in collected)
        {
            Assert.True(ctrl.Bounds.Width > 0 && ctrl.Bounds.Height > 0,
                $"{context}: {DescribeControl(ctrl)} had non-positive bounds {ctrl.Bounds}.");

            var enclosingSv = ctrl.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault();
            if (enclosingSv is not null && enclosingSv.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled)
            {
                Visual viewportTarget = enclosingSv.GetVisualDescendants()
                    .OfType<ScrollContentPresenter>()
                    .FirstOrDefault() ?? (Visual)enclosingSv;
                var topLeft = ctrl.TranslatePoint(new Point(0, 0), viewportTarget);
                var bottomRight = ctrl.TranslatePoint(new Point(ctrl.Bounds.Width, ctrl.Bounds.Height), viewportTarget);
                Assert.NotNull(topLeft);
                Assert.NotNull(bottomRight);

                double viewportWidth = viewportTarget is ScrollContentPresenter scp && scp.Bounds.Width > 0
                    ? scp.Bounds.Width
                    : (enclosingSv.Viewport.Width > 0 ? enclosingSv.Viewport.Width : window.Bounds.Width);
                double left = Math.Min(topLeft!.Value.X, bottomRight!.Value.X);
                double right = Math.Max(topLeft.Value.X, bottomRight.Value.X);

                Assert.True(left >= -0.5,
                    $"{context}: {DescribeControl(ctrl)} left {left:F1} clipped (< 0) in ScrollViewer viewport ({viewportWidth:F1}).");
                Assert.True(right <= viewportWidth + 0.5,
                    $"{context}: {DescribeControl(ctrl)} right {right:F1} overflowed ScrollViewer viewport width {viewportWidth:F1}.");

                if (enclosingSv.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled)
                {
                    double viewportHeight = viewportTarget is ScrollContentPresenter scpH && scpH.Bounds.Height > 0
                        ? scpH.Bounds.Height
                        : (enclosingSv.Viewport.Height > 0 ? enclosingSv.Viewport.Height : window.Bounds.Height);
                    double top = Math.Min(topLeft.Value.Y, bottomRight.Value.Y);
                    double bottom = Math.Max(topLeft.Value.Y, bottomRight.Value.Y);
                    Assert.True(top >= -0.5,
                        $"{context}: {DescribeControl(ctrl)} top {top:F1} clipped (< 0) in non-scrolling ScrollViewer ({viewportHeight:F1}).");
                    Assert.True(bottom <= viewportHeight + 0.5,
                        $"{context}: {DescribeControl(ctrl)} bottom {bottom:F1} clipped (> {viewportHeight:F1}) in non-scrolling ScrollViewer.");
                }
            }
            else
            {
                var topLeft = ctrl.TranslatePoint(new Point(0, 0), window);
                var bottomRight = ctrl.TranslatePoint(new Point(ctrl.Bounds.Width, ctrl.Bounds.Height), window);
                Assert.NotNull(topLeft);
                Assert.NotNull(bottomRight);

                double left = Math.Min(topLeft!.Value.X, bottomRight!.Value.X);
                double right = Math.Max(topLeft.Value.X, bottomRight.Value.X);
                double top = Math.Min(topLeft.Value.Y, bottomRight.Value.Y);
                double bottom = Math.Max(topLeft.Value.Y, bottomRight.Value.Y);

                Assert.True(left >= -0.5 && right <= window.Bounds.Width + 0.5,
                    $"{context}: {DescribeControl(ctrl)} horizontal [{left:F1}..{right:F1}] overflowed window width {window.Bounds.Width:F1}.");
                Assert.True(top >= -0.5 && bottom <= window.Bounds.Height + 0.5,
                    $"{context}: {DescribeControl(ctrl)} vertical [{top:F1}..{bottom:F1}] overflowed window height {window.Bounds.Height:F1}.");
            }

            // Compute visible rect in Window coords clipped by all enclosing ScrollViewers
            var winTopLeft = ctrl.TranslatePoint(new Point(0, 0), window);
            var winBottomRight = ctrl.TranslatePoint(new Point(ctrl.Bounds.Width, ctrl.Bounds.Height), window);
            Assert.NotNull(winTopLeft);
            Assert.NotNull(winBottomRight);

            var rect = new Rect(
                Math.Min(winTopLeft!.Value.X, winBottomRight!.Value.X),
                Math.Min(winTopLeft.Value.Y, winBottomRight.Value.Y),
                Math.Abs(winBottomRight.Value.X - winTopLeft.Value.X),
                Math.Abs(winBottomRight.Value.Y - winTopLeft.Value.Y));

            foreach (var sv in ctrl.GetVisualAncestors().OfType<ScrollViewer>())
            {
                Visual vp = sv.GetVisualDescendants().OfType<ScrollContentPresenter>().FirstOrDefault() ?? (Visual)sv;
                var vpTl = vp.TranslatePoint(new Point(0, 0), window);
                var vpBr = vp.TranslatePoint(new Point(vp.Bounds.Width, vp.Bounds.Height), window);
                if (vpTl is not null && vpBr is not null)
                {
                    var vpRect = new Rect(
                        Math.Min(vpTl.Value.X, vpBr.Value.X),
                        Math.Min(vpTl.Value.Y, vpBr.Value.Y),
                        Math.Abs(vpBr.Value.X - vpTl.Value.X),
                        Math.Abs(vpBr.Value.Y - vpTl.Value.Y));
                    rect = rect.Intersect(vpRect);
                }
            }

            if (rect.Width > 1 && rect.Height > 1)
                clippedRects.Add((ctrl, rect));
        }

        // 3. Zero unintentional sibling overlaps
        for (int i = 0; i < clippedRects.Count; i++)
        {
            for (int j = i + 1; j < clippedRects.Count; j++)
            {
                var (c1, r1) = clippedRects[i];
                var (c2, r2) = clippedRects[j];
                if (r1.Deflate(0.5).Intersects(r2.Deflate(0.5)))
                {
                    Assert.Fail(
                        $"{context}: Sibling overlap between {DescribeControl(c1)} ({r1}) and {DescribeControl(c2)} ({r2}).");
                }
            }
        }
    }

    private static bool IsTargetInteractiveControl(Control c) =>
        c is Button or ComboBox or TextBox or CheckBox or ProgressBar or Slider;

    private static bool IsInternalTemplatePart(Control c)
    {
        if (c is ToggleButton and not CheckBox && c.TemplatedParent is Expander)
            return true;

        foreach (var anc in c.GetVisualAncestors())
        {
            if (anc is ScrollBar or Slider or ComboBox or TextBox or CheckBox or ProgressBar or Button)
                return true;
            if (c is ToggleButton and not CheckBox && anc is Expander && c.Name == "ExpanderHeader")
                return true;
        }
        return false;
    }

    private static string DescribeControl(Control c)
    {
        string name = Avalonia.Automation.AutomationProperties.GetName(c) ?? "";
        string text = c is Button b ? (b.Content?.ToString() ?? "") : "";
        return $"{c.GetType().Name}(Name='{name}', Text='{text}')";
    }
}
