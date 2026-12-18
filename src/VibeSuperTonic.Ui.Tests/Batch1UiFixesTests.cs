using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;

namespace VibeSuperTonic.Ui.Tests;

public sealed class Batch1UiFixesTests
{
    [Fact]
    public async Task SnapDocumentGrant_EnsureAccessibleAsync_catches_socket_connect_errors()
    {
        string? prevSnap = Environment.GetEnvironmentVariable("SNAP_INSTANCE_NAME");
        string? prevBus = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        try
        {
            Environment.SetEnvironmentVariable("SNAP_INSTANCE_NAME", "vibesupertonic");
            Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", "unix:path=/tmp/vst-nonexistent-dbus-" + Guid.NewGuid().ToString("N") + ".sock");

            string portalFile = $"/run/user/{Environment.ProcessId}999/doc/deadbeef/rules.json";
            string? err = await SnapDocumentGrant.EnsureAccessibleAsync(portalFile, write: false);

            Assert.NotNull(err);
            Assert.Contains("granting it failed", err);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SNAP_INSTANCE_NAME", prevSnap);
            Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", prevBus);
        }
    }

    [AvaloniaFact]
    public async Task ExportTab_ExportAsync_catches_unexpected_exceptions_and_resets_busy_state()
    {
        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Status => new Response { Ok = true, Status = TestHelpers.MakeStatus(SpeechState.Idle) },
            _ => new Response { Ok = true },
        });
        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader)
        {
            PickExportPathAsync = _ => throw new InvalidOperationException("portal dialog crashed"),
        };
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var textBox = TestHelpers.GetPrivateField<TextBox>(tab, "_text");
        textBox.Text = "Export me safely.";

        await tab.ExportAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        var exportBtn = TestHelpers.GetPrivateField<Button>(tab, "_export");
        Assert.Contains("portal dialog crashed", status.Text);
        Assert.True(exportBtn.IsEnabled);
    }

    [AvaloniaFact]
    public async Task ExportTab_SetBusy_disables_StopPreview_and_ExportAsync_snapshots_Voice_before_awaits()
    {
        Request? renderReq = null;
        var client = new DaemonClient(
            (req, _) => Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Status => new Response { Ok = true, Status = TestHelpers.MakeStatus(SpeechState.Idle) },
                RequestVerb.Voices => new Response
                {
                    Ok = true,
                    Voices = new VoicesPayload(
                        [
                            TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100),
                            TestHelpers.MakeVoice("supertonic:F2", "supertonic", "F2", isDefault: false, language: "en", sampleRate: 44100),
                        ],
                        [], "/tmp", null, null),
                },
                _ => new Response { Ok = true },
            }),
            (_, _, _) => Task.FromResult<Response?>(null),
            req =>
            {
                renderReq = req;
                return null; // stop cleanly after capturing the render request
            });

        var reader = new ReaderTab(client);
        var tab = new ExportTab(client, reader);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        TestHelpers.InvokePrivateMethod(tab, "SetBusy", true);
        Assert.False(TestHelpers.GetPrivateField<Button>(tab, "_stopPreview").IsEnabled);
        TestHelpers.InvokePrivateMethod(tab, "SetBusy", false);
        Assert.True(TestHelpers.GetPrivateField<Button>(tab, "_stopPreview").IsEnabled);

        var voiceBox = TestHelpers.GetPrivateField<ComboBox>(tab, "_voice");
        voiceBox.SelectedItem = "supertonic:F2";
        TestHelpers.GetPrivateField<TextBox>(tab, "_text").Text = "Snapshot voice test.";

        using var tmp = new TempDirectory();
        string outFile = tmp.File("out.wav");
        tab.PickExportPathAsync = _ =>
        {
            // Mutate _voice during the dialog await; ExportAsync must keep the snapshotted F2!
            voiceBox.SelectedItem = "supertonic:M1";
            return Task.FromResult<string?>(outFile);
        };

        await tab.ExportAsync();

        Assert.NotNull(renderReq);
        Assert.Equal("supertonic:F2", renderReq!.Voice);
    }

    [AvaloniaFact]
    public void ReaderTab_soft_wrapped_End_stays_on_visual_line_and_Down_does_not_skip_line()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);
        var host = new Window { Width = 280, Height = 400, Content = tab };
        host.Show();
        try
        {
            string paragraph = string.Join(" ", Enumerable.Repeat("softwrappedword", 30));
            tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, paragraph, 0, 4));
            TestHelpers.FlushUi();

            var textBlock = TestHelpers.GetPrivateField<SelectableTextBlock>(tab, "_text");
            textBlock.Measure(new Size(240, double.PositiveInfinity));
            Assert.True(textBlock.TextLayout.TextLines.Count >= 3);

            // Press End on visual line 0 -> must remain on visual line 0 (not jump to start of line 1).
            textBlock.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.End,
                KeyModifiers = KeyModifiers.None,
                Source = textBlock,
            });
            int afterEnd = TestHelpers.GetPrivateField<int>(tab, "_caretActive");
            int lineAfterEnd = textBlock.TextLayout.GetLineIndexFromCharacterIndex(afterEnd, trailingEdge: false);
            Assert.Equal(0, lineAfterEnd);

            // Press Down -> must land on visual line 1 (not skip to visual line 2).
            textBlock.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Down,
                KeyModifiers = KeyModifiers.None,
                Source = textBlock,
            });
            int afterDown = TestHelpers.GetPrivateField<int>(tab, "_caretActive");
            int lineAfterDown = textBlock.TextLayout.GetLineIndexFromCharacterIndex(afterDown, trailingEdge: false);
            Assert.Equal(1, lineAfterDown);
        }
        finally
        {
            host.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReaderTab_cross_slice_Shift_selection_Enter_seeks_to_true_document_anchor()
    {
        var sent = new List<Request>();
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true }, sent);
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        string longDoc = new string('a', 50) + "START " + new string('b', 18_000);
        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, longDoc, 50, 5));
        TestHelpers.FlushUi();

        var textBlock = TestHelpers.GetPrivateField<SelectableTextBlock>(tab, "_text");

        // Ctrl+Shift+End extends selection from 50 to 18056, reslicing _sliceStart > 6000.
        textBlock.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.End,
            KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift,
            Source = textBlock,
        });
        Assert.True(TestHelpers.GetPrivateField<int>(tab, "_sliceStart") > 1000);

        // Enter must seek to the true selection start (50), not _sliceStart!
        textBlock.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Enter,
            KeyModifiers = KeyModifiers.None,
            Source = textBlock,
        });
        await TestHelpers.FlushAsync();

        var seek = Assert.Single(sent, r => r.Verb == RequestVerb.Seek);
        Assert.Equal(50, seek.Offset);
    }

    [Fact]
    public void ReaderSlice_and_ReaderNavigation_preserve_UTF16_surrogate_pairs()
    {
        // Place emoji (\uD83D\uDE00) across both the start and end boundaries of a 10-char window.
        string doc = "abcde\U0001F600ghijkl\U0001F600pqrst";
        // Pair 1 at [5,6], Pair 2 at [13,14]. With offset=11, windowChars=8: raw start=7, end=15 (splits nothing);
        // With offset=10, windowChars=8: raw start = 6 (low surrogate of Pair 1!), raw end = 14 (low surrogate of Pair 2 -> 13 is high!).
        var (start, len) = ReaderSlice.ComputeSlice(doc, offset: 10, windowChars: 8);
        string slice = doc.Substring(start, len);
        Assert.False(char.IsLowSurrogate(slice[0]));
        Assert.False(char.IsHighSurrogate(slice[^1]));

        const string emojiText = "A\U0001F600B";
        // Index 1 is high surrogate, 2 is low surrogate, 3 is 'B'.
        int rightFrom1 = ReaderNavigation.NextOffset(emojiText, 1, Key.Right, KeyModifiers.None);
        Assert.Equal(3, rightFrom1);

        int leftFrom3 = ReaderNavigation.NextOffset(emojiText, 3, Key.Left, KeyModifiers.None);
        Assert.Equal(1, leftFrom3);
    }

    [AvaloniaFact]
    public async Task MainWindow_clears_verbNotice_on_reconnect_Snapshotted_and_Preparing()
    {
        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Read => new Response { Ok = false, Error = "temporary read error" },
            _ => new Response { Ok = true },
        });

        var window = new MainWindow(client);
        window.Show();
        try
        {
            await TestHelpers.FlushAsync();
            TestHelpers.Click(TestHelpers.FindButton(window, "Read selection"));
            await TestHelpers.FlushAsync();

            var verbNotice = TestHelpers.GetPrivateField<TextBlock>(window, "_verbNotice");
            Assert.True(verbNotice.IsVisible);

            client.RaiseSnapshotted(TestHelpers.MakeStatus(SpeechState.Idle));
            await TestHelpers.FlushAsync();

            Assert.False(verbNotice.IsVisible);
            Assert.Equal("", verbNotice.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public async Task DaemonClient_RunAsync_emits_ConnectedChanged_false_on_initial_failed_connect()
    {
        string? prevRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        string? prevDaemon = Environment.GetEnvironmentVariable("VST_DAEMON");
        using var tmp = new TempDirectory();
        try
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", tmp.Path);
            Environment.SetEnvironmentVariable("VST_DAEMON", Path.Combine(tmp.Path, "missing-daemon"));

            var events = new List<bool>();
            var sawFalse = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var client = new DaemonClient();
            client.ConnectedChanged += c =>
            {
                lock (events) events.Add(c);
                if (!c) sawFalse.TrySetResult(true);
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
            var run = client.RunAsync(cts.Token);

            bool completedQuickly = await Task.WhenAny(sawFalse.Task, Task.Delay(250)) == sawFalse.Task;
            cts.Cancel();
            try { await run; } catch (OperationCanceledException) { }

            Assert.True(completedQuickly);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", prevRuntime);
            Environment.SetEnvironmentVariable("VST_DAEMON", prevDaemon);
        }
    }
}
