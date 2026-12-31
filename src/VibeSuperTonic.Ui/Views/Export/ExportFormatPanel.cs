using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui.Views.Export;

/// <summary>
/// Responsive voice/engine/format/bitrate selection controls for <see cref="ExportTab"/>.
/// </summary>
internal sealed class ExportFormatPanel : UserControl
{
    public ExportFormatPanel(
        ComboBox engineFilter,
        ComboBox voice,
        ComboBox format,
        TextBlock bitrateLabel,
        ComboBox bitrate,
        TextBlock formatNote,
        CheckBox splitChapters)
    {
        AutomationProperties.SetName(engineFilter, "Filter voices by engine");
        AutomationProperties.SetName(voice, "Voice");
        AutomationProperties.SetName(format, "Output format");
        AutomationProperties.SetName(bitrate, "Bitrate");
        AutomationProperties.SetName(splitChapters, "Split chapters into numbered files");

        var voiceRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                WrapItem(Controls.Ui.Label("Engine")),
                WrapItem(engineFilter),
                WrapItem(Controls.Ui.Label("Voice")),
                WrapItem(voice),
            },
        };

        var formatRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                WrapItem(Controls.Ui.Label("Format")),
                WrapItem(format),
                WrapItem(bitrateLabel),
                WrapItem(bitrate),
            },
        };

        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                voiceRow,
                formatRow,
                formatNote,
                splitChapters,
            },
        };
    }

    public static void ConfigureTemplates(
        ComboBox voice,
        ComboBox format,
        Func<string?, string> formatVoiceLabel,
        Func<ExportFormat, string> formatSuffix)
    {
        voice.ItemTemplate = new FuncDataTemplate<string>((id, _) => new TextBlock
        {
            Text = formatVoiceLabel(id),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        format.ItemTemplate = new FuncDataTemplate<ExportFormat>((f, _) => new TextBlock
        {
            Text = ExportFormats.DisplayName(f) + formatSuffix(f),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
    }

    private static Control WrapItem(Control c)
    {
        c.Margin = new Thickness(0, 2, 8, 2);
        return c;
    }

    public static WrapPanel WrapRow(params Control[] controls)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in controls)
        {
            c.Margin = new Thickness(0, 2, 8, 2);
            wrap.Children.Add(c);
        }
        return wrap;
    }

    public static void SetTabAutomationNames(
        TextBox text,
        TextBlock status,
        Button export,
        Button cancel,
        Button preview,
        Button stopPreview,
        Button load,
        Button useReader,
        Button read,
        ProgressBar? progress = null,
        TextBlock? bitrateLabel = null,
        TextBlock? formatNote = null)
    {
        AutomationProperties.SetName(text, "Text to export");
        AutomationProperties.SetName(status, "Export status");
        AutomationProperties.SetName(export, "Export audio");
        AutomationProperties.SetName(cancel, "Cancel export");
        AutomationProperties.SetName(preview, "Preview audio");
        AutomationProperties.SetName(stopPreview, "Stop preview");
        AutomationProperties.SetName(load, "Load text file");
        AutomationProperties.SetName(useReader, "Use the last text read");
        AutomationProperties.SetName(read, "Read text aloud");
        if (progress is not null) AutomationProperties.SetName(progress, "Export progress");
        if (bitrateLabel is not null) AutomationProperties.SetName(bitrateLabel, "Bitrate label");
        if (formatNote is not null) AutomationProperties.SetName(formatNote, "Format availability note");
    }

    public static Control BuildTabContent(
        Button load,
        Button useReader,
        Button read,
        TextBox text,
        ExportFormatPanel formatPanel,
        Button export,
        Button cancel,
        Button preview,
        Button stopPreview,
        ProgressBar progress,
        TextBlock status) => new ScrollViewer
    {
        Content = Controls.Ui.Page(
            WrapRow(load, useReader, read),
            text,
            formatPanel,
            WrapRow(export, cancel, preview, stopPreview),
            progress,
            status,
            Controls.Ui.Label("Speed, volume and pronunciations come from the Tune and Pronunciations tabs, as they do when reading.")),
    };

    public static async Task<(string? Text, string? StatusMessage)> ReadTextFileBoundedAsync(
        IStorageFile file,
        long maxBytes,
        Func<bool> isStillCurrent)
    {
        if (file.TryGetLocalPath() is { } localPath
            && await SnapDocumentGrant.EnsureAccessibleAsync(localPath, write: false) is { } grantError)
        {
            return (null, $"Could not read {file.Name}: {grantError}");
        }
        if (!isStillCurrent()) return (null, null);

        await using var stream = await file.OpenReadAsync();
        if (!isStillCurrent()) return (null, null);
        if (stream.CanSeek && stream.Length > maxBytes)
            return (null, $"{file.Name} is larger than {maxBytes / (1024 * 1024)} MB; split it first.");

        using var bounded = new BoundedReadStream(stream, maxBytes);
        using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var chunk = new char[65536];
        var sb = new StringBuilder();
        while (true)
        {
            int n = await reader.ReadAsync(chunk, 0, chunk.Length);
            if (!isStillCurrent()) return (null, null);
            if (bounded.Exceeded)
                return (null, $"{file.Name} is larger than {maxBytes / (1024 * 1024)} MB; split it first.");
            if (n == 0) break;
            sb.Append(chunk, 0, n);
        }

        string text = sb.ToString();
        return (text, $"Loaded {file.Name} ({text.Length:N0} characters).");
    }

    public static string TruncatePreviewText(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        int cut = maxChars;
        if (char.IsLowSurrogate(text[cut]) && char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut];
    }

    public static VoiceEntry? ResolveTargetVoiceEntry(IReadOnlyList<VoiceEntry> voices, string? voice) =>
        voice is not null
            ? voices.FirstOrDefault(v => string.Equals(v.Id, voice, StringComparison.OrdinalIgnoreCase))
              ?? voices.FirstOrDefault(v => string.Equals(
                  VoiceId.Parse(v.Id).WithSpeaker(null).ToString(),
                  VoiceId.Parse(voice).WithSpeaker(null).ToString(),
                  StringComparison.OrdinalIgnoreCase))
            : voices.FirstOrDefault(v => v.IsDefault);

    public static string FormatOutcomeStatus(
        ExportOutcome outcome,
        IReadOnlyList<string> writtenPaths,
        string path,
        ExportBusyGate busy) => outcome.Status switch
    {
        ExportStatus.Done when writtenPaths.Count > 1 => $"Saved {writtenPaths.Count} chapters ({writtenPaths[0]} … {writtenPaths[^1]})",
        ExportStatus.Done => $"Saved {path}",
        ExportStatus.Cancelled => writtenPaths.Count > 0
            ? $"Cancelled after {writtenPaths.Count} chapter(s)."
            : "Cancelled. No file was written.",
        _ => busy.FromRefusal(outcome.Message) ?? $"Export failed: {outcome.Message}",
    };
}

internal sealed class BoundedReadStream(Stream inner, long maxBytes) : Stream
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
