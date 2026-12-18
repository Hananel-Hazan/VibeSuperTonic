using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;

namespace VibeSuperTonic.Ui.Tests;

public sealed class ReaderTabTests
{
    [AvaloniaFact]
    public void ReaderTab_has_hit_testable_background()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);
        Assert.NotNull(tab.Background);
    }

    [AvaloniaFact]
    public void ReaderTab_dragOver_accepts_IStorageFile_without_local_path()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        using var dt = new DataTransfer();
        dt.Add(DataTransferItem.CreateFile(FakeStorageFileProxy.Create("note.txt", Encoding.UTF8.GetBytes("hello"))));
        var args = new DragEventArgs(DragDrop.DragOverEvent, dt, tab, new Point(10, 10), KeyModifiers.None);
        tab.RaiseEvent(args);

        Assert.Equal(DragDropEffects.Copy, args.DragEffects);
    }

    [AvaloniaFact]
    public async Task ReaderTab_drop_IStorageFile_without_local_path_reads_and_seeks_at_0()
    {
        var sent = new List<Request>();
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true }, sent);
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        using var dt = new DataTransfer();
        dt.Add(DataTransferItem.CreateFile(FakeStorageFileProxy.Create("note.txt", Encoding.UTF8.GetBytes("Hello from portal"))));
        var args = new DragEventArgs(DragDrop.DropEvent, dt, tab, new Point(10, 10), KeyModifiers.None);
        tab.RaiseEvent(args);

        await TestHelpers.FlushAsync();

        var req = Assert.Single(sent);
        Assert.Equal(RequestVerb.Seek, req.Verb);
        Assert.Equal(0, req.Offset);
        Assert.Equal("Hello from portal", req.Text);
    }

    [AvaloniaFact]
    public async Task ReaderTab_drop_oversized_file_shows_visible_notice_after_SetDocument()
    {
        using var tmp = new TempDirectory();
        string bigPath = tmp.File("big.txt");
        await File.WriteAllBytesAsync(bigPath, new byte[(2 * 1024 * 1024) + 10]);

        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        // Prior document clears notice (_notice.IsVisible = false)
        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, "Prior text", 0, 5));
        var notice = TestHelpers.GetPrivateField<TextBlock>(tab, "_notice");
        Assert.False(notice.IsVisible);

        var file = await window.Window.StorageProvider.TryGetFileFromPathAsync(new Uri(bigPath));
        Assert.NotNull(file);
        using var dt = new DataTransfer();
        dt.Add(DataTransferItem.CreateFile(file));
        var args = new DragEventArgs(DragDrop.DropEvent, dt, tab, new Point(10, 10), KeyModifiers.None);
        tab.RaiseEvent(args);

        await TestHelpers.FlushAsync();

        Assert.True(notice.IsVisible);
        Assert.Contains("2 MB", notice.Text);
    }

    [AvaloniaFact]
    public async Task ReaderTab_keyboard_navigation_moves_selection_and_Enter_clamps_EOF()
    {
        var sent = new List<Request>();
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true }, sent);
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        const string doc = "hello world";
        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, doc, 0, 5));
        TestHelpers.FlushUi();

        var textBlock = TestHelpers.GetPrivateField<SelectableTextBlock>(tab, "_text");

        // Move right by 1 character
        var right = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Right,
            KeyModifiers = KeyModifiers.None,
            Source = textBlock,
        };
        textBlock.RaiseEvent(right);
        Assert.True(right.Handled);
        Assert.Equal(1, textBlock.SelectionStart);

        // Ctrl+End moves to EOF, Enter clamps seek offset to doc.Length - 1
        var ctrlEnd = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.End,
            KeyModifiers = KeyModifiers.Control,
            Source = textBlock,
        };
        textBlock.RaiseEvent(ctrlEnd);
        Assert.True(ctrlEnd.Handled);

        var enter = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Enter,
            KeyModifiers = KeyModifiers.None,
            Source = textBlock,
        };
        textBlock.RaiseEvent(enter);
        await TestHelpers.FlushAsync();

        var seek = Assert.Single(sent);
        Assert.Equal(RequestVerb.Seek, seek.Verb);
        Assert.Equal(doc.Length - 1, seek.Offset);
    }

    [AvaloniaFact]
    public async Task ReaderTab_SpeakTextAsync_sends_interrupting_Seek_at_offset_0()
    {
        var sent = new List<Request>();
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true }, sent);
        var tab = new ReaderTab(client);

        string? err = await tab.SpeakTextAsync("Read this now");
        Assert.Null(err);

        var req = Assert.Single(sent);
        Assert.Equal(RequestVerb.Seek, req.Verb);
        Assert.Equal(0, req.Offset);
        Assert.Equal("Read this now", req.Text);
    }

    [AvaloniaFact]
    public async Task ReaderTab_ReadHistory_sends_interrupting_Seek_at_offset_0_and_surfaces_error()
    {
        var sent = new List<Request>();
        var client = TestHelpers.CreateFakeClient(
            _ => new Response { Ok = false, Error = "cannot interrupt right now" },
            sent);
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, "First utterance", 0, 5));
        var history = TestHelpers.GetPrivateField<ListBox>(tab, "_history");
        history.SelectedIndex = 0;

        history.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Enter,
            Source = history,
        });
        await TestHelpers.FlushAsync();

        var req = Assert.Single(sent);
        Assert.Equal(RequestVerb.Seek, req.Verb);
        Assert.Equal(0, req.Offset);

        var notice = TestHelpers.GetPrivateField<TextBlock>(tab, "_notice");
        Assert.True(notice.IsVisible);
        Assert.Contains("cannot interrupt right now", notice.Text);
    }

    [AvaloniaFact]
    public void ReaderTab_history_deduplicates_repeated_utterances()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);

        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, "Alpha", 0, 5));
        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, "Beta", 0, 4));
        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, "Alpha", 0, 5));

        var history = TestHelpers.GetPrivateField<ListBox>(tab, "_history");
        Assert.Equal(2, history.Items.Count);
        Assert.Equal("Alpha", history.Items[0]);
        Assert.Equal("Beta", history.Items[1]);
    }

    [AvaloniaFact]
    public void ReaderTab_reslice_does_not_shrink_slice_near_EOF()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);
        string doc = new('a', 20_000);

        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Speaking, doc, 14_000, 4));
        var textBlock = TestHelpers.GetPrivateField<SelectableTextBlock>(tab, "_text");
        Assert.Equal(12_000, textBlock.Text?.Length);

        // Moving to 17,500 is inside the [8,000..20,000) slice that already reaches EOF,
        // so it must not re-cut and shrink the slice to 8,500 characters.
        tab.Apply(new SessionEvent { Kind = SessionEventKind.WordBoundary, SourceOffset = 17_500, SourceLength = 4 });
        Assert.Equal(12_000, textBlock.Text?.Length);
    }

    [AvaloniaFact]
    public void ReaderTab_notice_and_state_wrap_text()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);

        var notice = TestHelpers.GetPrivateField<TextBlock>(tab, "_notice");
        var state = TestHelpers.GetPrivateField<TextBlock>(tab, "_state");
        Assert.Equal(TextWrapping.Wrap, notice.TextWrapping);
        Assert.Equal(TextWrapping.Wrap, state.TextWrapping);
    }

    [AvaloniaFact]
    public async Task ReaderTab_HandleDroppedFileAsync_rejects_unsupported_extension()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        await tab.HandleDroppedFileAsync(FakeStorageFileProxy.Create("program.exe", [1, 2, 3]));
        var notice = TestHelpers.GetPrivateField<TextBlock>(tab, "_notice");
        Assert.True(notice.IsVisible);
        Assert.Contains(".txt, .text, and .md", notice.Text);
    }

    [AvaloniaFact]
    public void ReaderTab_ShiftRight_and_CtrlRight_extend_selection_and_step_words()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, "hello world", 0, 5));
        TestHelpers.FlushUi();
        var textBlock = TestHelpers.GetPrivateField<SelectableTextBlock>(tab, "_text");

        textBlock.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Right,
            KeyModifiers = KeyModifiers.Control,
            Source = textBlock,
        });
        Assert.Equal(6, textBlock.SelectionStart);

        textBlock.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Right,
            KeyModifiers = KeyModifiers.Shift,
            Source = textBlock,
        });
        Assert.Equal(6, textBlock.SelectionStart);
        Assert.Equal(7, textBlock.SelectionEnd);
    }

    [AvaloniaFact]
    public void ReaderTab_SetDocument_empty_after_nonempty_clears_text_and_selection()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, "Hello world", 0, 5));
        var textBlock = TestHelpers.GetPrivateField<SelectableTextBlock>(tab, "_text");
        Assert.Equal("Hello world", textBlock.Text);

        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, "", 0, 0));
        Assert.Equal("", tab.Document);
        Assert.Equal("", textBlock.Text);
        Assert.Equal(0, textBlock.SelectionStart);
        Assert.Equal(0, textBlock.SelectionEnd);
    }

    [AvaloniaFact]
    public async Task ReaderTab_drop_non_seekable_oversized_file_shows_visible_notice()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, "Prior text", 0, 5));
        var notice = TestHelpers.GetPrivateField<TextBlock>(tab, "_notice");
        Assert.False(notice.IsVisible);

        var file = FakeStorageFileProxy.Create("pipe-big.txt", new byte[(2 * 1024 * 1024) + 10], nonSeekable: true);
        await tab.HandleDroppedFileAsync(file);

        Assert.True(notice.IsVisible);
        Assert.Contains("2 MB", notice.Text);
    }

    [AvaloniaFact]
    public async Task ReaderTab_OverlappingSeek_StaleFailure_DoesNotOverwriteNewerSuccessNotice()
    {
        var tcs1 = new TaskCompletionSource<Response?>();
        int seekCalls = 0;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb != RequestVerb.Seek)
                return Task.FromResult<Response?>(new Response { Ok = true });
            seekCalls++;
            return seekCalls == 1
                ? tcs1.Task
                : Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        var dropTask = tab.HandleDroppedFileAsync(
            FakeStorageFileProxy.Create("alpha.txt", Encoding.UTF8.GetBytes("alpha")));
        await TestHelpers.FlushAsync();

        string? err = await tab.SpeakTextAsync("beta");
        Assert.Null(err);
        tab.ShowNotice(null);

        tcs1.SetResult(new Response { Ok = false, Error = "stale failure" });
        await dropTask;

        var notice = TestHelpers.GetPrivateField<TextBlock>(tab, "_notice");
        Assert.False(notice.IsVisible);
    }

    [AvaloniaFact]
    public async Task ReaderTab_ReadHistory_StaleSeekFailure_DoesNotOverwriteNewerSetDocumentNoticeClear()
    {
        var tcs1 = new TaskCompletionSource<Response?>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
            req.Verb == RequestVerb.Seek
                ? tcs1.Task
                : Task.FromResult<Response?>(new Response { Ok = true }));

        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        tab.ApplySnapshot(TestHelpers.MakeStatus(SpeechState.Idle, "First", 0, 5));
        var history = TestHelpers.GetPrivateField<ListBox>(tab, "_history");
        history.SelectedIndex = 0;

        history.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Enter,
            Source = history,
        });
        await TestHelpers.FlushAsync();

        tab.Apply(new SessionEvent
        {
            Kind = SessionEventKind.StateChanged,
            State = SpeechState.Preparing,
            Text = "New doc",
            Notice = null,
        });

        tcs1.SetResult(new Response { Ok = false, Error = "stale error" });
        await TestHelpers.FlushAsync();

        var notice = TestHelpers.GetPrivateField<TextBlock>(tab, "_notice");
        Assert.False(notice.IsVisible);
    }

    [AvaloniaFact]
    public async Task ReaderTab_HandleDroppedFileAsync_SlowRead_SupersededByNewerDrop_DoesNotSendStaleSeek()
    {
        var sent = new List<Request>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            sent.Add(req);
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new ReaderTab(client);
        using var window = TestHelpers.HostInWindow(tab);

        var readGate = new TaskCompletionSource();
        var slowFile = FakeStorageFileProxy.Create(
            "old.txt",
            [],
            openRead: () => Task.FromResult<Stream>(
                new GateReadStream(Encoding.UTF8.GetBytes("old text"), readGate.Task)));
        var fastFile = FakeStorageFileProxy.Create("new.txt", Encoding.UTF8.GetBytes("new text"));

        var slowDrop = tab.HandleDroppedFileAsync(slowFile);
        await TestHelpers.FlushAsync();

        await tab.HandleDroppedFileAsync(fastFile);

        readGate.SetResult();
        await slowDrop;

        var req = Assert.Single(sent);
        Assert.Equal("new text", req.Text);
        var notice = TestHelpers.GetPrivateField<TextBlock>(tab, "_notice");
        Assert.False(notice.IsVisible);
    }
}
