using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Core.Updates;
using VibeSuperTonic.Ui.Controls;

namespace VibeSuperTonic.Ui.Tests;

public sealed class Phase3LayoutAndOnboardingTests
{
    [AvaloniaFact]
    public void UiControls_CheckBox_wraps_while_preserving_Content_ToString_and_AutomationName()
    {
        const string label = "Clean noisy formatting before speaking (URLs, Markdown, code blocks, emojis)";
        var box = Controls.Ui.CheckBox(label, isChecked: true);

        using var scope = TestHelpers.HostInWindow(box, width: 320, height: 200);
        Assert.True(box.IsChecked);
        Assert.Equal(label, box.Content?.ToString());
        Assert.Equal(label, AutomationProperties.GetName(box));

        var inner = Assert.IsType<WrappingTextBlock>(box.Content);
        Assert.Equal(TextWrapping.Wrap, inner.TextWrapping);
    }

    [AvaloniaFact]
    public void UiControls_Banner_FormRow_and_SelectableReadOnly_use_responsive_primitives()
    {
        var body = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = "Headline", TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "Details that should wrap cleanly at 720 px.", TextWrapping = TextWrapping.Wrap },
            },
        };
        var act1 = new Button { Content = "Action one" };
        var act2 = new Button { Content = "Action two" };

        var banner = Controls.Ui.Banner(
            Color.FromArgb(38, 220, 150, 0),
            Color.FromArgb(110, 220, 150, 0),
            body,
            act1,
            act2);
        banner.IsVisible = true;

        var row = Controls.Ui.FormRow(
            "Starter engine & voice",
            new TextBox { Text = "kokoro:af_heart" },
            "Pick any engine; voices can be added later.",
            new Button { Content = "Extra" });

        var ro = Controls.Ui.SelectableReadOnly("Diagnostic payload line");
        Assert.IsAssignableFrom<TextBlock>(ro);
        Assert.Equal(TextWrapping.Wrap, ro.TextWrapping);
        Assert.Equal("Diagnostic payload line", ro.Text);

        var root = new StackPanel { Spacing = 8, Children = { banner, row, ro } };
        using var scope = TestHelpers.HostInWindow(root, width: 720, height: 480);

        Assert.IsType<DockPanel>(banner.Child);
        Assert.Contains(TestHelpers.Descendants<WrapPanel>(banner), w => w.Orientation == Orientation.Horizontal);
        Assert.DoesNotContain(TestHelpers.Descendants<StackPanel>(banner), s => s.Orientation == Orientation.Horizontal);

        Assert.Equal(3, row.ColumnDefinitions.Count);
        Assert.True(row.ColumnDefinitions[0].Width.IsStar);
        Assert.True(row.ColumnDefinitions[1].Width.IsAuto);
        Assert.True(row.ColumnDefinitions[2].Width.IsStar);
        Assert.DoesNotContain(TestHelpers.Descendants<StackPanel>(row), s => s.Orientation == Orientation.Horizontal);
    }

    [AvaloniaFact]
    public void Banners_FirstRunView_and_DiagnosticsPanel_have_zero_wrapped_TextBlock_inside_horizontal_StackPanel()
    {
        var installBanner = new InstallBanner();
        installBanner.Show(new InstallCheck(
            [new InstallChange("the store directory moved from /old to /new", InstallImpact.Benchmark)],
            ["the model set has changed since it was measured"],
            ["/old/vst-ctl"]));

        var updateBanner = new UpdateBanner();
        updateBanner.Show(new UpdateCheckResult(
            Ok: true,
            CurrentVersion: "0.4.0",
            InstallKind: InstallKind.LinuxAppImage,
            ManagedExternally: false,
            CanSelfUpdate: true,
            UpdateAvailable: true,
            Skipped: false,
            FromCache: false,
            LatestVersion: "0.5.0",
            ReleaseUrl: "https://github.com/Hananel-Hazan/VibeSuperTonic/releases/tag/v0.5.0"));

        var offlineBar = new EngineOfflineBar(() => null);
        offlineBar.Show(true);

        var srBar = new ScreenReaderBar();
        srBar.Show(true);

        var firstRun = new FirstRunView("/tmp/app", "/tmp/store", "/tmp/store/models");
        var diag = new DiagnosticsPanel(TestHelpers.CreateFakeClient(_ => new Response { Ok = true }));

        foreach (Control control in new Control[] { installBanner, updateBanner, offlineBar, srBar, firstRun, diag })
        {
            using var scope = TestHelpers.HostInWindow(control, width: 720, height: 600);

            var horizontalStacks = TestHelpers.Descendants<StackPanel>(control)
                .Where(sp => sp.Orientation == Orientation.Horizontal)
                .ToList();
            Assert.Empty(horizontalStacks);

            foreach (var tb in TestHelpers.Descendants<TextBlock>(control).Where(t => t.TextWrapping == TextWrapping.Wrap))
            {
                bool hasHorizontalStackAncestor = tb.GetVisualAncestors()
                    .OfType<StackPanel>()
                    .Any(sp => sp.Orientation == Orientation.Horizontal);
                Assert.False(hasHorizontalStackAncestor, $"Wrapped TextBlock '{tb.Text}' had horizontal StackPanel ancestor in {control.GetType().Name}.");
            }
        }
    }

    [AvaloniaFact]
    public async Task DiagnosticsPanel_exposes_selectable_text_and_Copy_diagnostics_copies_to_clipboard()
    {
        var snapshot = new SessionSnapshot
        {
            SchemaVersion = 1,
            Pid = 4242,
            ProcessName = "vibesupertonicd",
            IsActive = false,
            VoiceId = "kokoro:af_heart",
            Engine = "kokoro",
            Precision = "int8",
            Provider = "cpu",
            OnnxThreads = 4,
            ResidentModelMb = 220,
            MaxResidentModelMb = 1500,
            LoadedEngines = "kokoro:int8",
            RollingRtf = 0.25,
            LastRtf = 0.24,
            SampleTimeUtc = DateTime.UtcNow,
        };

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Diagnostics
            ? new Response { Ok = true, Diagnostics = snapshot }
            : new Response { Ok = true });

        var panel = new DiagnosticsPanel(client);
        using var scope = TestHelpers.HostInWindow(panel, width: 720, height: 500);
        await TestHelpers.FlushAsync(6);

        var body = TestHelpers.GetPrivateField<SelectableTextBlock>(panel, "_body");
        Assert.IsAssignableFrom<TextBlock>(body);
        Assert.Contains("kokoro", body.Text ?? "", StringComparison.OrdinalIgnoreCase);

        var copyBtn = TestHelpers.FindButton(panel, "Copy diagnostics");
        TestHelpers.Click(copyBtn);
        await TestHelpers.FlushAsync(6);

        var clipboard = TopLevel.GetTopLevel(panel)?.Clipboard;
        if (clipboard is not null)
        {
            string? copied = await clipboard.TryGetTextAsync();
            Assert.Contains("kokoro", copied ?? "", StringComparison.OrdinalIgnoreCase);
            string statusTexts = string.Join("\n", TestHelpers.Descendants<TextBlock>(panel).Select(t => t.Text ?? ""));
            Assert.Contains("Copied diagnostics to clipboard.", statusTexts);
        }
    }

    [AvaloniaFact]
    public void FirstRunView_offers_all_5_engines_updates_licence_dynamically_and_requires_consent()
    {
        var view = new FirstRunView("/tmp/app", "/tmp/store", "/tmp/store/models");
        bool skipped = false;
        view.SkipToVoicesRequested += () => skipped = true;

        using var scope = TestHelpers.HostInWindow(view, width: 760, height: 720);

        var picker = TestHelpers.Descendants<ComboBox>(view).Single();
        var choices = Assert.IsAssignableFrom<IReadOnlyList<FirstRunView.StarterVoiceChoice>>(picker.ItemsSource);
        Assert.Equal(5, choices.Count);
        Assert.Contains(choices, c => c.EngineKey == "kokoro" && c.LicenceShort.Contains("Apache-2.0", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(choices, c => c.EngineKey == "phonon" && c.LicenceShort.Contains("Apache-2.0", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(choices, c => c.EngineKey == "piper" && c.LicenceShort.Contains("MIT", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(choices, c => c.EngineKey == "bluetts" && c.LicenceShort.Contains("MIT", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(choices, c => c.EngineKey == "supertonic" && c.LicenceShort.Contains("OpenRAIL-M", StringComparison.OrdinalIgnoreCase));

        var consentBox = TestHelpers.Descendants<CheckBox>(view).Single();
        var downloadBtn = TestHelpers.Descendants<Button>(view)
            .Single(b => (b.Content?.ToString() ?? "").StartsWith("Download ", StringComparison.Ordinal));
        var skipBtn = TestHelpers.Descendants<Button>(view)
            .Single(b => (b.Content?.ToString() ?? "").Contains("Skip Supertonic", StringComparison.Ordinal));

        Assert.False(consentBox.IsChecked == true);
        Assert.False(downloadBtn.IsEnabled);

        // Accepting consent for Kokoro enables Download.
        consentBox.IsChecked = true;
        Assert.True(downloadBtn.IsEnabled);

        // Switching to Supertonic updates licence text/URL and resets consent so explicit acceptance is required again.
        picker.SelectedItem = choices.Single(c => c.EngineKey == "supertonic");
        TestHelpers.FlushUi();
        Assert.False(consentBox.IsChecked == true);
        Assert.False(downloadBtn.IsEnabled);
        Assert.Contains("OpenRAIL-M", consentBox.Content?.ToString() ?? "");

        string allText = string.Join("\n", TestHelpers.Descendants<TextBlock>(view).Select(t => t.Text ?? ""));
        Assert.Contains("https://huggingface.co/Supertone/supertonic-3", allText);

        // Switching to Phonon updates licence URL to Phonon's Apache-2.0 repo.
        picker.SelectedItem = choices.Single(c => c.EngineKey == "phonon");
        TestHelpers.FlushUi();
        allText = string.Join("\n", TestHelpers.Descendants<TextBlock>(view).Select(t => t.Text ?? ""));
        Assert.Contains("https://huggingface.co/onnx-community/phonon-31m-en-ONNX", allText);

        // Secondary skip button works without accepting any licence.
        Assert.True(skipBtn.IsEnabled);
        TestHelpers.Click(skipBtn);
        Assert.True(skipped);
    }

    [AvaloniaFact]
    public async Task FirstRunView_installs_via_DaemonClient_VoiceInstall_streaming_IPC_and_reports_offline_cleanly()
    {
        var recorded = new List<Request>();
        var client = new DaemonClient(
            (req, _) =>
            {
                recorded.Add(req);
                return Task.FromResult<Response?>(new Response { Ok = true });
            },
            (req, onReply, _) =>
            {
                recorded.Add(req);
                onReply(new Response
                {
                    Ok = true,
                    VoiceProgress = new VoiceProgress(req.Voice ?? "", "model_quantized.onnx", 45_000_000, 90_000_000),
                });
                return Task.FromResult<Response?>(new Response
                {
                    Ok = true,
                    Voice = new VoiceActionPayload(req.Voice ?? "", Installed: true, Path: "/tmp/models/kokoro", Message: "Installed kokoro:af_heart."),
                });
            });

        var view = new FirstRunView("/tmp/nonexistent-manifest-dir", "/tmp/store", "/tmp/store/models", client);
        bool completed = false;
        view.Completed += () => completed = true;

        using (var scope = TestHelpers.HostInWindow(view, width: 760, height: 720))
        {
            var picker = TestHelpers.Descendants<ComboBox>(view).Single();
            var choices = (IReadOnlyList<FirstRunView.StarterVoiceChoice>)picker.ItemsSource!;
            picker.SelectedItem = choices.Single(c => c.EngineKey == "kokoro");

            var consentBox = TestHelpers.Descendants<CheckBox>(view).Single();
            consentBox.IsChecked = true;

            var downloadBtn = TestHelpers.Descendants<Button>(view)
                .Single(b => (b.Content?.ToString() ?? "").StartsWith("Download ", StringComparison.Ordinal));
            TestHelpers.Click(downloadBtn);
            await TestHelpers.FlushAsync(8);

            var installReq = Assert.Single(recorded, r => r.Verb == RequestVerb.VoiceInstall);
            Assert.Equal("kokoro:af_heart", installReq.Voice);
            Assert.True(installReq.AcceptLicence);
            Assert.True(completed);

            string logText = string.Join("\n", TestHelpers.Descendants<TextBlock>(view).Select(t => t.Text ?? ""));
            Assert.Contains("Installed kokoro:af_heart.", logText);
        }

        // Offline daemon (null streaming reply) reports a clear message without crashing or touching ModelDownloader.
        var offlineClient = TestHelpers.CreateAsyncFakeClient(
            (_, _) => Task.FromResult<Response?>(null),
            (_, _, _) => Task.FromResult<Response?>(null));
        var offlineView = new FirstRunView("/tmp/nonexistent", "/tmp/store", "/tmp/store/models", offlineClient);
        bool offlineCompleted = false;
        offlineView.Completed += () => offlineCompleted = true;

        using var offlineScope = TestHelpers.HostInWindow(offlineView, width: 760, height: 720);
        TestHelpers.Descendants<CheckBox>(offlineView).Single().IsChecked = true;
        var offlineBtn = TestHelpers.Descendants<Button>(offlineView)
            .Single(b => (b.Content?.ToString() ?? "").StartsWith("Download ", StringComparison.Ordinal));
        TestHelpers.Click(offlineBtn);
        await TestHelpers.FlushAsync(8);

        Assert.False(offlineCompleted);
        string offlineLog = string.Join("\n", TestHelpers.Descendants<TextBlock>(offlineView).Select(t => t.Text ?? ""));
        Assert.Contains("offline", offlineLog, StringComparison.OrdinalIgnoreCase);
    }
}
