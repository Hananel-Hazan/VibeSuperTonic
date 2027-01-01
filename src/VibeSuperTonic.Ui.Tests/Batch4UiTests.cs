using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using Xunit;

namespace VibeSuperTonic.Ui.Tests;

public sealed class Batch4UiTests
{
    private static ShortcutsPayload MakePayload(
        string mode = "auto",
        string backend = "portal",
        int portalVersion = 2,
        string desktop = "kde",
        string? sandboxKind = null,
        bool hasDesktopBindings = false,
        bool autostart = false)
    {
        var bindings = ShortcutActions.All
            .Select(a => new ShortcutBindingEntry(a.Id, a.Label, a.DefaultDisplayShortcut, a.DefaultDisplayShortcut, a.CtlCommandArgs))
            .ToList();

        return new ShortcutsPayload(
            Mode: mode,
            ActiveBackend: backend,
            PortalVersion: portalVersion,
            Desktop: desktop,
            SandboxKind: sandboxKind,
            HasDesktopBindings: hasDesktopBindings,
            AutostartEnabled: autostart,
            AutostartBackend: sandboxKind is null ? "xdg-desktop" : "portal",
            SetupCommand: sandboxKind is null ? null : "bash /snap/vibesupertonic/current/sandbox-setup.sh bind",
            StatusNote: $"Backend {backend}, portal v{portalVersion}.",
            Bindings: bindings);
    }

    [AvaloniaFact]
    public void ShortcutsTab_renders_correct_controls_across_portal_v2_v1_v0_sandbox_kde_and_cinnamon()
    {
        var client = new DaemonClient();
        var tab = new ShortcutsTab(client);
        var win = new Window { Content = tab, Width = 900, Height = 700 };
        win.Show();

        // 1. Portal v2 (Plasma 6 / GNOME 48+, sandboxed or unsandboxed)
        tab.ApplyPayload(MakePayload(backend: "portal", portalVersion: 2, desktop: "kde", sandboxKind: "flatpak"));
        var buttons = tab.GetVisualDescendants().OfType<Button>().Select(b => b.Content?.ToString()).ToList();
        Assert.Contains("Configure shortcuts…", buttons);
        Assert.Equal(ShortcutEditSurface.PortalV2Configure, ShortcutsTab.ChooseSurface(MakePayload(backend: "portal", portalVersion: 2)));

        // 2. Portal v1
        tab.ApplyPayload(MakePayload(backend: "portal", portalVersion: 1, desktop: "kde", sandboxKind: null));
        buttons = tab.GetVisualDescendants().OfType<Button>().Select(b => b.Content?.ToString()).ToList();
        Assert.Contains("Bind shortcuts via portal…", buttons);

        // 3. Unsandboxed Cinnamon (portal v0): live edit TextBoxes + Set buttons
        tab.ApplyPayload(MakePayload(backend: "desktop", portalVersion: 0, desktop: "cinnamon", sandboxKind: null));
        buttons = tab.GetVisualDescendants().OfType<Button>().Select(b => b.Content?.ToString()).ToList();
        Assert.Equal(8, buttons.Count(b => b == "Set"));
        Assert.Contains("Reset all to defaults", buttons);

        // 4. Legacy unsandboxed KDE (portal v0): Open KDE Shortcuts button
        tab.ApplyPayload(MakePayload(backend: "desktop", portalVersion: 0, desktop: "kde", sandboxKind: null));
        buttons = tab.GetVisualDescendants().OfType<Button>().Select(b => b.Content?.ToString()).ToList();
        Assert.Contains("Open KDE Shortcuts…", buttons);

        // 5. Sandboxed non-portal desktop: plain copyable sandbox-setup.sh bind command
        // (no unquoted backtick that hangs bash/zsh) plus a single-quoted --set hint below.
        tab.ApplyPayload(MakePayload(backend: "desktop", portalVersion: 0, desktop: "cinnamon", sandboxKind: "snap"));
        var setupBoxes = tab.GetVisualDescendants().OfType<TextBox>().Where(t => t.IsVisible).Select(t => t.Text).ToList();
        Assert.Contains(setupBoxes, t => t == "bash /snap/vibesupertonic/current/sandbox-setup.sh bind");
        Assert.DoesNotContain(setupBoxes, t => t is not null && t.Contains('`'));
        var visibleTexts = tab.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text ?? "").ToList();
        Assert.Contains(visibleTexts, t => t.Contains("--set 'Read=Ctrl+Alt+R'"));

