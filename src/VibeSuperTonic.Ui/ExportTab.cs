using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Ui.ViewModels;
using VibeSuperTonic.Ui.Views.Export;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Render text to an audio file (WAV, MP3, AAC, FLAC) through the daemon's
/// <see cref="RequestVerb.Render"/> verb, with chapter splitting and live preview.
/// </summary>
public sealed class ExportTab : UserControl
{
    private const long MaxTextFileBytes = 5 * 1024 * 1024;
    private const int PreviewChars = 400;

    private readonly DaemonClient _client;
    private readonly ReaderTab _reader;
    private readonly ExportViewModel _vm;

    private readonly TextBox _text = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 160,
        Watermark = "Type or paste text, or load a text file…",
    };
    private readonly ComboBox _engineFilter = new()
    {
        MinWidth = 140,
        ItemsSource = new[] { "all engines" },
        SelectedIndex = 0,
    };
    private readonly ComboBox _voice = new() { MinWidth = 220, MaxWidth = 360 };
    private readonly ComboBox _format = new() { MinWidth = 200, MaxWidth = 320 };
    private readonly ComboBox _bitrate = new() { MinWidth = 110 };
    private readonly TextBlock _bitrateLabel = Controls.Ui.Label("Bitrate");
    private readonly TextBlock _formatNote = Controls.Ui.Label("");
    private readonly TextBlock _status = Controls.Ui.Label("");
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, IsVisible = false };
    private readonly Button _export = new() { Content = "Export…" };
    private readonly Button _cancel = new() { Content = "Cancel", IsEnabled = false };
    private readonly Button _preview = new() { Content = "Preview" };
    private readonly Button _stopPreview = new() { Content = "Stop preview" };
    private readonly Button _load = new() { Content = "Load text file…" };
    private readonly Button _useReader = new() { Content = "Use the last text read" };
    private readonly Button _read = new() { Content = "Read" };
    private readonly CheckBox _splitChapters = Controls.Ui.CheckBox("Split chapters (# headings / ---) into numbered files");

    private List<VoiceEntry> _voices = [];
    private FfmpegTools? _ffmpeg;
    private string? _bundled;
    private Task<(string? Bundled, FfmpegTools? Tools)>? _ffmpegTask;

    private RenderSession? _session;
    private volatile bool _cancelRequested;
    private readonly ExportBusyGate _busy = new();

    private bool _exporting;
    private bool _updatingVoices;
    private bool _updatingFormats;
    private int _loadSeq;
    private int _statusSeq;

    internal Func<ExportFormat, Task<string?>>? PickExportPathAsync { get; set; }
    internal Func<(string? Bundled, FfmpegTools? Tools)>? DetectFfmpeg { get; set; }

    public ExportTab(DaemonClient client, ReaderTab reader)
    {
        _client = client;
        _reader = reader;
        _vm = new ExportViewModel(client);

        _format.ItemsSource = Enum.GetValues<ExportFormat>().ToList();
        ExportFormatPanel.ConfigureTemplates(_voice, _format, FormatVoiceLabel, Suffix);
        _format.SelectedIndex = 0;
        _format.SelectionChanged += (_, _) => { if (!_updatingFormats) UpdateFormatNote(); };
        _bitrate.ItemsSource = ExportFormats.Bitrates.Select(b => $"{b} kbit/s").ToList();
        _bitrate.SelectedIndex = ExportFormats.Bitrates.ToList().IndexOf(ExportFormats.DefaultBitrateKbps);
        UpdateFormatNote();

        ExportFormatPanel.SetTabAutomationNames(
            _text, _status, _export, _cancel, _preview, _stopPreview, _load, _useReader, _read,
            _progress, _bitrateLabel, _formatNote);

        _voice.ItemsSource = new[] { ExportViewModel.DefaultVoiceLabel };
        _voice.SelectedIndex = 0;
        _engineFilter.SelectionChanged += (_, _) => { if (!_updatingVoices) PopulateVoiceItems(); };
        _engineFilter.ItemTemplate = new FuncDataTemplate<string>((s, _) => new TextBlock
        {
            Text = s ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        _load.Click += async (_, _) => await LoadFileAsync();
        _useReader.Click += (_, _) =>
        {
            if (_exporting) return;
            if (_reader.Document.Length > 0) _text.Text = _reader.Document;
            else { _statusSeq++; _status.Text = "Nothing has been read in this window yet."; }
        };

        _read.Click += async (_, _) =>
        {
            if (_exporting) return;
            int statusSeq = ++_statusSeq;
            string? err = await _reader.SpeakTextAsync(_text.Text ?? "", ChosenVoice);
            if (statusSeq != _statusSeq || _exporting) return;
            _statusSeq++;
            _status.Text = err ?? "Reading the text aloud…";
        };

        _export.Click += async (_, _) => await ExportAsync();
        _cancel.Click += (_, _) => Cancel();
        _preview.Click += async (_, _) => await PreviewAsync();
        _stopPreview.Click += async (_, _) => await _client.SendAsync(new Request { Verb = RequestVerb.Stop });

        var formatPanel = new ExportFormatPanel(_engineFilter, _voice, _format, _bitrateLabel, _bitrate, _formatNote, _splitChapters);
        Content = ExportFormatPanel.BuildTabContent(
            _load, _useReader, _read, _text, formatPanel, _export, _cancel, _preview, _stopPreview, _progress, _status);

        AttachedToVisualTree += async (_, _) =>
        {
            _reader.StateChanged -= OnReaderStateChanged;
            _reader.StateChanged += OnReaderStateChanged;
            await RefreshAsync();
        };
        DetachedFromVisualTree += (_, _) => _reader.StateChanged -= OnReaderStateChanged;
    }

    private void OnReaderStateChanged(SpeechState state)
    {
        if (_busy.OnState(state) is { } ready && !_exporting)
        {
            _statusSeq++;
            _status.Text = ready;
        }
    }

    private string Suffix(ExportFormat f) =>
        FfmpegTools.Unavailable(f, _ffmpeg, _bundled) is null ? "" : "  — unavailable";

    private async Task RefreshAsync()
    {
        var lease = _vm.Gate.Begin();
        await Task.WhenAll(RefreshVoicesAsync(lease.Sequence, lease.Token), RefreshFfmpegAsync(lease.Sequence));
    }

    private async Task RefreshVoicesAsync(long seq, CancellationToken token)
    {
        List<VoiceEntry>? list;
        try { list = await _vm.FetchVoicesAsync(seq, token); }
        catch (OperationCanceledException) { return; }

        if (list is null || !_vm.Gate.IsCurrent(seq) || _exporting) return;

        _voices = list;
        var engines = ExportViewModel.BuildEngineFilters(_voices);

        _updatingVoices = true;
        try
        {
            string? prevFilter = _engineFilter.SelectedItem as string;
            _engineFilter.ItemsSource = engines;
            _engineFilter.SelectedItem = prevFilter is not null && engines.Contains(prevFilter) ? prevFilter : engines[0];
        }
        finally { _updatingVoices = false; }

        PopulateVoiceItems();
    }

    private async Task RefreshFfmpegAsync(long seq)
    {
        if (_ffmpeg is not null) return;

        var task = _ffmpegTask;
        if (task is null)
        {
            var detector = DetectFfmpeg;
            task = detector is not null
                ? Task.Run(detector)
                : Task.Run(() => (FfmpegDetector.BundledPath(), FfmpegDetector.Detect()));
            _ffmpegTask = task;
        }

        var (bundled, ffmpeg) = await task;
        if (ReferenceEquals(_ffmpegTask, task)) _ffmpegTask = null;

        if (ffmpeg is not null || _vm.Gate.IsCurrent(seq))
        {
            _bundled = bundled;
            _ffmpeg = ffmpeg;
        }

        if (_exporting) return;
        RebuildFormatItems();
    }

    private void RebuildFormatItems()
    {
        int keep = Math.Max(0, _format.SelectedIndex);
        _updatingFormats = true;
        try
        {
            _format.ItemsSource = null;
            _format.ItemsSource = Enum.GetValues<ExportFormat>().ToList();
            _format.SelectedIndex = keep;
        }
        finally { _updatingFormats = false; }
        UpdateFormatNote();
    }

    private void PopulateVoiceItems()
    {
        string filter = _engineFilter.SelectedItem as string ?? "all engines";
        var items = ExportViewModel.BuildVoiceIds(_voices, filter);
        string? chosen = _voice.SelectedItem as string;
        _voice.ItemsSource = items;
        _voice.SelectedItem = chosen is not null && items.Contains(chosen)
            ? chosen
            : ExportViewModel.DefaultVoiceLabel;
    }

    private string FormatVoiceLabel(string? id) => ExportViewModel.FormatVoiceLabel(_voices, id);

    private ExportFormat ChosenFormat => _format.SelectedItem is ExportFormat f ? f : ExportFormat.Wav;

    private int ChosenBitrate =>
        _bitrate.SelectedIndex >= 0 && _bitrate.SelectedIndex < ExportFormats.Bitrates.Count
            ? ExportFormats.Bitrates[_bitrate.SelectedIndex]
            : ExportFormats.DefaultBitrateKbps;

    private void UpdateFormatNote()
    {
        string note = FfmpegTools.Unavailable(ChosenFormat, _ffmpeg, _bundled) ?? "";
        _formatNote.Text = note;
        _formatNote.IsVisible = note.Length > 0;
        bool lossy = ExportFormats.HasBitrate(ChosenFormat);
        _bitrate.IsVisible = lossy;
        _bitrateLabel.IsVisible = lossy;
        _formatNote.TextWrapping = TextWrapping.Wrap;
    }

    private string? ChosenVoice =>
        _voice.SelectedItem is string s && s != ExportViewModel.DefaultVoiceLabel ? s : null;

    private async Task LoadFileAsync()
    {
        if (_exporting) return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load a text file",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Text") { Patterns = ["*.txt", "*.md", "*.text"] },
                FilePickerFileTypes.All,
            ],
        });
        if (files.Count == 0 || _exporting) return;
        await LoadFromFileAsync(files[0]);
    }

    internal async Task LoadFromFileAsync(IStorageFile file)
    {
        if (_exporting) return;
        int seq = ++_loadSeq;
        int statusSeq = ++_statusSeq;
        try
        {
            var (text, statusMsg) = await ExportFormatPanel.ReadTextFileBoundedAsync(
                file, MaxTextFileBytes, () => seq == _loadSeq && !_exporting);
            if (seq != _loadSeq || _exporting) return;

            if (text is not null)
            {
                _text.Text = text;
                _statusSeq++;
                _status.Text = statusMsg;
            }
            else if (statusMsg is not null && statusSeq == _statusSeq)
            {
                _statusSeq++;
                _status.Text = statusMsg;
            }
        }
        catch (Exception ex)
        {
            if (seq == _loadSeq && statusSeq == _statusSeq && !_exporting)
            {
                _statusSeq++;
                _status.Text = $"Could not read {file.Name}: {ex.Message}";
            }
        }
    }

    private async Task PreviewAsync()
    {
        if (_exporting) return;
        string text = (_text.Text ?? "").Trim();
        if (text.Length == 0)
        {
            _statusSeq++;
            _status.Text = "Nothing to preview — the text is empty.";
            return;
        }
        text = ExportFormatPanel.TruncatePreviewText(text, PreviewChars);

        int statusSeq = ++_statusSeq;
        var reply = await _client.SendAsync(new Request
        {
            Verb = RequestVerb.Seek,
            Offset = 0,
            Voice = ChosenVoice,
            Text = text,
        });
        if (statusSeq != _statusSeq || _exporting) return;

        _statusSeq++;
        _status.Text = reply is null ? "No daemon is running."
            : reply.Ok ? "Previewing the first part of the text…"
            : reply.Error ?? "The daemon refused to speak.";
    }

    private async Task<string?> PickExportPathFromDialogAsync(ExportFormat format)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;

        string ext = ExportFormats.Extension(format);
        var target = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export audio",
            SuggestedFileName = "speech" + ext,
            DefaultExtension = ext.TrimStart('.'),
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(ExportFormats.ShortName(format)) { Patterns = ["*" + ext] }],
        });
        return target?.TryGetLocalPath();
    }

    internal async Task ExportAsync()
    {
        if (_exporting) return;
        _exporting = true;
        _loadSeq++;
        _export.IsEnabled = false;
        bool busySet = false;
        try
        {
            string text = _text.Text ?? "";
            if (string.IsNullOrWhiteSpace(text))
            {
                _statusSeq++;
                _status.Text = "Nothing to export — the text is empty.";
                return;
            }

            ExportFormat format = ChosenFormat;
            string? voice = ChosenVoice;
            int bitrate = ChosenBitrate;
            if (ExportFormats.NeedsFfmpeg(format) && _ffmpeg is null && _ffmpegTask is { } pendingFfmpeg)
            {
                var (bundled, detected) = await pendingFfmpeg;
                if (ReferenceEquals(_ffmpegTask, pendingFfmpeg)) _ffmpegTask = null;
                _bundled = bundled;
                _ffmpeg = detected;
                RebuildFormatItems();
            }
            if (FfmpegTools.Unavailable(format, _ffmpeg, _bundled) is { } why)
            {
                _statusSeq++;
                _status.Text = why;
                return;
            }

            var status = await _client.SendAsync(new Request { Verb = RequestVerb.Status });
            if (status is null)
            {
                _statusSeq++;
                _status.Text = "No daemon is running. Press the hotkey once, or start it from the banner.";
                return;
            }
            if (status.Status is { } s && _busy.Check(s.State) is { } busy)
            {
                _statusSeq++;
                _status.Text = busy;
                return;
            }

            string? path = PickExportPathAsync is not null
                ? await PickExportPathAsync(format)
                : await PickExportPathFromDialogAsync(format);
            if (path is null) return;

            string ext = ExportFormats.Extension(format);
            if (!string.Equals(Path.GetExtension(path), ext, StringComparison.OrdinalIgnoreCase)
                && !ExportRunner.InDocumentPortal(path))
                path += ext;

            if (await SnapDocumentGrant.EnsureAccessibleAsync(path, write: true) is { } unusable)
            {
                _statusSeq++;
                _status.Text = $"Export failed: {unusable}";
                return;
            }

            bool split = !ExportRunner.InDocumentPortal(path)
                         && (_splitChapters.IsChecked == true || ChapterSplitter.ShouldAutoSplit(text));
            IReadOnlyList<ExportChapter> chapters = split
                ? ChapterSplitter.Split(text, forceSplitOnHeadings: _splitChapters.IsChecked == true)
                : [new ExportChapter(1, null, text)];
            if (chapters.Count == 0)
            {
                _statusSeq++;
                _status.Text = "Nothing to export — no speakable chapters found.";
                return;
            }

            _cancelRequested = false;
            SetBusy(true);
            busySet = true;
            int renderStatusSeq = ++_statusSeq;
            var ffmpeg = _ffmpeg;
            var targetEntry = ExportFormatPanel.ResolveTargetVoiceEntry(_voices, voice);
            int fallbackRate = ResolveFallbackSampleRate(targetEntry, voice);

            ExportOutcome outcome = new(ExportStatus.Done, "");
            var writtenPaths = new List<string>(chapters.Count);

            for (int ci = 0; ci < chapters.Count; ci++)
            {
                if (_cancelRequested) { outcome = new ExportOutcome(ExportStatus.Cancelled, "cancelled"); break; }

                var chapter = chapters[ci];
                string chapterPath = ChapterSplitter.BuildChapterPath(path, chapter.Index, chapters.Count);
                string chapterPrefix = chapters.Count > 1
                    ? $"Rendering chapter {chapter.Index}/{chapters.Count}… "
                    : "Rendering… ";
                _status.Text = chapterPrefix.TrimEnd();

                var session = await _client.OpenRenderAsync(new Request
                {
                    Verb = RequestVerb.Render,
                    Voice = voice,
                    Text = chapter.Text,
                });
                if (session is null)
                {
                    _statusSeq++;
                    _status.Text = "No daemon is running. Press the hotkey once, or start it from the banner.";
                    return;
                }

                _session = session;
                int actualRate = 0;
                outcome = await Task.Run(() =>
                {
                    try
                    {
                        string? ReadAndTrackRate()
                        {
                            string? line = session.ReadLine();
                            if (line is not null && Volatile.Read(ref actualRate) == 0
                                && Protocol.TryDecode<Response>(line)?.Audio is { SampleRate: > 0 } hdr)
                            {
                                Volatile.Write(ref actualRate, hdr.SampleRate);
                            }
                            return line;
                        }

                        return ExportRunner.Run(
                            ReadAndTrackRate, format, chapterPath, ffmpeg,
                            () => _cancelRequested,
                            samples => Dispatcher.UIThread.Post(() =>
                            {
                                int effectiveRate = Volatile.Read(ref actualRate);
                                if (effectiveRate <= 0) effectiveRate = fallbackRate;
                                if (_session == session && !_cancelRequested && _statusSeq == renderStatusSeq)
                                    _status.Text = $"{chapterPrefix}{samples / (double)effectiveRate:F0} s of audio so far";
                            }),
                            bitrateKbps: bitrate);
                    }
                    finally { session.Dispose(); }
                });

                if (outcome.Status != ExportStatus.Done) break;
                writtenPaths.Add(chapterPath);
            }

            _statusSeq++;
            _status.Text = ExportFormatPanel.FormatOutcomeStatus(outcome, writtenPaths, path, _busy);
        }
        catch (Exception ex) { _statusSeq++; _status.Text = $"Export failed: {ex.Message}"; }
        finally
        {
            if (busySet) { _session = null; SetBusy(false); }
            else _export.IsEnabled = true;
            _exporting = false;
        }
    }

    private void Cancel()
    {
        _cancelRequested = true;
        _statusSeq++;
        _status.Text = "Cancelling…";
        _session?.Abort();
    }

    private void SetBusy(bool busy)
    {
        _export.IsEnabled = !busy;
        _cancel.IsEnabled = busy;
        _preview.IsEnabled = !busy;
        _stopPreview.IsEnabled = !busy;
        _text.IsEnabled = !busy;
        _load.IsEnabled = !busy;
        _useReader.IsEnabled = !busy;
        _read.IsEnabled = !busy;
        _engineFilter.IsEnabled = !busy;
        _voice.IsEnabled = !busy;
        _format.IsEnabled = !busy;
        _bitrate.IsEnabled = !busy;
        _splitChapters.IsEnabled = !busy;
        _progress.IsVisible = busy;
    }

    internal void SetBusyForTest(bool busy) => SetBusy(busy);
    internal FfmpegTools? DetectedFfmpegForTest => _ffmpeg;

    internal static int ResolveFallbackSampleRate(VoiceEntry? targetEntry) =>
        ExportViewModel.ResolveFallbackSampleRate(targetEntry, voice: null);

    internal static int ResolveFallbackSampleRate(VoiceEntry? targetEntry, string? voice) =>
        ExportViewModel.ResolveFallbackSampleRate(targetEntry, voice);
}
