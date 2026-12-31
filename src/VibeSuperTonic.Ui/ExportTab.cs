using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Render text to an audio file instead of the speakers. The Linux counterpart of
/// the Windows launcher's Export tab: type or load text, pick a voice and a
/// format, watch it render, cancel if it was a mistake.
///
/// <para><b>It goes through the daemon, like everything here.</b> The tab sends
/// <c>render</c> — the verb <c>vst-ctl render</c> and the Speech Dispatcher module
/// use — so the voice, speed, pronunciations and volume are exactly what the
/// hotkey would speak with. Nothing is synthesised in this process.</para>
///
/// <para><b>Formats.</b> WAV is written here. MP3, AAC and FLAC are encoded by
/// the system's ffmpeg, found at runtime (see <see cref="ExportFormats"/> for why
/// nothing is bundled); a format the machine cannot encode is greyed out with
/// the reason beside it rather than failing after a long render. A snap or
/// Flatpak cannot see the host's ffmpeg and says so.</para>
///
/// <para><b>The file is whole or absent</b> — <see cref="ExportRunner"/> writes a
/// sibling temp file and renames it, so Cancel leaves nothing behind and an
/// existing file at the destination survives a failed export.</para>
///
/// <para>Preview speaks the first few sentences through the daemon's ordinary
/// <c>speak</c> verb, which is the same audio the file will contain.</para>
/// </summary>
public sealed class ExportTab : UserControl
{
    /// <summary>A text file larger than this is refused rather than read into a text box.</summary>
    private const long MaxTextFileBytes = 5 * 1024 * 1024;

    /// <summary>Preview is a taste, not the document.</summary>
    private const int PreviewChars = 400;

    private readonly DaemonClient _client;
    private readonly ReaderTab _reader;

