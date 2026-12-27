using Avalonia.Automation;
using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform.Storage;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Ui;

/// <summary>
/// The selection, with the word being spoken highlighted, and a click anywhere in
/// it to start again from there.
///
/// <para><b>Why a slice and not the whole document.</b> R-9 caps a selection at
/// 100 KB and the truncation Phase 4 measured was 102,338 characters. Handing
/// that to one control and moving <c>SelectionStart</c> was measured at
/// <b>110 ms per move</b> — <c>spike/avalonia-bigtext</c>, 2026-08-18 — because
/// changing a selection invalidates a visual the size of the document, and
/// rebuilding <c>Inlines</c> instead was no better at 95 ms. A highlight moves
/// three to four times a second, so both spend most of a 250 ms budget on one
/// word, and both look perfect on a test paragraph.</para>
///
/// <para>So the control is only ever given <see cref="WindowChars"/> characters
/// around the current offset: 14 ms per move at the same cap, and the cost stops
/// depending on how much the user selected. The slice is re-cut only when the
/// offset approaches its edge, which the measurement did not assume — the real
/// thing is cheaper than the number above.</para>
///
/// <para>Everything here is in <em>whole-text</em> coordinates on the wire.
/// <see cref="_sliceStart"/> is the only place the local ones exist, and it is
/// added back before anything leaves this class.</para>
/// </summary>
public sealed class ReaderTab : UserControl
{
    /// <summary>
    /// How much of the document the control holds. 12,000 measured at 14 ms
    /// median / 84 ms p95 per move against a 250 ms budget; 25,000 costs 155 ms
    /// p95 and 50,000 costs 159 ms with a 301 ms tail. This is three to four
    /// screenfuls, so scrolling around the word being read stays local.
    /// </summary>
    private const int WindowChars = 12_000;

    /// <summary>
    /// How close the offset may come to the slice's edge before it is re-cut.
    /// Without it the slice moves on every word and pays its layout cost every
    /// time, which is the measurement's assumption rather than its conclusion.
    /// </summary>
    private const int ReslicMargin = 3_000;

    /// <summary>A short history, bounded here because nothing else will bound it.</summary>
    private const int HistoryLimit = 20;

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

    /// <summary>The full text of each "Recently read" row, same order as the rows.</summary>
    private readonly List<string> _historyTexts = [];

    /// <summary>The text of the last utterance, for the Export tab to offer.</summary>
    public string Document => _document;

    /// <summary>Live sentence &amp; ETA progress text (empty when no document is loaded).</summary>
    public string ProgressText => _progress.Text ?? "";

    /// <summary>Test seam for clipboard reads in headless tests.</summary>
    internal Func<Task<string?>>? ReadClipboardTextAsync { get; set; }

    /// <summary>The whole utterance, in the coordinates every event uses.</summary>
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
    private int _length;
    private int _caretAnchor;
    private int _caretActive;
    private (int Start, int End) _programmaticSelection;
    private int _seekSeq;
    private int _noticeSeq;

    /// <summary>
    /// Set when a Preparing transition arrives, read when the paint that shows it
    /// returns. Phase 6's finding 6: "the tray shows Preparing within 150 ms" is
    /// two numbers — press → acknowledge, measured at 28 ms in Phase 3, and
    /// acknowledge → painted, which had no instrument until this one. One number
    /// spanning two processes and a repaint cannot be checked by anyone.
    /// </summary>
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

        // Tunnel, so the click is seen before the control's own selection
        // handling consumes it.
        _text.AddHandler(PointerPressedEvent, OnTextPressed, RoutingStrategies.Tunnel);

        // Review item 94: a dropped .txt file is read aloud. Tunnel, so the TextBox
        // inside does not take the drop first.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnFileDragOver, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
        AddHandler(DragDrop.DropEvent, OnFileDrop, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);

