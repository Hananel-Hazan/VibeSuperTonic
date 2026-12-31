using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Export;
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