    private readonly TextBox _text = new()
    {
        AcceptsReturn = true,
        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        MinHeight = 160,
        Watermark = "Type or paste text, or load a text file…",
    };
    private readonly ComboBox _engineFilter = new()
    {
        Width = 140,
        ItemsSource = new[] { "all engines" },
        SelectedIndex = 0,
    };
    private readonly ComboBox _voice = new() { Width = 320 };
    private readonly ComboBox _format = new() { Width = 280 };
    private readonly ComboBox _bitrate = new() { Width = 110 };
    private readonly TextBlock _bitrateLabel = Ui.Label("Bitrate");
    private readonly TextBlock _formatNote = Ui.Label("");
    private readonly TextBlock _status = Ui.Label("");
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, IsVisible = false };
    private readonly Button _export = new() { Content = "Export…" };
    private readonly Button _cancel = new() { Content = "Cancel", IsEnabled = false };
    private readonly Button _preview = new() { Content = "Preview" };
    private readonly Button _stopPreview = new() { Content = "Stop preview" };
    private readonly Button _load = new() { Content = "Load text file…" };
    private readonly Button _useReader = new() { Content = "Use the last text read" };
    private readonly Button _read = new() { Content = "Read" };
    private readonly CheckBox _splitChapters = new() { Content = "Split chapters (# headings / ---) into numbered files" };

    private const string DefaultVoiceLabel = "Default voice (from Tune)";
    private List<VoiceEntry> _voices = [];
    private FfmpegTools? _ffmpeg;
    private string? _bundled;          // the ffmpeg a snap or Flatpak carries; null outside one
    private Task<(string? Bundled, FfmpegTools? Tools)>? _ffmpegTask;

    /// <summary>The render in flight, so Cancel can wake its blocked read.</summary>
    private RenderSession? _session;
    private volatile bool _cancelRequested;

    /// <summary>Refuses export while reading aloud, and keeps saying so until the reading ends.</summary>
    private readonly ExportBusyGate _busy = new();

    private bool _exporting;
    private bool _updatingVoices;
    private bool _updatingFormats;
    private int _loadSeq;
    private int _refreshSeq;
    private int _statusSeq;
    internal Func<ExportFormat, Task<string?>>? PickExportPathAsync { get; set; }
    internal Func<(string? Bundled, FfmpegTools? Tools)>? DetectFfmpeg { get; set; }

    public ExportTab(DaemonClient client, ReaderTab reader)
    {
        _client = client;
        _reader = reader;

        _format.ItemsSource = Enum.GetValues<ExportFormat>().ToList();
        _format.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<ExportFormat>(
            (f, _) => new TextBlock { Text = ExportFormats.DisplayName(f) + Suffix(f) });
        _format.SelectedIndex = 0;
        _format.SelectionChanged += (_, _) => { if (!_updatingFormats) UpdateFormatNote(); };
        _bitrate.ItemsSource = ExportFormats.Bitrates.Select(b => $"{b} kbit/s").ToList();
        _bitrate.SelectedIndex = ExportFormats.Bitrates.ToList().IndexOf(ExportFormats.DefaultBitrateKbps);
        UpdateFormatNote();

        AutomationProperties.SetName(_text, "Text to export");
        AutomationProperties.SetName(_engineFilter, "Filter voices by engine");
        AutomationProperties.SetName(_voice, "Voice");

        _voice.ItemsSource = new[] { DefaultVoiceLabel };
        _voice.SelectedIndex = 0;
        _engineFilter.SelectionChanged += (_, _) => { if (!_updatingVoices) PopulateVoiceItems(); };
        _voice.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>(
            (id, _) => new TextBlock { Text = FormatVoiceLabel(id) });
        AutomationProperties.SetName(_format, "Output format");
        AutomationProperties.SetName(_bitrate, "Bitrate");
        AutomationProperties.SetName(_status, "Export status");
        AutomationProperties.SetName(_export, "Export audio");
        AutomationProperties.SetName(_cancel, "Cancel export");
        AutomationProperties.SetName(_preview, "Preview audio");
        AutomationProperties.SetName(_stopPreview, "Stop preview");
        AutomationProperties.SetName(_load, "Load text file");
        AutomationProperties.SetName(_useReader, "Use the last text read");
        AutomationProperties.SetName(_read, "Read text aloud");
        AutomationProperties.SetName(_splitChapters, "Split chapters into numbered files");

        _load.Click += async (_, _) => await LoadFileAsync();

        _useReader.Click += (_, _) =>
        {
            if (_exporting) return;
            if (_reader.Document.Length > 0) _text.Text = _reader.Document;
            else
            {
                _statusSeq++;
                _status.Text = "Nothing has been read in this window yet.";
            }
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

        Content = new ScrollViewer
        {
            Content = Ui.Page(
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _load, _useReader, _read } },
                _text,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { Ui.Label("Engine"), _engineFilter, Ui.Label("Voice"), _voice },
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { Ui.Label("Format"), _format, _bitrateLabel, _bitrate },
                },
                _formatNote,
                _splitChapters,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { _export, _cancel, _preview, _stopPreview },
                },
                _progress,
                _status,
                Ui.Label("Speed, volume and pronunciations come from the Tune and Pronunciations tabs, as they do when reading.")),
        };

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

    // -------------------------------------------------------------- the machine

    private string Suffix(ExportFormat f) =>
        FfmpegTools.Unavailable(f, _ffmpeg, _bundled) is null ? "" : "  — unavailable";

    /// <summary>Re-ask what this machine can do. On every show, so installing ffmpeg needs no restart.</summary>
    private async Task RefreshAsync()
    {
        int seq = ++_refreshSeq;
        // Run voice discovery and ffmpeg detection independently so slow/offline
        // daemon IPC never delays format availability, and slow ffmpeg detection
        // never leaves the voice list empty.
        await Task.WhenAll(RefreshVoicesAsync(seq), RefreshFfmpegAsync(seq));
    }

    private async Task RefreshVoicesAsync(int seq)
    {
        var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Voices });
        if (seq != _refreshSeq || _exporting) return;

        _voices = reply?.Voices?.Installed.ToList() ?? [];
        var engines = _voices
            .Select(v => v.Engine)
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(EngineOrder)
            .ThenBy(e => e, StringComparer.OrdinalIgnoreCase)
            .ToList();
        engines.Insert(0, "all engines");

        _updatingVoices = true;
        try
        {
            string? prevFilter = _engineFilter.SelectedItem as string;
            _engineFilter.ItemsSource = engines;
            _engineFilter.SelectedItem = prevFilter is not null && engines.Contains(prevFilter) ? prevFilter : engines[0];
        }
        finally
        {
            _updatingVoices = false;
        }

        PopulateVoiceItems();
    }

    private async Task RefreshFfmpegAsync(int seq)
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

        // Always keep a found ffmpeg even if the user switched tabs mid-probe.
        if (ffmpeg is not null || seq == _refreshSeq)
        {
            _bundled = bundled;
            _ffmpeg = ffmpeg;
        }

        if (_exporting) return;

        RebuildFormatItems();
    }

    private void RebuildFormatItems()
    {
        // Rebuild the items so the "unavailable" suffixes re-render.
        int keep = Math.Max(0, _format.SelectedIndex);
        _updatingFormats = true;
        try
        {
            _format.ItemsSource = null;
            _format.ItemsSource = Enum.GetValues<ExportFormat>().ToList();
            _format.SelectedIndex = keep;
        }
        finally
        {
            _updatingFormats = false;
        }
        UpdateFormatNote();
    }

    private static int EngineOrder(string engineKey)
    {
        for (int i = 0; i < EngineCapabilities.All.Count; i++)
            if (string.Equals(EngineCapabilities.All[i].Key, engineKey, StringComparison.OrdinalIgnoreCase))
                return i;
        return EngineCapabilities.All.Count;
    }

    private void PopulateVoiceItems()
    {
        string filter = _engineFilter.SelectedItem as string ?? "all engines";
        var orderedIds = _voices
            .Where(v => filter == "all engines"
                        || string.Equals(v.Engine, filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(v => EngineOrder(v.Engine))
            .ThenBy(v => v.Id, StringComparer.OrdinalIgnoreCase)
            .Select(v => v.Id)
            .ToList();

        string? chosen = _voice.SelectedItem as string;
        var items = new[] { DefaultVoiceLabel }.Concat(orderedIds).ToList();
        _voice.ItemsSource = items;
        _voice.SelectedItem = chosen is not null && items.Contains(chosen)
            ? chosen
            : DefaultVoiceLabel;
    }

    private string FormatVoiceLabel(string? id)
    {
        if (string.IsNullOrEmpty(id) || id == DefaultVoiceLabel)
            return DefaultVoiceLabel;
        var entry = _voices.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return id;
        string eng = EngineCapabilities.ForOrNull(entry.Engine)?.DisplayName ?? entry.Engine ?? "unknown";
        string rate = entry.SampleRate is > 0 ? $" ({entry.SampleRate.Value / 1000} kHz)" : "";
        return $"[{eng}] {entry.Id}{rate}";
    }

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
        _formatNote.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
    }

    private string? ChosenVoice =>
        _voice.SelectedItem is string s && s != DefaultVoiceLabel ? s : null;

    // ----------------------------------------------------------------- loading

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
            if (file.TryGetLocalPath() is { } localPath
                && await SnapDocumentGrant.EnsureAccessibleAsync(localPath, write: false) is { } grantError)
            {
                if (seq == _loadSeq && statusSeq == _statusSeq && !_exporting)
                {
                    _statusSeq++;
                    _status.Text = $"Could not read {file.Name}: {grantError}";
                }
                return;
            }
            if (seq != _loadSeq || _exporting) return;
            await using var stream = await file.OpenReadAsync();
            if (seq != _loadSeq || _exporting) return;
            if (stream.CanSeek && stream.Length > MaxTextFileBytes)
            {
                if (statusSeq == _statusSeq)
                {
                    _statusSeq++;
                    _status.Text = $"{file.Name} is larger than {MaxTextFileBytes / (1024 * 1024)} MB; split it first.";
                }
                return;
            }
            using var bounded = new BoundedReadStream(stream, MaxTextFileBytes);
            using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            var chunk = new char[65536];
            var sb = new StringBuilder();
            while (true)
            {
                int n = await reader.ReadAsync(chunk, 0, chunk.Length);
                if (seq != _loadSeq || _exporting) return;
                if (bounded.Exceeded)
                {
                    if (statusSeq == _statusSeq)
                    {
                        _statusSeq++;
                        _status.Text = $"{file.Name} is larger than {MaxTextFileBytes / (1024 * 1024)} MB; split it first.";
                    }
                    return;
                }
                if (n == 0) break;
                sb.Append(chunk, 0, n);
            }
            _text.Text = sb.ToString();
            _statusSeq++;
            _status.Text = $"Loaded {file.Name} ({sb.Length:N0} characters).";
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

    private sealed class BoundedReadStream(Stream inner, long maxBytes) : Stream
    {
        public long BytesRead { get; private set; }
        public bool Exceeded { get; private set; }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (Exceeded || buffer.IsEmpty) return 0;
            int toRead = (int)Math.Min(buffer.Length, maxBytes - BytesRead + 1);
            int n = inner.Read(buffer[..toRead]);
            return Track(n);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Exceeded || buffer.IsEmpty) return 0;
            int toRead = (int)Math.Min(buffer.Length, maxBytes - BytesRead + 1);
            int n = await inner.ReadAsync(buffer[..toRead], cancellationToken);
            return Track(n);
        }

        public override int ReadByte()
        {
            if (Exceeded) return -1;
            int b = inner.ReadByte();
            if (b < 0) return -1;
            BytesRead++;
            if (BytesRead > maxBytes)
            {
                Exceeded = true;
                return -1;
            }
            return b;
        }

        private int Track(int n)
        {
            if (n <= 0) return n;
            BytesRead += n;
            if (BytesRead > maxBytes)
            {
                Exceeded = true;
                return 0;
            }
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---------------------------------------------------------------- preview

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
        if (text.Length > PreviewChars)
        {
            int cut = PreviewChars;
            if (char.IsLowSurrogate(text[cut]) && char.IsHighSurrogate(text[cut - 1]))
                cut--;
            text = text[..cut];
        }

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

    // ----------------------------------------------------------------- export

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

            // Before the save dialog, so nobody picks a file name for an export
            // that is then refused or fails because the daemon is offline.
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

            // The extension decides what the player sees; keep it honest if the user
            // typed a different one. Not in a Flatpak's document portal, which grants
            // exactly the name chosen: a renamed target there is not writable at all.
            string ext = ExportFormats.Extension(format);
            if (!string.Equals(Path.GetExtension(path), ext, StringComparison.OrdinalIgnoreCase)
                && !ExportRunner.InDocumentPortal(path))
                path += ext;

            // The snap's tray-opened window gets a grant the snap cannot see.
            if (await SnapDocumentGrant.EnsureAccessibleAsync(path, write: true) is { } unusable)
            {
                _statusSeq++;
                _status.Text = $"Export failed: {unusable}";
                return;
            }

            // Split long text (>2 MB) automatically or whenever the chapter toggle is checked,
            // except in Document Portal paths where only the single chosen filename is writable.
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
            var targetEntry = voice is not null
                ? _voices.FirstOrDefault(v => string.Equals(v.Id, voice, StringComparison.OrdinalIgnoreCase))
                  ?? _voices.FirstOrDefault(v => string.Equals(
                      VoiceId.Parse(v.Id).WithSpeaker(null).ToString(),
                      VoiceId.Parse(voice).WithSpeaker(null).ToString(),
                      StringComparison.OrdinalIgnoreCase))
                : _voices.FirstOrDefault(v => v.IsDefault);
            int fallbackRate = ResolveFallbackSampleRate(targetEntry, voice);

            ExportOutcome outcome = new(ExportStatus.Done, "");
            var writtenPaths = new List<string>(chapters.Count);

            for (int ci = 0; ci < chapters.Count; ci++)
            {
                if (_cancelRequested)
                {
                    outcome = new ExportOutcome(ExportStatus.Cancelled, "cancelled");
                    break;
                }

                var chapter = chapters[ci];
                string chapterPath = ChapterSplitter.BuildChapterPath(path, chapter.Index, chapters.Count);
                string chapterPrefix = chapters.Count > 1
                    ? $"Rendering chapter {chapter.Index}/{chapters.Count}… "
                    : "Rendering… ";
                _status.Text = chapterPrefix.TrimEnd();

                var session = _client.OpenRender(new Request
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
                    finally
                    {
                        session.Dispose();
                    }
                });

                if (outcome.Status != ExportStatus.Done) break;
                writtenPaths.Add(chapterPath);
            }

            _statusSeq++;
            _status.Text = outcome.Status switch
            {
                ExportStatus.Done when writtenPaths.Count > 1 => $"Saved {writtenPaths.Count} chapters ({writtenPaths[0]} … {writtenPaths[^1]})",
                ExportStatus.Done => $"Saved {path}",
                ExportStatus.Cancelled => writtenPaths.Count > 0
                    ? $"Cancelled after {writtenPaths.Count} chapter(s)."
                    : "Cancelled. No file was written.",
                // A reading that started after the check: same message, same wait.
                _ => _busy.FromRefusal(outcome.Message) ?? $"Export failed: {outcome.Message}",
            };
        }
        catch (Exception ex)
        {
            _statusSeq++;
            _status.Text = $"Export failed: {ex.Message}";
        }
        finally
        {
            if (busySet)
            {
                _session = null;
                SetBusy(false);
            }
            else
            {
                _export.IsEnabled = true;
            }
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

    internal static int ResolveFallbackSampleRate(VoiceEntry? targetEntry) =>
        ResolveFallbackSampleRate(targetEntry, voice: null);

    internal static int ResolveFallbackSampleRate(VoiceEntry? targetEntry, string? voice)
    {
        if (targetEntry?.SampleRate is { } rate and > 0)
            return rate;
        if (targetEntry is not null && EngineCapabilities.TryGet(targetEntry.Engine, out var entryDesc))
            return entryDesc.DefaultSampleRate;
        if (!string.IsNullOrWhiteSpace(voice)
            && VoiceId.TryParse(voice, out var parsed)
            && EngineCapabilities.ForOrNull(parsed.Engine) is { } voiceDesc)
            return voiceDesc.DefaultSampleRate;
        return TimeStretch.SupertonicSampleRate;
    }
}