        // The keyboard path to the same verb (review item 46): move the caret with
        // Shift+arrows or select, then press Enter to read from there.
        _text.Focusable = true;
        AutomationProperties.SetName(_text, "Text being read");
        AutomationProperties.SetName(_history, "Recently read. Press Enter to read the selected one again");
        AutomationProperties.SetName(_scroller, "Text being read, scrollable");
        AutomationProperties.SetName(_pasteAndRead, "Paste from clipboard and read aloud");
        AutomationProperties.SetName(_readClipboard, "Ask daemon to read system clipboard");
        AutomationProperties.SetName(_progress, "Reading progress");
        _pasteAndRead.Click += async (_, _) => await PasteAndReadAsync();
        _readClipboard.Click += async (_, _) => await ReadClipboardViaDaemonAsync();
        _text.KeyDown += OnTextKeyDown;
        _history.DoubleTapped += async (_, _) => await ReadHistoryAsync();
        _history.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await ReadHistoryAsync();
        };

        var headerBar = new DockPanel { LastChildFill = true };
        var clipButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _pasteAndRead, _readClipboard },
        };
        clipButtons.SetValue(DockPanel.DockProperty, Dock.Right);
        headerBar.Children.Add(clipButtons);
        headerBar.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { _state, _progress },
        });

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
                new StackPanel
                {
                    [DockPanel.DockProperty] = Dock.Bottom,
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = "Recently read", Opacity = 0.7, Margin = new Thickness(0, 8, 0, 0) },
                        _history,
                    },
                },
                _scroller,
            },
        };

        Show(SpeechState.Idle);
    }

    /// <summary>Milliseconds from the Preparing event arriving to the paint that showed it.</summary>
    public double LastPaintLatencyMs { get; private set; } = double.NaN;

    // ------------------------------------------------------------- the stream

    /// <summary>
    /// The first line of a subscription. Opening the window mid-read is supposed
    /// to snap straight to the right word, and this is the whole mechanism: the
    /// snapshot carries state, text and offset together, so there is no second
    /// call and no gap to race.
    /// </summary>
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

                // Text and Notice ride on this transition and only this one —
                // it is the earliest moment (28 ms, not the ~750 ms first audio)
                // and the only one where either changes.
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

            // Nothing speakable in the text (item 42): say so instead of
            // letting the key look dead.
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

    /// <summary>
    /// Stop the clock on the frame that actually showed the transition, not on
    /// the line after the property was set. The plan says "again after the icon
    /// update returns"; a returned setter is not a pixel, and the difference is
    /// the entire quantity being claimed.
    /// </summary>
    private void MeasurePaint()
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;

        long started = _preparingAtTicks;
        top.RequestAnimationFrame(_ =>
        {
            LastPaintLatencyMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        });
    }

    public void ShowDisconnected()
    {
        // Not blank, and not pretending. The daemon owning the tray means killing
        // it takes the icon away; the window stays, says so, and comes back by
        // itself on the next press.
        _currentState = SpeechState.Idle;
        _paused = false;
        _state.Text = "not connected — the next hotkey press starts the engine again";
        _progress.Text = "";
        _progress.IsVisible = false;
        _text.SelectionStart = _text.SelectionEnd = 0;
        _programmaticSelection = (0, 0);

        // A daemon that is gone is reading nothing; without this the Export
        // tab's "busy" message would wait for an Idle that never arrives.
        StateChanged?.Invoke(SpeechState.Idle);
    }

    // ------------------------------------------------------------- the window

    private void SetDocument(string text, string? notice, bool remember)
    {
        _document = text;
        _isRtl = ReaderNavigation.IsRtlDocument(text);
        _text.FlowDirection = _isRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        _text.TextAlignment = _isRtl ? TextAlignment.Right : TextAlignment.Left;
        _sentenceStarts = ComputeSentenceStarts(text);
        _wordStarts = ComputeWordStarts(text);
        ShowNotice(notice);
        _sliceStart = -1;                       // force a cut on the next move
        _sliceLength = 0;
        _caretAnchor = 0;
        _caretActive = 0;
        MoveTo(0, 0);

        if (remember && text.Length > 0)
            ReaderHistory.Push(_historyTexts, _history.Items, text, Summarize, HistoryLimit);
    }

    private void MoveTo(int offset, int length)
    {
        if (_document.Length == 0)
        {
            _sliceStart = 0;
            _sliceLength = 0;
            _offset = 0;
            _length = 0;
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
        _length = Math.Clamp(length, 0, _document.Length - _offset);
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
        _text.SelectionEnd = Math.Clamp(start + Math.Max(_length, minWidth), 0, sliceLength);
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

        // Only re-measure when the slice text or viewport width changed; calling
        // Measure on every word highlight tick re-laid out 12,000 chars 4x/sec.
        string sliceText = _text.Text ?? "";
        if (!ReferenceEquals(sliceText, _lastMeasuredSlice)
            || Math.Abs(viewportWidth - _lastMeasuredWidth) > 0.5)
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

    /// <summary>Every state the stream reports. The Export tab waits on it for the reading to end.</summary>
    public event Action<SpeechState>? StateChanged;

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
        _progress.Text = FormatProgress(_document, _sentenceStarts, _offset, _currentState, _paused, wordStarts: _wordStarts);
        _progress.IsVisible = !string.IsNullOrEmpty(_progress.Text);
    }

    private static List<int> ComputeSentenceStarts(string text)
    {
        var starts = new List<int>();
        if (string.IsNullOrWhiteSpace(text)) return starts;
        int cursor = 0;
        foreach (string sentence in SentenceChunker.SplitSentences(text, maxLength: 1))
        {
            int start = -1;
            foreach (char ch in sentence)
            {
                if (char.IsWhiteSpace(ch)) continue;
                while (cursor < text.Length && char.IsWhiteSpace(text[cursor])) cursor++;
                if (cursor >= text.Length || text[cursor] != ch) return starts;
                if (start < 0) start = cursor;
                cursor++;
            }
            if (start >= 0) starts.Add(start);
        }
        return starts;
    }

    /// <summary>
    /// Format live reading progress such as <c>Sentence 3/14 · ~1m 20s left</c>.
    /// </summary>
    internal static string FormatProgress(
        string document,
        IReadOnlyList<int> sentenceStarts,
        int offset,
        SpeechState state,
        bool paused,
        double wordsPerMinute = 165.0,
        List<int>? wordStarts = null)
    {
        if (string.IsNullOrWhiteSpace(document) || sentenceStarts.Count == 0)
            return "";

        int clamped = Math.Clamp(offset, 0, document.Length);
        int current = FindSentenceNumber(sentenceStarts, clamped);

        int wordsLeft = wordStarts is not null
            ? CountWordsFromPrecomputed(wordStarts, clamped)
            : CountWords(document.AsSpan(clamped));
        int secondsLeft = wordsLeft == 0
            ? 0
            : Math.Max(1, (int)Math.Round(wordsLeft / (wordsPerMinute / 60.0)));

        string eta = secondsLeft >= 60
            ? $"~{secondsLeft / 60}m {secondsLeft % 60:00}s left"
            : $"~{secondsLeft}s left";

        string suffix = state == SpeechState.Idle
            ? $" ({sentenceStarts.Count} {(sentenceStarts.Count == 1 ? "sentence" : "sentences")})"
            : paused
                ? $" · {eta} · paused"
                : $" · {eta}";

        return $"Sentence {current}/{sentenceStarts.Count}{suffix}";
    }

    private static int FindSentenceNumber(IReadOnlyList<int> starts, int offset)
    {
        int lo = 0, hi = starts.Count - 1, ans = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (starts[mid] <= offset) { ans = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return ans + 1;
    }

    private static List<int> ComputeWordStarts(string text)
    {
        var starts = new List<int>();
        bool inWord = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (BoundaryPlanner.IsWordCharAt(text, i))
            {
                if (!inWord) { starts.Add(i); inWord = true; }
            }
            else
            {
                inWord = false;
            }
        }
        return starts;
    }

    private static int CountWordsFromPrecomputed(List<int> wordStarts, int offset)
    {
        int idx = wordStarts.BinarySearch(offset);
        if (idx < 0) idx = ~idx;
        return wordStarts.Count - idx;
    }

    private static int CountWords(ReadOnlySpan<char> span)
    {
        string text = span.ToString();
        int count = 0;
        bool inWord = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (BoundaryPlanner.IsWordCharAt(text, i))
            {
                if (!inWord) { count++; inWord = true; }
            }
            else
            {
                inWord = false;
            }
        }
        return count;
    }

    internal async Task PasteAndReadAsync()
    {
        int seq = ++_seekSeq;
        int noticeSeq = _noticeSeq;
        string? text = null;
        try
        {
            if (ReadClipboardTextAsync is { } custom)
            {
                text = await custom();
            }
            else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                text = await clipboard.TryGetTextAsync();
            }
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

    private static string Summarize(string text)
    {
        string one = text.ReplaceLineEndings(" ").Trim();
        if (one.Length <= 90) return one;
        int cut = 90;
        if (char.IsHighSurrogate(one[cut - 1]) && char.IsLowSurrogate(one[cut]))
            cut--;
        return one[..cut] + "…";
    }

    // ------------------------------------------------------- click a word

    /// <summary>
    /// Click-a-word-to-jump. The <c>seek</c> verb, not <c>ApplySkip</c>: seek
    /// renders from the offset while keeping boundaries in whole-text
    /// coordinates, which is the one coordinate space on the wire.
    ///
    /// <para>Deliberately not debounced. A click is aimed at a word, and dropping
    /// it silently would leave the user having clicked and heard nothing.</para>
    /// </summary>
    private async void OnTextPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_document.Length == 0) return;
        if (!e.GetCurrentPoint(_text).Properties.IsLeftButtonPressed) return;

        var point = e.GetPosition(_text);
        var hit = _text.TextLayout.HitTestPoint(point);
        if (!hit.IsInside) return;

        // Local to whole-text, once, here. The daemon snaps to the start of the
        // containing word, so the click need not be precise — and it uses the
        // same word rule the highlight does.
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

    /// <summary>Keyboard navigation and Enter-to-seek on the reader text.</summary>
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

            int selStart = mouseSelection
                ? _sliceStart + curSelMin
                : Math.Min(_caretAnchor, _caretActive);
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
        if (!ctrl && key is Key.Up or Key.Down or Key.Home or Key.End)
        {
            if (TryVisualLineMove(key, out int visualWhole))
                return visualWhole;
        }
        return ReaderNavigation.NextOffset(_document, _caretActive, key, modifiers, _isRtl);
    }

    private static int VisualLineMaxIndex(IReadOnlyList<TextLine> lines, int lineIndex, string sliceText)
    {
        var line = lines[lineIndex];
        int end;
        if (line.NewLineLength == 0 && lineIndex + 1 < lines.Count)
        {
            end = Math.Max(line.FirstTextSourceIndex, lines[lineIndex + 1].FirstTextSourceIndex - 1);
        }
        else
        {
            end = line.FirstTextSourceIndex + Math.Max(0, line.Length - line.NewLineLength);
        }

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
                if (lineIndex == 0)
                {
                    if (_sliceStart > 0) return false;
                    wholeOffset = 0;
                    return true;
                }
                else
                {
                    double x = lines[lineIndex].GetDistanceFromCharacterHit(new CharacterHit(local));
                    int targetLine = lineIndex - 1;
                    var hit = lines[targetLine].GetCharacterHitFromDistance(x);
                    int targetLocal = Math.Clamp(
                        hit.FirstCharacterIndex + hit.TrailingLength,
                        lines[targetLine].FirstTextSourceIndex,
                        VisualLineMaxIndex(lines, targetLine, sliceText));
                    targetLocal = ReaderNavigation.SnapOffLowSurrogate(sliceText, targetLocal);
                    wholeOffset = _sliceStart + targetLocal;
                    return true;
                }

            case Key.Down:
                if (lineIndex == lines.Count - 1)
                {
                    if (_sliceStart + sliceLen < _document.Length) return false;
                    wholeOffset = _document.Length;
                    return true;
                }
                else
                {
                    double x = lines[lineIndex].GetDistanceFromCharacterHit(new CharacterHit(local));
                    int targetLine = lineIndex + 1;
                    var hit = lines[targetLine].GetCharacterHitFromDistance(x);
                    int targetLocal = Math.Clamp(
                        hit.FirstCharacterIndex + hit.TrailingLength,
                        lines[targetLine].FirstTextSourceIndex,
                        VisualLineMaxIndex(lines, targetLine, sliceText));
                    targetLocal = ReaderNavigation.SnapOffLowSurrogate(sliceText, targetLocal);
                    wholeOffset = _sliceStart + targetLocal;
                    return true;
                }

            default:
                return false;
        }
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
            int start = Math.Clamp(localActive, 0, Math.Max(0, sliceLen - 1));
            start = ReaderNavigation.SnapOffLowSurrogate(sliceText, start);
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

    /// <summary>Read the selected "Recently read" row again, as typed text.</summary>
    private async Task ReadHistoryAsync()
    {
        int i = _history.SelectedIndex;
        if (i < 0 || i >= _historyTexts.Count) return;
        int seq = ++_seekSeq;
        int noticeSeq = _noticeSeq;
        var reply = await _client.SendAsync(new Request
        {
            Verb = RequestVerb.Seek,
            Offset = 0,
            Text = _historyTexts[i],
        });
        if (seq != _seekSeq || noticeSeq != _noticeSeq) return;
        ShowNotice(reply is null ? "No daemon is running."
            : reply.Ok ? null
            : reply.Error ?? "The daemon refused to speak.");
    }

    /// <summary>Largest dropped file the Reader will read (same limit as Export's loader).</summary>
    private const long MaxDroppedFileBytes = 2 * 1024 * 1024;

    /// <summary>Read typed or pasted text aloud, interrupting active playback from offset 0.</summary>
    public Task<string?> SpeakTextAsync(string text, string? voice = null)
    {
        text = text.Trim();
        if (text.Length == 0) return Task.FromResult<string?>("Nothing to read, the text is empty.");
        _seekSeq++;
        return SpeakTextCoreAsync(text, voice);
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
        var item = e.DataTransfer.TryGetFiles()?.FirstOrDefault();
        await HandleDroppedFileAsync(item);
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
            if (stream.CanSeek && stream.Length > MaxDroppedFileBytes)
            {
                ShowNotice("That file is larger than 2 MB; split it first.");
                return;
            }

            string? text = await ReadBoundedTextAsync(stream, MaxDroppedFileBytes);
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

    private static async Task<string?> ReadBoundedTextAsync(Stream stream, long maxBytes)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[65536];
        long total = 0;

        while (true)
        {
            int n = await stream.ReadAsync(buffer, 0, buffer.Length);
            if (n == 0) break;
            total += n;
            if (total > maxBytes) return null;
            ms.Write(buffer, 0, n);
        }

        ms.Position = 0;
        using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync();
    }
}
