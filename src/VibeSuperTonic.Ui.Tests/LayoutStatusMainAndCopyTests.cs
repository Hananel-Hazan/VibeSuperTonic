using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;

namespace VibeSuperTonic.Ui.Tests;

public sealed class LayoutStatusMainAndCopyTests
{
    [AvaloniaFact]
    public async Task StatusTab_displays_auto_when_IntraOpThreads_is_zero()
    {
        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Status => new Response { Ok = true, Status = TestHelpers.MakeStatus() },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig("/tmp", "cpu", 0, "auto") },
            RequestVerb.Voices => new Response
            {
                Ok = true,
                Voices = new VoicesPayload(
                    [TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100)],
                    [], "/tmp", null, null),
            },
            _ => new Response { Ok = true },
        });

        var reader = new ReaderTab(client);
        var tab = new StatusTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var body = TestHelpers.GetPrivateField<TextBlock>(tab, "_body");
        Assert.Contains("auto", body.Text);
        Assert.DoesNotContain("0 threads", body.Text);
    }

    [AvaloniaFact]
    public void Ui_Label_and_ScreenReaderBar_wrap_text()
    {
        var label = Ui.Label("Sample label");
        Assert.Equal(TextWrapping.Wrap, label.TextWrapping);

        var bar = new ScreenReaderBar();
        var cmd = TestHelpers.Descendants<SelectableTextBlock>(bar).Single();
        Assert.Equal(TextWrapping.Wrap, cmd.TextWrapping);
    }

    [AvaloniaFact]
    public async Task MainWindow_Verb_surfaces_error_reply_and_connection_wraps()
    {
        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Read => new Response { Ok = false, Error = "nothing selected right now" },
            _ => new Response { Ok = true },
        });

        using var _ = new TempDirectory();
        var window = new MainWindow(client);
        window.Show();
        await TestHelpers.FlushAsync();

        var connection = TestHelpers.GetPrivateField<TextBlock>(window, "_connection");
        Assert.Equal(TextWrapping.Wrap, connection.TextWrapping);
        Assert.False(connection.Parent is StackPanel sp && sp.Orientation == Orientation.Horizontal);

        var readBtn = TestHelpers.FindButton(window, "Read selection");
        TestHelpers.Click(readBtn);
        await TestHelpers.FlushAsync();

        var reader = TestHelpers.GetPrivateField<ReaderTab>(window, "_reader");
        var notice = TestHelpers.GetPrivateField<TextBlock>(reader, "_notice");
        Assert.True(notice.IsVisible);
        Assert.Contains("nothing selected right now", notice.Text);

        window.Close();
    }

    [AvaloniaFact]
    public void FirstRunView_lists_all_8_hotkeys_and_autostart()
    {
        var view = new FirstRunView("/tmp", "/tmp", "/tmp/models");
        using var window = TestHelpers.HostInWindow(view);
        string allText = string.Join("\n", TestHelpers.Descendants<TextBlock>(view).Select(t => t.Text ?? ""));

        Assert.DoesNotContain("The two keys", allText);
        Assert.Contains("Ctrl + Alt + `", allText);
        Assert.Contains("Ctrl + Alt + =", allText);
        Assert.Contains("Ctrl + Alt + -", allText);
        Assert.Contains("Ctrl + Alt + PgDn", allText);
        Assert.Contains("Ctrl + Alt + PgUp", allText);
        Assert.Contains("Ctrl + Alt + ~", allText);
        Assert.Contains("--autostart", allText);
    }

    [AvaloniaFact]
    public void AboutTab_mentions_autostart_flag()
    {
        var tab = new AboutTab();
        using var window = TestHelpers.HostInWindow(tab);
        string allText = string.Join("\n", TestHelpers.Descendants<TextBlock>(tab).Select(t => t.Text ?? ""));
        Assert.Contains("./install.sh --autostart", allText);
    }

    [AvaloniaFact]
    public async Task StatusTab_overlapping_RefreshAsync_stale_slow_refresh_does_not_clobber_newer_refresh()
    {
        var statusGate1 = new TaskCompletionSource<Response?>();
        int statusCalls = 0;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Status)
            {
                statusCalls++;
                return statusCalls == 1
                    ? statusGate1.Task
                    : Task.FromResult<Response?>(new Response
                    {
                        Ok = true,
                        Status = TestHelpers.MakeStatus(SpeechState.Speaking, "Hello", 0, 5),
                    });
            }
            if (req.Verb == RequestVerb.Config)
                return Task.FromResult<Response?>(new Response { Ok = true, Config = TestHelpers.MakeConfig() });
            if (req.Verb == RequestVerb.Voices)
                return Task.FromResult<Response?>(new Response
                {
                    Ok = true,
                    Voices = new VoicesPayload(
                        [TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100)],
                        [], "/tmp", null, null),
                });
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var reader = new ReaderTab(client);
        var tab = new StatusTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Refresh"));
        await TestHelpers.FlushAsync();

        var body = TestHelpers.GetPrivateField<TextBlock>(tab, "_body");
        Assert.Contains("Speaking", body.Text);

        statusGate1.SetResult(null);
        await TestHelpers.FlushAsync();

        Assert.Contains("Speaking", body.Text);
    }

    [AvaloniaFact]
    public async Task MainWindow_Verb_StaleFailure_DoesNotOverwriteNewerVerbSuccess()
    {
        var readGate = new TaskCompletionSource<Response?>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) => req.Verb switch
        {
            RequestVerb.Read => readGate.Task,
            RequestVerb.Stop => Task.FromResult<Response?>(new Response { Ok = true }),
            _ => Task.FromResult<Response?>(new Response { Ok = true }),
        });

        var window = new MainWindow(client);
        window.Show();
        await TestHelpers.FlushAsync();

        var reader = TestHelpers.GetPrivateField<ReaderTab>(window, "_reader");
        reader.ShowNotice(null);

        TestHelpers.Click(TestHelpers.FindButton(window, "Read selection"));
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(window, "Stop"));
        await TestHelpers.FlushAsync();

        readGate.SetResult(new Response { Ok = false, Error = "stale read error" });
        await TestHelpers.FlushAsync();

        var verbNotice = TestHelpers.GetPrivateField<TextBlock>(window, "_verbNotice");
        var connection = TestHelpers.GetPrivateField<TextBlock>(window, "_connection");
        var readerNotice = TestHelpers.GetPrivateField<TextBlock>(reader, "_notice");

        Assert.False(verbNotice.IsVisible);
        Assert.False(readerNotice.IsVisible);
        Assert.DoesNotContain("stale read error", connection.Text ?? "");

        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_Verb_SucceedingAfterDisconnect_DoesNotRestoreConnectedBanner()
    {
        var readGate = new TaskCompletionSource<Response?>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) => req.Verb switch
        {
            RequestVerb.Read => readGate.Task,
            _ => Task.FromResult<Response?>(new Response { Ok = true }),
        });

        var window = new MainWindow(client);
        window.Show();
        await TestHelpers.FlushAsync();

        client.RaiseSnapshotted(TestHelpers.MakeStatus());
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(window, "Read selection"));
        await TestHelpers.FlushAsync();

        client.RaiseConnectedChanged(false);
        await TestHelpers.FlushAsync();

        var connection = TestHelpers.GetPrivateField<TextBlock>(window, "_connection");
        Assert.Equal("not connected", connection.Text);

        readGate.SetResult(new Response { Ok = true });
        await TestHelpers.FlushAsync();

        Assert.Equal("not connected", connection.Text);

        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_Snapshotted_SlowConfig_DoesNotRevertSubsequentEvents()
    {
        var tcsConfig = new TaskCompletionSource<Response?>();
        bool gateNextConfig = false;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config && gateNextConfig)
            {
                gateNextConfig = false;
                return tcsConfig.Task;
            }
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var window = new MainWindow(client);
        window.Show();
        await TestHelpers.FlushAsync();

        gateNextConfig = true;
        client.RaiseSnapshotted(TestHelpers.MakeStatus(SpeechState.Preparing, "Initial text", 0, 7));
        await TestHelpers.FlushAsync();

        client.RaiseReceived(new SessionEvent { Kind = SessionEventKind.StateChanged, State = SpeechState.Speaking });
        await TestHelpers.FlushAsync();

        tcsConfig.SetResult(new Response { Ok = true, Config = TestHelpers.MakeConfig() });
        await TestHelpers.FlushAsync();

        var reader = TestHelpers.GetPrivateField<ReaderTab>(window, "_reader");
        var stateBlock = TestHelpers.GetPrivateField<TextBlock>(reader, "_state");
        Assert.Equal("speaking", stateBlock.Text);

        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_Verb_offline_click_resolving_after_Snapshotted_does_not_clobber_connected_banner()
    {
        var readGate = new TaskCompletionSource<Response?>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) => req.Verb switch
        {
            RequestVerb.Read => readGate.Task,
            _ => Task.FromResult<Response?>(new Response { Ok = true }),
        });

        var window = new MainWindow(client);
        window.Show();
        await TestHelpers.FlushAsync();

        var reader = TestHelpers.GetPrivateField<ReaderTab>(window, "_reader");
        reader.ShowNotice(null);

        TestHelpers.Click(TestHelpers.FindButton(window, "Read selection"));
        await TestHelpers.FlushAsync();

        client.RaiseConnectedChanged(true);
        client.RaiseSnapshotted(TestHelpers.MakeStatus());
        await TestHelpers.FlushAsync();

        var connection = TestHelpers.GetPrivateField<TextBlock>(window, "_connection");
        Assert.Equal("connected — daemon 0.3.1", connection.Text);

        readGate.SetResult(null);
        await TestHelpers.FlushAsync();

        var verbNotice = TestHelpers.GetPrivateField<TextBlock>(window, "_verbNotice");
        var readerNotice = TestHelpers.GetPrivateField<TextBlock>(reader, "_notice");
        Assert.Equal("connected — daemon 0.3.1", connection.Text);
        Assert.False(verbNotice.IsVisible);
        Assert.False(readerNotice.IsVisible);

        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_Verb_post_connect_null_reply_before_disconnect_shows_no_daemon_notice()
    {
        var client = TestHelpers.CreateAsyncFakeClient((req, _) => req.Verb switch
        {
            RequestVerb.Read => Task.FromResult<Response?>(null),
            _ => Task.FromResult<Response?>(new Response { Ok = true }),
        });

        var window = new MainWindow(client);
        window.Show();
        await TestHelpers.FlushAsync();

        client.RaiseConnectedChanged(true);
        client.RaiseSnapshotted(TestHelpers.MakeStatus());
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(window, "Read selection"));
        await TestHelpers.FlushAsync();

        var connection = TestHelpers.GetPrivateField<TextBlock>(window, "_connection");
        var verbNotice = TestHelpers.GetPrivateField<TextBlock>(window, "_verbNotice");
        var reader = TestHelpers.GetPrivateField<ReaderTab>(window, "_reader");
        var readerNotice = TestHelpers.GetPrivateField<TextBlock>(reader, "_notice");

        Assert.Equal("No daemon is running.", connection.Text);
        Assert.True(verbNotice.IsVisible);
        Assert.Equal("No daemon is running.", verbNotice.Text);
        Assert.True(readerNotice.IsVisible);
        Assert.Equal("No daemon is running.", readerNotice.Text);

        window.Close();
    }
}
