using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform.Storage;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Ui.ViewModels;
using VibeSuperTonic.Ui.Views.Reader;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Live reading view with word-level highlighting, click/keyboard seek, drag-and-drop,
/// clipboard read, and bounded history.
/// </summary>
public sealed class ReaderTab : UserControl
{
    private const int WindowChars = 12_000;
    private const int ReslicMargin = 3_000;

    private readonly DaemonClient _client;
    private readonly SelectableTextBlock _text = new()
    {
        TextWrapping = TextWrapping.Wrap,
        SelectionBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F)),
        FontSize = 15,
        LineHeight = 24,
    };

    private readonly ScrollViewer _scroller;
    private readonly TextBlock _notice = new() { Foreground = Brushes.Goldenrod, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _state = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _progress = new() { Opacity = 0.75, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _pasteAndRead = new() { Content = "Paste & read" };
    private readonly Button _readClipboard = new() { Content = "Read clipboard" };
    private readonly ListBox _history = new() { Height = 120 };
    private readonly ReaderHistoryPanel _historyPanel;

    public string Document => _document;
    public string ProgressText => _progress.Text ?? "";
    internal Func<Task<string?>>? ReadClipboardTextAsync { get; set; }

    private string _document = "";
    private List<int> _sentenceStarts = [];
    private List<int> _wordStarts = [];
    private SpeechState _currentState = SpeechState.Idle;
    private bool _paused;
    private bool _isRtl;
    private int _sliceStart;
    private int _sliceLength;
    private string? _lastMeasuredSlice;
    private double _lastMeasuredWidth = -1;
    private int _offset;
    private int _caretAnchor;
    private int _caretActive;
    private (int Start, int End) _programmaticSelection;
    private int _seekSeq;
    private int _noticeSeq;
    private long _preparingAtTicks;

    public ReaderTab(DaemonClient client)
    {
        _client = client;
        Background = Brushes.Transparent;

        _scroller = new ScrollViewer
        {
            Content = _text,
            Padding = new Thickness(12),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        _text.AddHandler(PointerPressedEvent, OnTextPressed, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnFileDragOver, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
        AddHandler(DragDrop.DropEvent, OnFileDrop, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);

        _text.Focusable = true;
        AutomationProperties.SetName(_text, "Text being read");
        AutomationProperties.SetName(_scroller, "Text being read, scrollable");
        AutomationProperties.SetName(_pasteAndRead, "Paste from clipboard and read aloud");
        AutomationProperties.SetName(_readClipboard, "Ask daemon to read system clipboard");
        AutomationProperties.SetName(_progress, "Reading progress");
        _pasteAndRead.Click += async (_, _) => await PasteAndReadAsync();
        _readClipboard.Click += async (_, _) => await ReadClipboardViaDaemonAsync();
        _text.KeyDown += OnTextKeyDown;

        _historyPanel = new ReaderHistoryPanel(_history);
        _historyPanel.EntryActivated += async text => await SpeakHistoryEntryAsync(text);

        _pasteAndRead.Margin = new Thickness(0, 2, 6, 2);
        _readClipboard.Margin = new Thickness(0, 2, 0, 2);
        var clipButtons = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { _pasteAndRead, _readClipboard },
        };
        clipButtons.SetValue(DockPanel.DockProperty, Dock.Right);

        _state.Margin = new Thickness(0, 2, 12, 2);
        _progress.Margin = new Thickness(0, 2, 0, 2);
        var stateWrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { _state, _progress },
        };

        var headerBar = new DockPanel { LastChildFill = true };
        headerBar.Children.Add(clipButtons);
        headerBar.Children.Add(stateWrap);

        _historyPanel.SetValue(DockPanel.DockProperty, Dock.Bottom);

        Content = new DockPanel
        {
            Background = Brushes.Transparent,
            Margin = new Thickness(12),
            Children =
            {
                new StackPanel
                {
                    [DockPanel.DockProperty] = Dock.Top,
                    Spacing = 4,
                    Children = { headerBar, _notice },
                },
                _historyPanel,
                _scroller,
            },
        };

        Show(SpeechState.Idle);
    }

    public double LastPaintLatencyMs { get; private set; } = double.NaN;
    public event Action<SpeechState>? StateChanged;

    public void ApplySnapshot(StatusPayload status)
    {
        if (status.Text is { } text && !ReferenceEquals(text, _document) && text != _document)
            SetDocument(text, notice: null, remember: true);

        if (status.SourceOffset is { } offset)
            MoveTo(offset, status.SourceLength ?? 0);

        _paused = status.Paused && status.State is SpeechState.Speaking or SpeechState.Preparing;
        Show(status.State);
    }

    public void Apply(SessionEvent evt)
    {
        switch (evt.Kind)
        {
            case SessionEventKind.StateChanged when evt.State == SpeechState.Preparing:
                _preparingAtTicks = Stopwatch.GetTimestamp();
                _paused = false;
                if (evt.Text is { } text) SetDocument(text, evt.Notice, remember: true);
                Show(SpeechState.Preparing);
                MeasurePaint();
                break;

            case SessionEventKind.StateChanged when evt.State is { } state:
                if (state == SpeechState.Idle) _paused = false;
                Show(state);
                break;

            case SessionEventKind.Paused:
                _paused = true;
                Show(_currentState);
                break;

            case SessionEventKind.Resumed:
                _paused = false;
                Show(_currentState);
                break;

            case SessionEventKind.WordBoundary or SessionEventKind.SentenceBoundary:
                if (evt.SourceOffset is { } offset) MoveTo(offset, evt.SourceLength ?? 0);
                break;

            case SessionEventKind.Error:
                ShowNotice(evt.Message);
                break;

            case SessionEventKind.Notice:
                ShowNotice(evt.Notice);
                break;
        }
    }

    internal void ShowNotice(string? message)
    {
        _noticeSeq++;
        _notice.Text = message ?? "";
        _notice.IsVisible = !string.IsNullOrEmpty(message);
    }

    public void ShowDisconnected()
    {
        _currentState = SpeechState.Idle;
        _paused = false;
        _state.Text = "not connected — the next hotkey press starts the engine again";
        _progress.Text = "";
        _progress.IsVisible = false;
        _text.SelectionStart = _text.SelectionEnd = 0;
        _programmaticSelection = (0, 0);
        StateChanged?.Invoke(SpeechState.Idle);
    }

    public Task<string?> SpeakTextAsync(string text, string? voice = null)
    {
        text = text.Trim();
        if (text.Length == 0) return Task.FromResult<string?>("Nothing to read, the text is empty.");
        _seekSeq++;
        return SpeakTextCoreAsync(text, voice);
    }

    internal async Task PasteAndReadAsync()
    {
        int seq = ++_seekSeq;
        int noticeSeq = _noticeSeq;
        string? text = null;
        try
        {
            if (ReadClipboardTextAsync is { } custom)
                text = await custom();
            else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                text = await clipboard.TryGetTextAsync();
        }
        catch (Exception ex)
        {
            if (seq == _seekSeq && noticeSeq == _noticeSeq)
                ShowNotice($"Could not read the clipboard: {ex.Message}");
            return;
        }
        if (seq != _seekSeq || noticeSeq != _noticeSeq) return;

        if (string.IsNullOrWhiteSpace(text))
        {
            ShowNotice("The clipboard holds no text to paste.");
            return;
        }

        string? err = await SpeakTextCoreAsync(text.Trim());
        if (seq != _seekSeq || noticeSeq != _noticeSeq) return;
        ShowNotice(err);
    }

    internal async Task HandleDroppedFileAsync(IStorageItem? item)
    {
        if (item is null) return;
        if (item is not IStorageFile file)
        {
            _seekSeq++;
            ShowNotice("Drop a text file (.txt, .text, or .md), not a folder.");
            return;
        }

        string ext = Path.GetExtension(file.Name).ToLowerInvariant();
        if (ext is not (".txt" or ".text" or ".md"))
        {
            _seekSeq++;
            ShowNotice("Only .txt, .text, and .md files can be read here.");
            return;
        }

        int seq = ++_seekSeq;
        int noticeSeq = _noticeSeq;
        try
        {
            if (file.TryGetLocalPath() is { } localPath)
            {
                string? grantErr = await SnapDocumentGrant.EnsureAccessibleAsync(localPath, write: false);
                if (seq != _seekSeq || noticeSeq != _noticeSeq) return;
                if (grantErr is not null)
                {
                    ShowNotice(grantErr);
                    return;
                }
            }

            await using var stream = await file.OpenReadAsync();
            if (seq != _seekSeq || noticeSeq != _noticeSeq) return;
            if (stream.CanSeek && stream.Length > ReaderViewModel.MaxDroppedFileBytes)
            {
                ShowNotice("That file is larger than 2 MB; split it first.");
                return;
            }

            string? text = await ReaderViewModel.ReadBoundedTextAsync(stream, ReaderViewModel.MaxDroppedFileBytes);
            if (seq != _seekSeq || noticeSeq != _noticeSeq) return;
            if (text is null)
            {
                ShowNotice("That file is larger than 2 MB; split it first.");
                return;
            }

            text = text.Trim();
            if (text.Length == 0)
            {
                ShowNotice("Nothing to read, the text is empty.");
                return;
            }

            string? err = await SpeakTextCoreAsync(text);
            if (seq != _seekSeq || noticeSeq != _noticeSeq) return;
            ShowNotice(err);
        }
        catch (Exception ex)
        {
            if (seq == _seekSeq && noticeSeq == _noticeSeq)
                ShowNotice("Could not read the file: " + ex.Message);
        }
    }

    internal static string FormatProgress(
        string document,
        IReadOnlyList<int> sentenceStarts,
        int offset,
        SpeechState state,
        bool paused,
        double wordsPerMinute = 165.0,
        List<int>? wordStarts = null) =>
        ReaderViewModel.FormatProgress(document, sentenceStarts, offset, state, paused, wordsPerMinute, wordStarts);

    private void MeasurePaint()
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        long started = _preparingAtTicks;
        top.RequestAnimationFrame(_ =>
        {
            LastPaintLatencyMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        });
    }

    private void SetDocument(string text, string? notice, bool remember)
    {
        _document = text;
        _isRtl = ReaderNavigation.IsRtlDocument(text);
        _text.FlowDirection = _isRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        _text.TextAlignment = _isRtl ? TextAlignment.Right : TextAlignment.Left;
        _sentenceStarts = ReaderViewModel.ComputeSentenceStarts(text);
        _wordStarts = ReaderViewModel.ComputeWordStarts(text);
        ShowNotice(notice);
        _sliceStart = -1;
        _sliceLength = 0;
        _caretAnchor = 0;
        _caretActive = 0;
        MoveTo(0, 0);

        if (remember && text.Length > 0)
            _historyPanel.Remember(text);
    }

    private void MoveTo(int offset, int length)
    {
        if (_document.Length == 0)
        {
            _sliceStart = 0;
            _sliceLength = 0;
            _offset = 0;
            _caretAnchor = 0;
            _caretActive = 0;
            _text.Text = "";
            _lastMeasuredSlice = "";
            _text.SelectionStart = 0;
            _text.SelectionEnd = 0;
            _programmaticSelection = (0, 0);
            return;
        }

        _offset = Math.Clamp(offset, 0, _document.Length);
        int clampedLen = Math.Clamp(length, 0, _document.Length - _offset);
        _caretAnchor = _offset;
        _caretActive = _offset;

        ResliceForOffset(_offset);

        int local = _offset - _sliceStart;
        string sliceText = _text.Text ?? "";
        int sliceLength = sliceText.Length;
        int start = Math.Clamp(local, 0, sliceLength);
        if (start > 0 && start < sliceLength
            && char.IsLowSurrogate(sliceText[start])
            && char.IsHighSurrogate(sliceText[start - 1]))
        {
            start--;
        }
        int minWidth = (start + 1 < sliceLength
            && char.IsHighSurrogate(sliceText[start])
            && char.IsLowSurrogate(sliceText[start + 1])) ? 2 : 1;
        _text.SelectionStart = start;
        _text.SelectionEnd = Math.Clamp(start + Math.Max(clampedLen, minWidth), 0, sliceLength);
        _programmaticSelection = (_text.SelectionStart, _text.SelectionEnd);

        BringIntoView(start);
        UpdateProgress();
    }

    private void ResliceForOffset(int offset)
    {
        if (!ReaderSlice.NeedsReslice(_sliceStart, offset, _document.Length, WindowChars, ReslicMargin, _sliceLength))
            return;

        var (start, length) = ReaderSlice.ComputeSlice(_document, offset, WindowChars);
        _sliceStart = start;
        _sliceLength = length;
        _text.Text = _document.Substring(start, length);
        _lastMeasuredSlice = null;
    }

    private void BringIntoView(int localOffset)
    {
        double viewportWidth = _scroller.Viewport.Width;
        if (viewportWidth <= 0) return;

        string sliceText = _text.Text ?? "";
        if (!ReferenceEquals(sliceText, _lastMeasuredSlice) || Math.Abs(viewportWidth - _lastMeasuredWidth) > 0.5)
        {
            _text.Measure(new Size(viewportWidth, double.PositiveInfinity));
            _lastMeasuredSlice = sliceText;
            _lastMeasuredWidth = viewportWidth;
        }

        var rect = _text.TextLayout.HitTestTextPosition(localOffset);
        double target = rect.Y - _scroller.Viewport.Height / 2;
        double max = Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height);
        _scroller.Offset = new Vector(0, Math.Clamp(target, 0, max));
    }

    private void Show(SpeechState state)
    {
        _currentState = state;
        _state.Text = state switch
        {
            SpeechState.Idle => "idle",
            SpeechState.Preparing when _paused => "paused",
            SpeechState.Speaking when _paused => "paused",
            SpeechState.Preparing => "preparing…",
            SpeechState.Speaking => "speaking",
            SpeechState.Stopping => "stopping…",
            _ => state.ToString().ToLowerInvariant(),
        };
        UpdateProgress();
        StateChanged?.Invoke(state);
    }

    private void UpdateProgress()
    {
        _progress.Text = ReaderViewModel.FormatProgress(
            _document, _sentenceStarts, _offset, _currentState, _paused, wordStarts: _wordStarts);
        _progress.IsVisible = !string.IsNullOrEmpty(_progress.Text);
    }

    private async Task ReadClipboardViaDaemonAsync()
    {
        int seq = ++_seekSeq;
        int noticeSeq = _noticeSeq;
        var reply = await _client.SendAsync(new Request
        {
            Verb = RequestVerb.Read,
            Clipboard = true,
            Display = Environment.GetEnvironmentVariable("DISPLAY"),
            XAuthority = Environment.GetEnvironmentVariable("XAUTHORITY"),
        });
        if (seq != _seekSeq || noticeSeq != _noticeSeq) return;
        ShowNotice(reply is null ? "No daemon is running."
            : reply.Ok ? reply.Notice
            : reply.Error ?? "Could not read the clipboard.");
    }

    private async void OnTextPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_document.Length == 0) return;
        if (!e.GetCurrentPoint(_text).Properties.IsLeftButtonPressed) return;

        var hit = _text.TextLayout.HitTestPoint(e.GetPosition(_text));
        if (!hit.IsInside) return;

        int offset = ReaderNavigation.ClampSeekOffset(_document, _sliceStart + hit.TextPosition);
        _caretAnchor = _caretActive = offset;

        int seq = ++_seekSeq;
        int noticeSeq = _noticeSeq;
        var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Seek, Offset = offset });
        if (seq != _seekSeq || noticeSeq != _noticeSeq) return;
        ShowNotice(reply is null ? "No daemon is running."
            : reply.Ok ? null
            : reply.Error ?? "The daemon refused to seek.");
    }

    private async void OnTextKeyDown(object? sender, KeyEventArgs e)
    {
        if (_document.Length == 0) return;

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            int curSelMin = Math.Min(_text.SelectionStart, _text.SelectionEnd);
            int curSelMax = Math.Max(_text.SelectionStart, _text.SelectionEnd);
            int progMin = Math.Min(_programmaticSelection.Start, _programmaticSelection.End);
            int progMax = Math.Max(_programmaticSelection.Start, _programmaticSelection.End);
            bool mouseSelection = _text.SelectionStart != _text.SelectionEnd
                && (curSelMin != progMin || curSelMax != progMax);

            int selStart = mouseSelection ? _sliceStart + curSelMin : Math.Min(_caretAnchor, _caretActive);
            int offset = ReaderNavigation.ClampSeekOffset(_document, selStart);
            int seq = ++_seekSeq;
            int noticeSeq = _noticeSeq;
            var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Seek, Offset = offset });
            if (seq != _seekSeq || noticeSeq != _noticeSeq) return;
            ShowNotice(reply is null ? "No daemon is running."
                : reply.Ok ? null
                : reply.Error ?? "The daemon refused to seek.");
            return;
        }

        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End))
            return;

        e.Handled = true;
        int next = ComputeNextCaretOffset(e.Key, e.KeyModifiers);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        next = shift
            ? ReaderNavigation.SnapOffLowSurrogate(_document, Math.Clamp(next, 0, _document.Length))
            : ReaderNavigation.ClampSeekOffset(_document, next);

        if (shift) _caretActive = next;
        else _caretAnchor = _caretActive = next;

        ApplyCaretSelection();
    }

    private int ComputeNextCaretOffset(Key key, KeyModifiers modifiers)
    {
        bool ctrl = modifiers.HasFlag(KeyModifiers.Control);
        if (!ctrl && key is Key.Up or Key.Down or Key.Home or Key.End && TryVisualLineMove(key, out int visualWhole))
            return visualWhole;
        return ReaderNavigation.NextOffset(_document, _caretActive, key, modifiers, _isRtl);
    }

    private static int VisualLineMaxIndex(IReadOnlyList<TextLine> lines, int lineIndex, string sliceText)
    {
        var line = lines[lineIndex];
        int end = line.NewLineLength == 0 && lineIndex + 1 < lines.Count
            ? Math.Max(line.FirstTextSourceIndex, lines[lineIndex + 1].FirstTextSourceIndex - 1)
            : line.FirstTextSourceIndex + Math.Max(0, line.Length - line.NewLineLength);

        if (end > line.FirstTextSourceIndex && end < sliceText.Length
            && char.IsLowSurrogate(sliceText[end])
            && char.IsHighSurrogate(sliceText[end - 1]))
        {
            end--;
        }
        return end;
    }

    private bool TryVisualLineMove(Key key, out int wholeOffset)
    {
        wholeOffset = _caretActive;
        string sliceText = _text.Text ?? "";
        int sliceLen = sliceText.Length;
        if (sliceLen == 0) return false;

        if (_text.TextLayout.TextLines.Count == 0)
        {
            double width = _scroller.Viewport.Width > 0 ? _scroller.Viewport.Width : 800;
            _text.Measure(new Size(width, double.PositiveInfinity));
        }

        var lines = _text.TextLayout.TextLines;
        if (lines.Count == 0) return false;

        int local = Math.Clamp(_caretActive - _sliceStart, 0, sliceLen);
        int lineIndex = _text.TextLayout.GetLineIndexFromCharacterIndex(local, trailingEdge: false);
        if (lineIndex < 0 || lineIndex >= lines.Count) return false;

        switch (key)
        {
            case Key.Home:
                wholeOffset = _sliceStart + lines[lineIndex].FirstTextSourceIndex;
                return true;
            case Key.End:
                wholeOffset = _sliceStart + VisualLineMaxIndex(lines, lineIndex, sliceText);
                return true;
            case Key.Up:
                if (lineIndex == 0) { if (_sliceStart > 0) return false; wholeOffset = 0; return true; }
                return MoveToLine(lines, lineIndex, lineIndex - 1, local, sliceText, out wholeOffset);
            case Key.Down:
                if (lineIndex == lines.Count - 1) { if (_sliceStart + sliceLen < _document.Length) return false; wholeOffset = _document.Length; return true; }
                return MoveToLine(lines, lineIndex, lineIndex + 1, local, sliceText, out wholeOffset);
            default:
                return false;
        }
    }

    private bool MoveToLine(IReadOnlyList<TextLine> lines, int currentLine, int targetLine, int local, string sliceText, out int wholeOffset)
    {
        double x = lines[currentLine].GetDistanceFromCharacterHit(new CharacterHit(local));
        var hit = lines[targetLine].GetCharacterHitFromDistance(x);
        int targetLocal = Math.Clamp(
            hit.FirstCharacterIndex + hit.TrailingLength,
            lines[targetLine].FirstTextSourceIndex,
            VisualLineMaxIndex(lines, targetLine, sliceText));
        targetLocal = ReaderNavigation.SnapOffLowSurrogate(sliceText, targetLocal);
        wholeOffset = _sliceStart + targetLocal;
        return true;
    }

    private void ApplyCaretSelection()
    {
        ResliceForOffset(_caretActive);
        string sliceText = _text.Text ?? "";
        int sliceLen = sliceText.Length;
        int localAnchor = Math.Clamp(_caretAnchor - _sliceStart, 0, sliceLen);
        int localActive = Math.Clamp(_caretActive - _sliceStart, 0, sliceLen);

        if (_caretAnchor == _caretActive)
        {
            int start = ReaderNavigation.SnapOffLowSurrogate(sliceText, Math.Clamp(localActive, 0, Math.Max(0, sliceLen - 1)));
            int width = (start + 1 < sliceLen
                && char.IsHighSurrogate(sliceText[start])
                && char.IsLowSurrogate(sliceText[start + 1])) ? 2 : 1;
            _text.SelectionStart = start;
            _text.SelectionEnd = Math.Min(start + width, sliceLen);
        }
        else
        {
            _text.SelectionStart = Math.Min(localAnchor, localActive);
            _text.SelectionEnd = Math.Max(localAnchor, localActive);
        }

        _programmaticSelection = (_text.SelectionStart, _text.SelectionEnd);
        BringIntoView(localActive);
    }

    private async Task SpeakHistoryEntryAsync(string text)
    {
        int seq = ++_seekSeq;
        int noticeSeq = _noticeSeq;
        var reply = await _client.SendAsync(new Request
        {
            Verb = RequestVerb.Seek,
            Offset = 0,
            Text = text,
        });
        if (seq != _seekSeq || noticeSeq != _noticeSeq) return;
        ShowNotice(reply is null ? "No daemon is running."
            : reply.Ok ? null
            : reply.Error ?? "The daemon refused to speak.");
    }

    private async Task<string?> SpeakTextCoreAsync(string text, string? voice = null)
    {
        var reply = await _client.SendAsync(new Request
        {
            Verb = RequestVerb.Seek,
            Offset = 0,
            Text = text,
            Voice = voice,
        });
        return reply is null ? "No daemon is running."
            : reply.Ok ? null
            : reply.Error ?? "The daemon refused to speak.";
    }

    private void OnFileDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnFileDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        await HandleDroppedFileAsync(e.DataTransfer.TryGetFiles()?.FirstOrDefault());
    }
}