        // Fallback when SetupCommand is blank must also avoid unquoted backticks.
        tab.ApplyPayload(MakePayload(backend: "desktop", portalVersion: 0, desktop: "cinnamon", sandboxKind: "flatpak") with { SetupCommand = null });
        setupBoxes = tab.GetVisualDescendants().OfType<TextBox>().Where(t => t.IsVisible).Select(t => t.Text).ToList();
        Assert.Contains(setupBoxes, t => t == "sandbox-setup.sh bind");
        Assert.DoesNotContain(setupBoxes, t => t is not null && t.Contains('`'));

        win.Close();
    }

    [AvaloniaFact]
    public async Task TuneTab_Mpris_toggles_round_trip_to_settings_json()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"vst-ui-mpris-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string settingsPath = Path.Combine(tempDir, "settings.json");
        try
        {
            var client = TestHelpers.CreateFakeClient(req => req.Verb switch
            {
                RequestVerb.Config => new Response
                {
                    Ok = true,
                    Config = new ConfigPayload(
                        tempDir, tempDir, tempDir, true, true, false, 0, false,
                        "supertonic:M1", "en", 8, 200, 100, 0, []),
                },
                RequestVerb.Voices => new Response
                {
                    Ok = true,
                    Voices = new VoicesPayload(
                        [new VoiceEntry("supertonic:M1", "supertonic", "M1", true, true)],
                        [], tempDir),
                },
                RequestVerb.Reload => Response.Success(),
                _ => Response.Success(),
            });

            var tab = new TuneTab(client);
            using var scope = TestHelpers.HostInWindow(tab);
            await tab.RefreshAsync();
            await TestHelpers.FlushAsync();

            var checkboxes = tab.GetVisualDescendants().OfType<CheckBox>().ToList();
            var mprisEnabled = checkboxes.Single(c => c.Content?.ToString()?.Contains("MPRIS2") == true);
            var mprisSnippet = checkboxes.Single(c => c.Content?.ToString()?.Contains("text snippet") == true);

            // Defaults: MprisEnabled = true, MprisShowTextSnippet = false.
            Assert.True(mprisEnabled.IsChecked);
            Assert.False(mprisSnippet.IsChecked);
            Assert.True(mprisSnippet.IsEnabled);

            mprisSnippet.IsChecked = true;
            var saveBtn = TestHelpers.FindButton(tab, "Save");
            saveBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await TestHelpers.FlushAsync(10);

            var saved = SettingsFile.Read(settingsPath);
            Assert.True(saved.Bool(SettingsSchema.MprisEnabledKey));
            Assert.True(saved.Bool(SettingsSchema.MprisShowTextSnippetKey));

            // Disabling MprisEnabled disables the snippet checkbox.
            mprisEnabled.IsChecked = false;
            Assert.False(mprisSnippet.IsEnabled);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task ReaderTab_paste_and_read_and_progress_readout_work()
    {
        var recorded = new List<Request>();
        var client = TestHelpers.CreateFakeClient(_ => Response.Success(), recorded);
        var tab = new ReaderTab(client)
        {
            ReadClipboardTextAsync = () => Task.FromResult<string?>("First sentence here. Second sentence follows. Third sentence ends."),
        };
        using var scope = TestHelpers.HostInWindow(tab);

        await tab.PasteAndReadAsync();
        Assert.Contains(recorded, r => r.Verb == RequestVerb.Seek && r.Text!.StartsWith("First sentence here."));

        string doc = "First sentence here. Second sentence follows. Third sentence ends.";
        tab.Apply(new VibeSuperTonic.Core.Session.SessionEvent
        {
            Kind = VibeSuperTonic.Core.Session.SessionEventKind.StateChanged,
            State = VibeSuperTonic.Core.Session.SpeechState.Preparing,
            Text = doc,
        });
        tab.Apply(new VibeSuperTonic.Core.Session.SessionEvent
        {
            Kind = VibeSuperTonic.Core.Session.SessionEventKind.StateChanged,
            State = VibeSuperTonic.Core.Session.SpeechState.Speaking,
        });
        tab.Apply(new VibeSuperTonic.Core.Session.SessionEvent
        {
            Kind = VibeSuperTonic.Core.Session.SessionEventKind.WordBoundary,
            SourceOffset = doc.IndexOf("Second", StringComparison.Ordinal),
            SourceLength = 6,
        });

        Assert.Contains("Sentence 2/3", tab.ProgressText);
        Assert.Contains("left", tab.ProgressText);

        tab.Apply(new VibeSuperTonic.Core.Session.SessionEvent
        {
            Kind = VibeSuperTonic.Core.Session.SessionEventKind.Paused,
        });
        Assert.Contains("paused", tab.ProgressText);
    }

    [AvaloniaFact]
    public async Task TuneTab_TextCleanup_round_trips_and_PronunciationsTab_preview_reflects_it()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"vst-ui-cleanup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string settingsPath = Path.Combine(tempDir, "settings.json");
        try
        {
            // Seed an unknown future key inside TextCleanup to verify preservation.
            File.WriteAllText(settingsPath, """
                {
                  "TextCleanup": {
                    "Enabled": true,
                    "Urls": "domain",
                    "FutureCustomRule": "keep-me"
                  }
                }
                """);

            var client = TestHelpers.CreateFakeClient(req => req.Verb switch
            {
                RequestVerb.Config => new Response
                {
                    Ok = true,
                    Config = new ConfigPayload(
                        tempDir, tempDir, tempDir, true, true, false, 0, true,
                        "supertonic:M1", "en", 8, 200, 100, 0, []),
                },
                RequestVerb.Voices => new Response
                {
                    Ok = true,
                    Voices = new VoicesPayload(
                        [new VoiceEntry("supertonic:M1", "supertonic", "M1", true, true)],
                        [], tempDir),
                },
                RequestVerb.Reload => Response.Success(),
                _ => Response.Success(),
            });

            var tune = new TuneTab(client);
            using (TestHelpers.HostInWindow(tune))
            {
                await tune.RefreshAsync();
                await TestHelpers.FlushAsync();

                var checkboxes = tune.GetVisualDescendants().OfType<CheckBox>().ToList();
                var splitIds = checkboxes.Single(c => c.Content?.ToString()?.Contains("camelCase") == true);
                Assert.False(splitIds.IsChecked);

                splitIds.IsChecked = true;
                var saveBtn = TestHelpers.FindButton(tune, "Save");
                saveBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await TestHelpers.FlushAsync(10);

                var saved = SettingsFile.Read(settingsPath);
                var tc = saved[SettingsSchema.TextCleanupKey] as System.Text.Json.Nodes.JsonObject;
                Assert.NotNull(tc);
                Assert.Equal("domain", tc!.String("Urls"));
                Assert.True(tc.Bool("SplitIdentifiers"));
                Assert.Equal("keep-me", tc.String("FutureCustomRule"));
            }

            // Verify PronunciationsTab live preview reflects settings.json TextCleanup!
            var pronTab = new PronunciationsTab(client);
            using (TestHelpers.HostInWindow(pronTab))
            {
                await pronTab.RefreshAsync();
                await TestHelpers.FlushAsync();

                var boxes = pronTab.GetVisualDescendants().OfType<TextBox>().ToList();
                var sampleBox = boxes.First(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Sample text to preview the rules on");
                sampleBox.Text = "See https://github.com/org/repo and getUserName";
                pronTab.FlushPreviewDebounceForTest();
                await TestHelpers.FlushAsync();

                var texts = pronTab.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToList();
                Assert.Contains(texts, t => t.Contains("link to github.com") && t.Contains("get User Name"));
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
