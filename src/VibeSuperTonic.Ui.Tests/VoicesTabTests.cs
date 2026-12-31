using System.Collections;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Ui.Tests;

public sealed class VoicesTabTests
{
    private static VoicesPayload TwoVoicesPayload() => new(
        [
            TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100),
            TestHelpers.MakeVoice("piper:en_GB-cori-high", "piper", "cori-high", languageCode: "en_GB", language: "en_GB", quality: "high", speakers: 2, speakerNames: ["Alice", "Bob"]),
        ],
        [
            TestHelpers.MakeVoice("piper:en_US-ljspeech-high", "piper", "ljspeech-high", installed: false, languageCode: "en_US", language: "en_US", quality: "high", bytes: 20_000_000, licenceUrl: "https://example.org"),
        ],
        "/tmp/store",
        "rev-1",
        null);

    private static DaemonClient CreateVoicesClient(
        string dataDir,
        IList<Request> sent,
        Func<Request, Response?>? overrideHandler = null)
    {
        return TestHelpers.CreateFakeClient(req =>
        {
            if (overrideHandler?.Invoke(req) is { } r) return r;
            return req.Verb switch
            {
                RequestVerb.Voices => new Response { Ok = true, Voices = TwoVoicesPayload() },
                RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(dataDir) },
                _ => new Response { Ok = true },
            };
        }, sent);
    }

    [AvaloniaFact]
    public async Task VoicesTab_Remove_preserves_refusal_status_after_Refresh()
    {
        using var tmp = new TempDirectory();
        var sent = new List<Request>();
        var client = CreateVoicesClient(tmp.Path, sent, req =>
            req.Verb == RequestVerb.VoiceRemove
                ? new Response { Ok = false, Error = "cannot remove the default voice." }
                : null);

        var tab = new VoicesTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var removeBtn = TestHelpers.FindButton(tab, "Remove");
        TestHelpers.Click(removeBtn);
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("cannot remove the default voice.", status.Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_Use_preserves_status_after_Refresh()
    {
        using var tmp = new TempDirectory();
        var sent = new List<Request>();
        var client = CreateVoicesClient(tmp.Path, sent);

        var tab = new VoicesTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var useBtn = TestHelpers.FindButton(tab, "Use");
        TestHelpers.Click(useBtn);
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("will be used from the next utterance.", status.Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_Sample_sends_interrupting_Seek_at_offset_0_and_surfaces_error()
    {
        using var tmp = new TempDirectory();
        var sent = new List<Request>();
        var client = CreateVoicesClient(tmp.Path, sent, req =>
            req.Verb is RequestVerb.Seek or RequestVerb.Speak
                ? new Response { Ok = false, Error = "voice busy right now" }
                : null);

        var tab = new VoicesTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var sampleBtn = TestHelpers.FindButton(tab, "Sample");
        TestHelpers.Click(sampleBtn);
        await TestHelpers.FlushAsync();

        var req = Assert.Single(sent, r => r.Verb is RequestVerb.Seek or RequestVerb.Speak);
        Assert.Equal(RequestVerb.Seek, req.Verb);
        Assert.Equal(0, req.Offset);

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("voice busy right now", status.Text);
    }

    [AvaloniaFact]
    public void VoicesTab_status_wraps_inside_non_horizontal_StackPanel()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new VoicesTab(client);
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");

        Assert.Equal(TextWrapping.Wrap, status.TextWrapping);
        Assert.False(status.Parent is StackPanel sp && sp.Orientation == Avalonia.Layout.Orientation.Horizontal);
    }

    [AvaloniaFact]
    public async Task VoicesTab_InstallAsync_progress_survives_Render_and_preserves_calibration_notice()
    {
        using var tmp = new TempDirectory();
        var streamGate = new TaskCompletionSource<Response?>();
        Action<Response>? emitProgress = null;

        var client = TestHelpers.CreateAsyncFakeClient(
            (req, _) => Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Voices => new Response { Ok = true, Voices = TwoVoicesPayload() },
                RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
                _ => new Response { Ok = true },
            }),
            (_, onReply, _) =>
            {
                emitProgress = onReply;
                return streamGate.Task;
            });

        var tab = new VoicesTab(client)
        {
            ConfirmLicenceForTest = _ => Task.FromResult(true),
        };
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var downloadBtn = TestHelpers.FindButton(tab, "Download");
        TestHelpers.Click(downloadBtn);
        await TestHelpers.FlushAsync();

        Assert.NotNull(emitProgress);
        emitProgress(new Response
        {
            Ok = true,
            VoiceProgress = new VoiceProgress("en_US-ljspeech-high", "model.onnx", 2 * 1024 * 1024, 10 * 1024 * 1024),
        });
        await TestHelpers.FlushAsync();

        // Filter search triggers Render(), rebuilding AvailableRow controls while download is active
        var search = TestHelpers.GetPrivateField<TextBox>(tab, "_search");
        search.Text = "ljspeech";
        tab.FlushSearchDebounceForTest();
        await TestHelpers.FlushAsync();

        var rebuiltButton = TestHelpers.FindButton(tab, "Downloading…");
        Assert.False(rebuiltButton.IsEnabled);
        var available = TestHelpers.GetPrivateField<ItemsControl>(tab, "_availableList");
        var rebuiltBar = TestHelpers.Descendants<ProgressBar>(available).Single();
        Assert.True(rebuiltBar.IsVisible);
        Assert.Equal(0.2, rebuiltBar.Value, precision: 3);

        // Next progress update must target the newly rebound row, not the detached old controls
        emitProgress(new Response
        {
            Ok = true,
            VoiceProgress = new VoiceProgress("en_US-ljspeech-high", "model.onnx", 5 * 1024 * 1024, 10 * 1024 * 1024),
        });
        await TestHelpers.FlushAsync();
        Assert.Equal(0.5, rebuiltBar.Value, precision: 3);

        streamGate.SetResult(new Response
        {
            Ok = true,
            Voice = new VoiceActionPayload("piper:en_US-ljspeech-high", true, "/tmp/store/voice", "installed."),
            Notice = "measuring this voice's rate curve...",
        });
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("installed.", status.Text);
        Assert.Contains("measuring this voice's rate curve...", status.Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_StaleRefresh_after_Remove_does_not_clobber_refusal_status_or_list()
    {
        using var tmp = new TempDirectory();
        var staleVoicesGate = new TaskCompletionSource<Response?>();
        bool gateNextVoices = false;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Voices)
            {
                if (gateNextVoices)
                {
                    gateNextVoices = false;
                    return staleVoicesGate.Task;
                }
                return Task.FromResult<Response?>(new Response { Ok = true, Voices = TwoVoicesPayload() });
            }
            if (req.Verb == RequestVerb.Config)
                return Task.FromResult<Response?>(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
            if (req.Verb == RequestVerb.VoiceRemove)
                return Task.FromResult<Response?>(new Response { Ok = false, Error = "cannot remove the default voice." });
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new VoicesTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Voices", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        gateNextVoices = true;
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Remove"));
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("cannot remove the default voice.", status.Text);

        staleVoicesGate.SetResult(new Response { Ok = true, Voices = TwoVoicesPayload() });
        await TestHelpers.FlushAsync();

        Assert.Contains("cannot remove the default voice.", status.Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_TabControl_switch_stale_RefreshAsync_after_Use_does_not_revert_default_dot_or_status()
    {
        using var tmp = new TempDirectory();
        var staleVoicesGate = new TaskCompletionSource<Response?>();
        bool gateNextVoices = false;
        bool coriIsDefault = false;

        VoicesPayload CurrentVoices() => new(
            [
                TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: !coriIsDefault, language: "en", sampleRate: 44100),
                TestHelpers.MakeVoice("piper:en_GB-cori-high", "piper", "cori-high", isDefault: coriIsDefault, languageCode: "en_GB", language: "en_GB", quality: "high", speakers: 2, speakerNames: ["Alice", "Bob"]),
            ],
            [],
            "/tmp/store",
            "rev-1",
            null);

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Voices)
            {
                if (gateNextVoices)
                {
                    gateNextVoices = false;
                    return staleVoicesGate.Task;
                }
                return Task.FromResult<Response?>(new Response { Ok = true, Voices = CurrentVoices() });
            }
            if (req.Verb == RequestVerb.Config)
                return Task.FromResult<Response?>(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new VoicesTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Voices", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        gateNextVoices = true;
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        coriIsDefault = true;
        var coriUseBtn = TestHelpers.Descendants<Button>(tab)
            .Single(b => AutomationProperties.GetName(b) == "Use piper:en_GB-cori-high");
        TestHelpers.Click(coriUseBtn);
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("will be used from the next utterance.", status.Text);

        staleVoicesGate.SetResult(new Response
        {
            Ok = true,
            Voices = new VoicesPayload(
                [
                    TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100),
                    TestHelpers.MakeVoice("piper:en_GB-cori-high", "piper", "cori-high", isDefault: false, languageCode: "en_GB", language: "en_GB", quality: "high", speakers: 2, speakerNames: ["Alice", "Bob"]),
                ],
                [],
                "/tmp/store",
                "rev-1",
                null),
        });
        await TestHelpers.FlushAsync();

        Assert.Contains("will be used from the next utterance.", status.Text);
        var installed = TestHelpers.GetPrivateField<StackPanel>(tab, "_installed");
        var coriRow = installed.Children.OfType<Panel>().First(r =>
            r.Children.OfType<TextBlock>().Any(t => t.Text == "piper:en_GB-cori-high"));
        Assert.Equal("●", coriRow.Children.OfType<TextBlock>().First().Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_Sample_and_Use_status_isolation_against_overlapping_RefreshAsync()
    {
        using var tmp = new TempDirectory();
        var configGate = new TaskCompletionSource<Response?>();
        var seekGate = new TaskCompletionSource<Response?>();
        bool gateNextConfig = false;
        bool gateNextSeek = false;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Voices)
                return Task.FromResult<Response?>(new Response { Ok = true, Voices = TwoVoicesPayload() });
            if (req.Verb == RequestVerb.Config)
            {
                if (gateNextConfig)
                {
                    gateNextConfig = false;
                    return configGate.Task;
                }
                return Task.FromResult<Response?>(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
            }
            if (req.Verb == RequestVerb.Seek)
            {
                if (gateNextSeek)
                {
                    gateNextSeek = false;
                    return seekGate.Task;
                }
                return Task.FromResult<Response?>(new Response { Ok = false, Error = "voice busy right now" });
            }
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new VoicesTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Voices", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        // (a) Slow RefreshAsync (Config gated) overlapped by Sample returning error
        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        gateNextConfig = true;
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Sample"));
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("voice busy right now", status.Text);

        configGate.SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
        await TestHelpers.FlushAsync();
        Assert.Contains("voice busy right now", status.Text);

        // (b) Slow Sample (Seek gated) overlapped by Use
        gateNextSeek = true;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Sample"));
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Use"));
        await TestHelpers.FlushAsync();
        Assert.Contains("will be used from the next utterance.", status.Text);

        seekGate.SetResult(new Response { Ok = false, Error = "stale sample error" });
        await TestHelpers.FlushAsync();
        Assert.Contains("will be used from the next utterance.", status.Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_InstallAsync_late_progress_post_after_completion_does_not_overwrite_tracker()
    {
        using var tmp = new TempDirectory();
        Action<Response>? emitProgress = null;

        var client = TestHelpers.CreateAsyncFakeClient(
            (req, _) => Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Voices => new Response { Ok = true, Voices = TwoVoicesPayload() },
                RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
                _ => new Response { Ok = true },
            }),
            (_, onReply, _) =>
            {
                emitProgress = onReply;
                // Queue a progress update right before returning the completed task synchronously
                onReply(new Response
                {
                    Ok = true,
                    VoiceProgress = new VoiceProgress("en_US-ljspeech-high", "model.onnx", 5 * 1024 * 1024, 10 * 1024 * 1024),
                });
                return Task.FromResult<Response?>(new Response
                {
                    Ok = true,
                    Voice = new VoiceActionPayload("piper:en_US-ljspeech-high", true, "/tmp/store/voice", "installed."),
                });
            });

        var tab = new VoicesTab(client)
        {
            ConfirmLicenceForTest = _ => Task.FromResult(true),
        };
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Download"));
        await TestHelpers.FlushAsync();

        // Also invoke captured callback after completion
        emitProgress?.Invoke(new Response
        {
            Ok = true,
            VoiceProgress = new VoiceProgress("en_US-ljspeech-high", "model.onnx", 9 * 1024 * 1024, 10 * 1024 * 1024),
        });
        await TestHelpers.FlushAsync();

        var tracker = TestHelpers.GetPrivateField<VoiceDownloadTracker>(tab, "_tracker");
        Assert.False(tracker.IsActive);
        Assert.Equal("", tracker.StatusText);
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("installed.", status.Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_UseAsync_concurrent_TabControl_switch_during_Refresh_preserves_Use_status()
    {
        using var tmp = new TempDirectory();
        var voicesGate = new TaskCompletionSource<Response?>();
        bool gateNextVoices = false;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Voices)
            {
                if (gateNextVoices)
                {
                    gateNextVoices = false;
                    return voicesGate.Task;
                }
                return Task.FromResult<Response?>(new Response { Ok = true, Voices = TwoVoicesPayload() });
            }
            if (req.Verb == RequestVerb.Config)
                return Task.FromResult<Response?>(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new VoicesTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Voices", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        gateNextVoices = true;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Use"));
        await TestHelpers.FlushAsync();

        // Concurrent TabControl switch triggers AttachedToVisualTree -> RefreshAsync(null)
        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        voicesGate.SetResult(new Response { Ok = true, Voices = TwoVoicesPayload() });
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("will be used from the next utterance.", status.Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_RemoveAsync_concurrent_TabControl_switch_during_Refresh_preserves_refusal()
    {
        using var tmp = new TempDirectory();
        var voicesGate = new TaskCompletionSource<Response?>();
        bool gateNextVoices = false;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Voices)
            {
                if (gateNextVoices)
                {
                    gateNextVoices = false;
                    return voicesGate.Task;
                }
                return Task.FromResult<Response?>(new Response { Ok = true, Voices = TwoVoicesPayload() });
            }
            if (req.Verb == RequestVerb.Config)
                return Task.FromResult<Response?>(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
            if (req.Verb == RequestVerb.VoiceRemove)
                return Task.FromResult<Response?>(new Response { Ok = false, Error = "cannot remove the default voice." });
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new VoicesTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Voices", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        gateNextVoices = true;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Remove"));
        await TestHelpers.FlushAsync();

        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        voicesGate.SetResult(new Response { Ok = true, Voices = TwoVoicesPayload() });
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("cannot remove the default voice.", status.Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_InstallAsync_concurrent_TabControl_switch_during_Refresh_preserves_calibration_notice()
    {
        using var tmp = new TempDirectory();
        var voicesGate = new TaskCompletionSource<Response?>();
        bool gateNextVoices = false;

        var client = TestHelpers.CreateAsyncFakeClient(
            (req, _) =>
            {
                if (req.Verb == RequestVerb.Voices)
                {
                    if (gateNextVoices)
                    {
                        gateNextVoices = false;
                        return voicesGate.Task;
                    }
                    return Task.FromResult<Response?>(new Response { Ok = true, Voices = TwoVoicesPayload() });
                }
                if (req.Verb == RequestVerb.Config)
                    return Task.FromResult<Response?>(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
                return Task.FromResult<Response?>(new Response { Ok = true });
            },
            (_, _, _) =>
            {
                gateNextVoices = true;
                return Task.FromResult<Response?>(new Response
                {
                    Ok = true,
                    Voice = new VoiceActionPayload("piper:en_US-ljspeech-high", true, "/tmp/store/voice", "installed."),
                    Notice = "measuring this voice's rate curve...",
                });
            });

        var tab = new VoicesTab(client)
        {
            ConfirmLicenceForTest = _ => Task.FromResult(true),
        };
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Voices", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Download"));
        await TestHelpers.FlushAsync();

        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        voicesGate.SetResult(new Response { Ok = true, Voices = TwoVoicesPayload() });
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("installed.", status.Text);
        Assert.Contains("measuring this voice's rate curve...", status.Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_doubleClick_Use_and_Remove_with_concurrent_TabControl_switch_preserves_final_status()
    {
        using var tmp = new TempDirectory();
        var useGate = new TaskCompletionSource<Response?>();
        var removeGate = new TaskCompletionSource<Response?>();
        int gateMode = 0;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Voices)
            {
                if (gateMode == 1) { gateMode = 0; return useGate.Task; }
                if (gateMode == 2) { gateMode = 0; return removeGate.Task; }
                return Task.FromResult<Response?>(new Response { Ok = true, Voices = TwoVoicesPayload() });
            }
            if (req.Verb == RequestVerb.Config)
                return Task.FromResult<Response?>(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
            if (req.Verb == RequestVerb.VoiceRemove)
                return Task.FromResult<Response?>(new Response { Ok = false, Error = "cannot remove the default voice." });
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new VoicesTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Voices", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        gateMode = 1;
        TestHelpers.Click(TestHelpers.Descendants<Button>(tab)
            .Single(b => AutomationProperties.GetName(b) == "Use piper:en_GB-cori-high"));
        await TestHelpers.FlushAsync();

        gateMode = 2;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Remove"));
        await TestHelpers.FlushAsync();

        // Concurrent TabControl switch while both force refreshes are active
        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        // Resolve first Use gate, then Remove gate
        useGate.SetResult(new Response { Ok = true, Voices = TwoVoicesPayload() });
        await TestHelpers.FlushAsync();
        removeGate.SetResult(new Response { Ok = true, Voices = TwoVoicesPayload() });
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("cannot remove the default voice.", status.Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_non_NC_licence_text_leaves_Foreground_unset_and_NC_uses_OrangeRed()
    {
        // #155: explicit Foreground = null sets LocalValue(null) in Avalonia 11,
        // hiding licence text on all 55 non-NC voices instead of inheriting theme foreground.
        using var tmp = new TempDirectory();
        var payload = new VoicesPayload(
            [TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100)],
            [
                TestHelpers.MakeVoice("piper:en_US-lessac-medium", "piper", "lessac-medium",
                    installed: false, languageCode: "en_US", language: "en_US", quality: "medium",
                    bytes: 10_000_000, licence: "MIT", licenceClass: "permissive", licenceUrl: "https://example.org/mit"),
                TestHelpers.MakeVoice("piper:en_US-nc-medium", "piper", "nc-medium",
                    installed: false, languageCode: "en_US", language: "en_US", quality: "medium",
                    bytes: 10_000_000, licence: "CC-BY-NC-4.0", licenceClass: "nc", licenceUrl: "https://example.org/nc"),
            ],
            "/tmp/store",
            "rev-1",
            null);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Voices => new Response { Ok = true, Voices = payload },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            _ => new Response { Ok = true },
        });

        var tab = new VoicesTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var available = TestHelpers.GetPrivateField<ItemsControl>(tab, "_availableList");
        var blocks = TestHelpers.Descendants<TextBlock>(available).ToList();

        var mitBlock = Assert.Single(blocks, b => b.Text == "MIT");
        Assert.False(mitBlock.IsSet(TextBlock.ForegroundProperty),
            "Non-NC licence TextBlock must leave Foreground unset so it inherits the theme brush.");

        var ncBlock = Assert.Single(blocks, b => b.Text == "NON-COMMERCIAL use only");
        Assert.Equal(Brushes.OrangeRed, ncBlock.Foreground);
    }

    [AvaloniaFact]
    public async Task VoicesTab_Supertonic_Remove_and_Download_send_verbs_and_language_filter_matches_multilingual()
    {
        using var tmp = new TempDirectory();
        var sent = new List<Request>();
        bool f2Installed = true;

        VoicesPayload BuildPayload() => new(
            f2Installed
                ? [
                    TestHelpers.MakeVoice("supertonic:F2", "supertonic", "F2 (Female)", isDefault: false, language: "31 languages", sampleRate: 44100, speakers: 1, speakerNames: ["F2"]),
                    TestHelpers.MakeVoice("piper:en_US-lessac-medium", "piper", "lessac", isDefault: true, languageCode: "en_US", language: "English (United States)", sampleRate: 22050),
                ]
                : [
                    TestHelpers.MakeVoice("piper:en_US-lessac-medium", "piper", "lessac", isDefault: true, languageCode: "en_US", language: "English (United States)", sampleRate: 22050),
                ],
            f2Installed
                ? [
                    TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1 (Male)", installed: false, language: "Multilingual (31 languages)", sampleRate: 44100, bytes: 291_748, licence: "OpenRAIL-M", licenceClass: "openrail-m", licenceUrl: "https://huggingface.co/Supertone/supertonic-3"),
                    TestHelpers.MakeVoice("piper:fr_FR-siwis-medium", "piper", "siwis", installed: false, languageCode: "fr_FR", language: "French (France)", sampleRate: 22050, bytes: 60_000_000),
                    TestHelpers.MakeVoice("piper:he_IL-shaul-phonikud", "piper", "shaul", installed: false, languageCode: "he_IL", language: "Hebrew (Israel)", sampleRate: 22050, bytes: 60_000_000),
                ]
                : [
                    TestHelpers.MakeVoice("supertonic:F2", "supertonic", "F2 (Female)", installed: false, language: "Multilingual (31 languages)", sampleRate: 44100, bytes: 398_000_000, licence: "OpenRAIL-M", licenceClass: "openrail-m", licenceUrl: "https://huggingface.co/Supertone/supertonic-3"),
                    TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1 (Male)", installed: false, language: "Multilingual (31 languages)", sampleRate: 44100, bytes: 398_000_000, licence: "OpenRAIL-M", licenceClass: "openrail-m", licenceUrl: "https://huggingface.co/Supertone/supertonic-3"),
                    TestHelpers.MakeVoice("piper:fr_FR-siwis-medium", "piper", "siwis", installed: false, languageCode: "fr_FR", language: "French (France)", sampleRate: 22050, bytes: 60_000_000),
                    TestHelpers.MakeVoice("piper:he_IL-shaul-phonikud", "piper", "shaul", installed: false, languageCode: "he_IL", language: "Hebrew (Israel)", sampleRate: 22050, bytes: 60_000_000),
                ],
            "/tmp/store",
            "rev-1",
            null);

        var client = TestHelpers.CreateAsyncFakeClient(
            (req, _) =>
            {
                sent.Add(req);
                if (req.Verb == RequestVerb.Voices)
                    return Task.FromResult<Response?>(new Response { Ok = true, Voices = BuildPayload() });
                if (req.Verb == RequestVerb.Config)
                    return Task.FromResult<Response?>(new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) });
                if (req.Verb == RequestVerb.VoiceRemove && req.Voice == "supertonic:F2")
                {
                    f2Installed = false;
                    return Task.FromResult<Response?>(new Response
                    {
                        Ok = true,
                        Voice = new VoiceActionPayload("supertonic:F2", false, "/tmp/store/F2.json", "F2 removed — 398 MB freed"),
                    });
                }
                return Task.FromResult<Response?>(new Response { Ok = true });
            },
            (req, _, _) =>
            {
                sent.Add(req);
                if (req.Verb == RequestVerb.VoiceInstall && req.Voice == "supertonic:F2" && req.AcceptLicence == true)
                {
                    f2Installed = true;
                    return Task.FromResult<Response?>(new Response
                    {
                        Ok = true,
                        Voice = new VoiceActionPayload("supertonic:F2", true, "/tmp/store/F2.json", "F2 installed (44 kHz) — OpenRAIL-M"),
                    });
                }
                return Task.FromResult<Response?>(Response.Fail("unexpected install"));
            });

        VoiceEntry? confirmedEntry = null;
        var tab = new VoicesTab(client)
        {
            ConfirmLicenceForTest = entry =>
            {
                confirmedEntry = entry;
                return Task.FromResult(true);
            },
        };
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        // 1. Installed Supertonic row has a Remove button; clicking it sends VoiceRemove and moves F2 to Available.
        var installed = TestHelpers.GetPrivateField<StackPanel>(tab, "_installed");
        var stRow = installed.Children.OfType<Panel>()
            .Single(r => r.Children.OfType<TextBlock>().Any(t => t.Text == "supertonic:F2"));
        var removeBtn = TestHelpers.Descendants<Button>(stRow).Single(b => b.Content?.ToString() == "Remove");
        TestHelpers.Click(removeBtn);
        await TestHelpers.FlushAsync();

        Assert.Contains(sent, r => r.Verb == RequestVerb.VoiceRemove && r.Voice == "supertonic:F2");
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("398 MB freed", status.Text);

        // 2. Language filter for French matches multilingual Supertonic; Hebrew does not.
        var languageCombo = TestHelpers.GetPrivateField<ComboBox>(tab, "_language");
        var available = TestHelpers.GetPrivateField<ItemsControl>(tab, "_availableList");

        languageCombo.SelectedItem = "French (France)";
        await TestHelpers.FlushAsync();
        Assert.Contains(TestHelpers.Descendants<TextBlock>(available), t => t.Text == "supertonic:F2");

        languageCombo.SelectedItem = "Hebrew (Israel)";
        await TestHelpers.FlushAsync();
        Assert.DoesNotContain(TestHelpers.Descendants<TextBlock>(available), t => t.Text == "supertonic:F2");

        languageCombo.SelectedItem = "all languages";
        await TestHelpers.FlushAsync();

        // 3. Clicking Download on supertonic:F2 triggers licence confirmation (OpenRAIL-M) and sends VoiceInstall.
        var availF2Row = TestHelpers.Descendants<Panel>(available)
            .First(r => r.Children.OfType<TextBlock>().Any(t => t.Text == "supertonic:F2"));
        var downloadBtn = TestHelpers.Descendants<Button>(availF2Row).Single(b => b.Content?.ToString() == "Download");
        TestHelpers.Click(downloadBtn);
        await TestHelpers.FlushAsync();

        Assert.NotNull(confirmedEntry);
        Assert.Equal("supertonic:F2", confirmedEntry!.Id);
        Assert.Equal("OpenRAIL-M", confirmedEntry.Licence);
        Assert.Contains(sent, r => r.Verb == RequestVerb.VoiceInstall && r.Voice == "supertonic:F2" && r.AcceptLicence == true);
        Assert.Contains(TestHelpers.Descendants<TextBlock>(installed), t => t.Text == "supertonic:F2");
    }

    [AvaloniaFact]
    public async Task VoicesTab_renders_Use_button_on_single_speaker_installed_voices_and_updates_settings()
    {
        using var tmp = new TempDirectory();
        string settingsPath = tmp.File("settings.json");
        SettingsFile.Write(settingsPath, new JsonObject { ["VoiceId"] = "kokoro:af_heart" });

        var recorded = new List<Request>();
        var payload = new VoicesPayload(
            [
                TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: false, language: "en", sampleRate: 44100),
                TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", isDefault: true, languageCode: "en_US", language: "English (US)", sampleRate: 24000),
            ],
            [],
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

        var useM1 = TestHelpers.Descendants<Button>(tab)
            .FirstOrDefault(b => AutomationProperties.GetName(b) == "Use supertonic:M1");
        Assert.NotNull(useM1);
        Assert.Contains(TestHelpers.Descendants<Button>(tab),
            b => AutomationProperties.GetName(b) == "Use kokoro:af_heart");

        TestHelpers.Click(useM1!);
        await TestHelpers.FlushAsync();

        var written = SettingsFile.Read(settingsPath);
        Assert.Equal("supertonic:M1", written.String("VoiceId"));
        Assert.Equal("M1", written.String("DefaultVoice"));
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("supertonic:M1 will be used from the next utterance.", status.Text);
    }

    [AvaloniaFact]
    public async Task VoicesTab_worst_case_900x700_layout_keeps_every_button_inside_viewport()
    {
        using var tmp = new TempDirectory();
        var installGate = new TaskCompletionSource<Response?>();
        var speakerNames = Enumerable.Range(0, 109).Select(i => $"p{225 + i}").ToList();
        var payload = new VoicesPayload(
            [
                TestHelpers.MakeVoice(
                    "piper:en_GB-vctk_multi_speaker_long_id-medium",
                    "piper",
                    "vctk-medium",
                    isDefault: true,
                    languageCode: "en_GB",
                    language: "English (UK)",
                    quality: "medium",
                    sampleRate: 22050,
                    bytes: 65_000_000,
                    licence: "MIT",
                    licenceClass: "mit",
                    speakers: 109,
                    speakerNames: speakerNames),
                TestHelpers.MakeVoice(
                    "bluetts:he_default",
                    "bluetts",
                    "he_default",
                    languageCode: "he_IL",
                    language: "Hebrew / English",
                    sampleRate: 44100),
            ],
            [
                TestHelpers.MakeVoice(
                    "piper:he_IL-shaul_extra_long_identifier-phonikud",
                    "piper",
                    "shaul-phonikud",
                    installed: false,
                    languageCode: "he_IL",
                    language: "Hebrew",
                    quality: "phonikud",
                    sampleRate: 22050,
                    bytes: 120_000_000,
                    licence: "CC BY-NC 4.0",
                    licenceClass: "nc"),
            ],
            "/tmp/store");

        var client = TestHelpers.CreateAsyncFakeClient(
            (req, _) => Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Voices => new Response { Ok = true, Voices = payload },
                RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
                _ => new Response { Ok = true },
            }),
            (req, report, _) =>
            {
                if (req.Verb == RequestVerb.VoiceInstall)
                {
                    report(new Response
                    {
                        Ok = true,
                        VoiceProgress = new VoiceProgress(req.Voice!, "model.onnx", 45_000_000, 120_000_000),
                    });
                    return installGate.Task;
                }
                return Task.FromResult<Response?>(new Response { Ok = true });
            });

        var tab = new VoicesTab(client)
        {
            ConfirmLicenceForTest = _ => Task.FromResult(true),
        };
        using var scope = TestHelpers.HostInWindow(tab, width: 900, height: 700);
        await TestHelpers.FlushAsync();

        var downloadBtn = TestHelpers.Descendants<Button>(tab)
            .Single(b => AutomationProperties.GetName(b) == "Download piper:he_IL-shaul_extra_long_identifier-phonikud");
        TestHelpers.Click(downloadBtn);
        await TestHelpers.FlushAsync();

        scope.Window.UpdateLayout();
        TestHelpers.FlushUi();

        var visibleButtons = TestHelpers.Descendants<Button>(tab)
            .Where(b => b.IsVisible && b.IsEffectivelyVisible)
            .ToList();
        Assert.NotEmpty(visibleButtons);

        foreach (var btn in visibleButtons)
        {
            Assert.True(btn.Bounds.Width > 0,
                $"Button '{AutomationProperties.GetName(btn) ?? btn.Content}' collapsed to width {btn.Bounds.Width}.");
            var rightEdge = btn.TranslatePoint(new Point(btn.Bounds.Width, 0), scope.Window);
            Assert.True(rightEdge.HasValue, "Could not measure button position in window.");
            Assert.True(rightEdge!.Value.X <= 900.0 + 0.5,
                $"Button '{AutomationProperties.GetName(btn) ?? btn.Content}' clipped past 900px viewport (right={rightEdge.Value.X:F1}).");
        }

        installGate.SetResult(new Response { Ok = false, Error = "cancelled" });
        await TestHelpers.FlushAsync();
    }

    [AvaloniaFact]
    public async Task VoicesTab_LoadLanguageRoutingFromSettings_uses_VoiceId_For_engine_and_only_expands_ExpandsStylesAsVoices()
    {
        using var tmp = new TempDirectory();
        File.WriteAllText(Path.Combine(tmp.Path, "settings.json"),
            """{ "LanguageVoices": { "fr": "supertonic:F2", "he": "bluetts:noa" } }""");

        var payload = new VoicesPayload(
            [
                TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100, speakers: 2, speakerNames: ["M1", "F2"]),
                TestHelpers.MakeVoice("piper:en_GB-cori-high", "piper", "cori-high", languageCode: "en_GB", language: "en_GB", quality: "high", speakers: 2, speakerNames: ["Alice", "Bob"]),
                TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", languageCode: "en_US", language: "en_US", sampleRate: 24000),
                TestHelpers.MakeVoice("bluetts:noa", "bluetts", "noa", languageCode: "he", language: "Hebrew", sampleRate: 44100),
            ],
            [],
            "/tmp/store",
            "rev-1",
            null);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Voices => new Response { Ok = true, Voices = payload },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            _ => new Response { Ok = true },
        });

        var tab = new VoicesTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var mapVoice = TestHelpers.GetPrivateField<ComboBox>(tab, "_mapVoice");
        var values = ((IEnumerable)mapVoice.ItemsSource!)
            .Cast<object>()
            .Select(item => (string)item.GetType().GetProperty("Value")!.GetValue(item)!)
            .ToList();

        Assert.Equal(
            ["supertonic:M1", "supertonic:F2", "piper:en_GB-cori-high", "kokoro:af_heart", "bluetts:noa"],
            values);
        Assert.DoesNotContain("supertonic:Alice", values);
        Assert.DoesNotContain("supertonic:Bob", values);

        var mappingsPanel = TestHelpers.GetPrivateField<StackPanel>(tab, "_languageMappings");
        var mappingLabels = TestHelpers.Descendants<TextBlock>(mappingsPanel).Select(t => t.Text ?? "").ToList();
        Assert.Contains(mappingLabels, s => s.Contains("fr") && s.Contains("supertonic:F2") && !s.Contains("not installed"));
        Assert.Contains(mappingLabels, s => s.Contains("he") && s.Contains("bluetts:noa") && !s.Contains("not installed"));

        // Verify VoiceId.For(desc.Engine, style) preserves non-Supertonic engine prefixes rather than hardcoding supertonic:.
        foreach (var desc in EngineCapabilities.All.Where(d => d.Engine != VoiceEngine.Supertonic))
        {
            string expanded = VoiceId.For(desc.Engine, "style1").ToString();
            Assert.StartsWith($"{desc.Key}:", expanded, StringComparison.Ordinal);
            Assert.False(expanded.StartsWith("supertonic:", StringComparison.OrdinalIgnoreCase));
        }
    }
}
