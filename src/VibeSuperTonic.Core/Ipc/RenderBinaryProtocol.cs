using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace VibeSuperTonic.Core.Ipc;

/// <summary>
/// Frame types for <see cref="Request.BinaryAudio"/> mode on
/// <see cref="RequestVerb.Render"/>.
/// </summary>
public enum RenderFrameKind : byte
{
    HeaderJson = 0x01,
    Pcm16 = 0x02,
    MarkJson = 0x03,
    FinalJson = 0x04,
}

/// <summary>
/// One decoded binary render frame.
/// </summary>
public readonly record struct RenderFrame(RenderFrameKind Kind, byte[] Payload);

/// <summary>
/// NativeAOT-clean binary framing for <see cref="RequestVerb.Render"/> when
/// <see cref="Request.BinaryAudio"/> is true.
///
/// <para>Wire format: every packet has a 9-byte fixed header followed by
/// <c>payloadLength</c> bytes:</para>
/// <code>
/// [4B LE magic = 0x56535431 ("VST1")][1B FrameKind][4B LE payloadLength][payload bytes]
/// </code>
/// </summary>
public static class RenderBinaryProtocol
{
    /// <summary>"VST1" in little-endian (<c>0x56535431</c>).</summary>
    public const int BinaryAudioMagic = 0x56535431;

    /// <summary>Fixed packet header size in bytes.</summary>
    public const int FrameHeaderBytes = 9;

    /// <summary>
    /// Hard cap on a single frame payload (16 MiB) to protect against
    /// corrupted or hostile length headers.
    /// </summary>
    public const int MaxPayloadBytes = 16 * 1024 * 1024;

    private const int SingleWriteRentThresholdBytes = 65_536;

    // --------------------------------------------------------- JSON builders

    public static Response BuildHeaderSuccess(int sampleRate, int channels = 1) =>
        new() { Ok = true, Audio = new AudioChunk(sampleRate, channels, null, Final: false) };

    public static Response BuildHeaderError(string error) =>
        Response.Fail(error);

    public static Response BuildMark(int sampleRate, RenderMark mark, int channels = 1) =>
        BuildMark(sampleRate, [mark], channels);

    public static Response BuildMark(int sampleRate, IReadOnlyList<RenderMark> marks, int channels = 1) =>
        new() { Ok = true, Audio = new AudioChunk(sampleRate, channels, null, Final: false, Marks: marks) };

    public static Response BuildFinalSuccess(
        int sampleRate, int channels = 1, IReadOnlyList<RenderMark>? trailingMarks = null) =>
        new() { Ok = true, Audio = new AudioChunk(sampleRate, channels, null, Final: true, Marks: trailingMarks) };

    public static Response BuildFinalError(string error, int sampleRate = 0, int channels = 1) =>
        new() { Ok = false, Error = error, Audio = new AudioChunk(sampleRate, channels, null, Final: true) };

    // --------------------------------------------------------- JSON parsers

    public static Response? TryParseJsonPayload(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.IsEmpty) return null;
        try
        {
            return JsonSerializer.Deserialize(utf8Json, ProtocolJson.Default.Response);
        }
        catch (JsonException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (ArgumentException) { return null; }
    }

    public static bool TryParseHeader(
        ReadOnlySpan<byte> utf8Json,
        out int sampleRate,
        out int channels,
        out string? error)
    {
        sampleRate = 0;
        channels = 0;
        var reply = TryParseJsonPayload(utf8Json);
        if (reply is null)
        {
            error = "unparseable binary render header";
            return false;
        }

        if (!reply.Ok)
        {
            error = reply.Error ?? "render failed";
            return false;
        }

        if (reply.Audio is not { } audio)
        {
            error = "binary render header carried no audio field";
            return false;
        }

        sampleRate = audio.SampleRate;
        channels = audio.Channels;
        error = null;
        return true;
    }

    public static IReadOnlyList<RenderMark>? TryParseMarks(ReadOnlySpan<byte> utf8Json)
    {
        var reply = TryParseJsonPayload(utf8Json);
        return reply?.Ok == true ? reply.Audio?.Marks : null;
    }

    public static bool TryParseFinal(
        ReadOnlySpan<byte> utf8Json,
        out bool ok,
        out string? error,
        out IReadOnlyList<RenderMark>? marks)
    {
        var reply = TryParseJsonPayload(utf8Json);
        if (reply is null)
        {
            ok = false;
            error = "unparseable binary render final frame";
            marks = null;
            return false;
        }

        ok = reply.Ok;
        error = reply.Error;
        marks = reply.Audio?.Marks;
        return true;
    }

    // --------------------------------------------------------- frame header

    public static void WriteHeaderBytes(Span<byte> destination, RenderFrameKind kind, int payloadLength)
    {
        if (destination.Length < FrameHeaderBytes)
            throw new ArgumentException($"Destination must be at least {FrameHeaderBytes} bytes.", nameof(destination));
        if ((uint)payloadLength > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(payloadLength));

        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(0, 4), BinaryAudioMagic);
        destination[4] = (byte)kind;
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(5, 4), payloadLength);
    }

    public static bool TryParseFrameHeader(
        ReadOnlySpan<byte> header,
        out RenderFrameKind kind,
        out int payloadLength,
        out string? error)
    {
        kind = default;
        payloadLength = 0;

        if (header.Length < FrameHeaderBytes)
        {
            error = $"truncated binary frame header ({header.Length}/{FrameHeaderBytes} bytes)";
            return false;
        }

        int magic = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(0, 4));
        if (magic != BinaryAudioMagic)
        {
            error = $"invalid binary frame magic 0x{magic:X8}";
            return false;
        }

        byte rawKind = header[4];
        if (rawKind is < (byte)RenderFrameKind.HeaderJson or > (byte)RenderFrameKind.FinalJson)
        {
            error = $"unknown binary frame kind 0x{rawKind:X2}";
            return false;
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(5, 4));
        if (length < 0 || length > MaxPayloadBytes)
        {
            error = $"invalid binary frame payload length {length}";
            return false;
        }

        kind = (RenderFrameKind)rawKind;
        payloadLength = length;
        error = null;
        return true;
    }

    // --------------------------------------------------------- writers

    public static void WriteFrame(Stream stream, RenderFrameKind kind, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (payload.Length > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(payload));

        if (payload.Length <= SingleWriteRentThresholdBytes)
        {
            int total = FrameHeaderBytes + payload.Length;
            byte[] rented = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                WriteHeaderBytes(rented.AsSpan(0, FrameHeaderBytes), kind, payload.Length);
                if (!payload.IsEmpty)
                    payload.CopyTo(rented.AsSpan(FrameHeaderBytes, payload.Length));
                stream.Write(rented, 0, total);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            return;
        }

        Span<byte> header = stackalloc byte[FrameHeaderBytes];
        WriteHeaderBytes(header, kind, payload.Length);
        stream.Write(header);
        if (!payload.IsEmpty)
            stream.Write(payload);
    }

    public static async ValueTask WriteFrameAsync(
        Stream stream,
        RenderFrameKind kind,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (payload.Length > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(payload));

        if (payload.Length <= SingleWriteRentThresholdBytes)
        {
            int total = FrameHeaderBytes + payload.Length;
            byte[] rented = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                WriteHeaderBytes(rented.AsSpan(0, FrameHeaderBytes), kind, payload.Length);
                if (!payload.IsEmpty)
                    payload.Span.CopyTo(rented.AsSpan(FrameHeaderBytes, payload.Length));
                await stream.WriteAsync(rented.AsMemory(0, total), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            return;
        }

        byte[] header = ArrayPool<byte>.Shared.Rent(FrameHeaderBytes);
        try
        {
            WriteHeaderBytes(header.AsSpan(0, FrameHeaderBytes), kind, payload.Length);
            await stream.WriteAsync(header.AsMemory(0, FrameHeaderBytes), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }

        if (!payload.IsEmpty)
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
    }

    public static void WritePcm16(Stream stream, ReadOnlySpan<short> pcm)
    {
        ArgumentNullException.ThrowIfNull(stream);
        long byteCountLong = (long)pcm.Length * sizeof(short);
        if (byteCountLong > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(pcm));

        WriteFrame(stream, RenderFrameKind.Pcm16, MemoryMarshal.AsBytes(pcm));
    }

    public static async ValueTask WritePcm16Async(
        Stream stream,
        ReadOnlyMemory<short> pcm,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        long byteCountLong = (long)pcm.Length * sizeof(short);
        if (byteCountLong > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(pcm));

        int byteCount = (int)byteCountLong;
        int total = FrameHeaderBytes + byteCount;
        byte[] rented = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            WriteHeaderBytes(rented.AsSpan(0, FrameHeaderBytes), RenderFrameKind.Pcm16, byteCount);
            if (byteCount > 0)
                MemoryMarshal.AsBytes(pcm.Span).CopyTo(rented.AsSpan(FrameHeaderBytes, byteCount));
            await stream.WriteAsync(rented.AsMemory(0, total), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static void WriteJsonFrame(Stream stream, RenderFrameKind kind, Response response)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(response);

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(response, ProtocolJson.Default.Response);
        WriteFrame(stream, kind, jsonBytes);
    }

    public static ValueTask WriteJsonFrameAsync(
        Stream stream,
        RenderFrameKind kind,
        Response response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(response);

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(response, ProtocolJson.Default.Response);
        return WriteFrameAsync(stream, kind, jsonBytes, cancellationToken);
    }

    // --------------------------------------------------------- readers

    /// <summary>
    /// Read one frame synchronously into a caller-owned reusable <paramref name="buffer"/>,
    /// growing it if needed. Returns <c>false</c> on clean EOF before the header.
    /// </summary>
    public static bool ReadFrame(
        Stream stream,
        ref byte[] buffer,
        out RenderFrameKind kind,
        out int payloadLength)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(buffer);

        Span<byte> header = stackalloc byte[FrameHeaderBytes];
        int headerRead = stream.ReadAtLeast(header, FrameHeaderBytes, throwOnEndOfStream: false);
        if (headerRead == 0)
        {
            kind = default;
            payloadLength = 0;
            return false;
        }

        if (headerRead < FrameHeaderBytes)
            throw new EndOfStreamException($"truncated binary render frame header ({headerRead}/{FrameHeaderBytes} bytes)");

        if (!TryParseFrameHeader(header, out kind, out payloadLength, out string? error))
            throw new InvalidDataException(error);

        if (payloadLength == 0)
            return true;

        if (buffer.Length < payloadLength)
            buffer = new byte[Math.Min(MaxPayloadBytes, Math.Max(payloadLength, buffer.Length * 2))];

        stream.ReadExactly(buffer.AsSpan(0, payloadLength));
        return true;
    }

    /// <summary>
    /// Read one frame synchronously, returning <c>null</c> on clean EOF before the header.
    /// </summary>
    public static RenderFrame? ReadFrame(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Span<byte> header = stackalloc byte[FrameHeaderBytes];
        int headerRead = stream.ReadAtLeast(header, FrameHeaderBytes, throwOnEndOfStream: false);
        if (headerRead == 0) return null;
        if (headerRead < FrameHeaderBytes)
            throw new EndOfStreamException($"truncated binary render frame header ({headerRead}/{FrameHeaderBytes} bytes)");

        if (!TryParseFrameHeader(header, out var kind, out int payloadLength, out string? error))
            throw new InvalidDataException(error);

        if (payloadLength == 0)
            return new RenderFrame(kind, Array.Empty<byte>());

        byte[] payload = new byte[payloadLength];
        stream.ReadExactly(payload);
        return new RenderFrame(kind, payload);
    }

    /// <summary>
    /// Read one frame asynchronously, returning <c>null</c> on clean EOF before the header.
    /// </summary>
    public static async ValueTask<RenderFrame?> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        byte[] header = ArrayPool<byte>.Shared.Rent(FrameHeaderBytes);
        RenderFrameKind kind;
        int payloadLength;
        try
        {
            int headerRead = await stream.ReadAtLeastAsync(
                header.AsMemory(0, FrameHeaderBytes),
                FrameHeaderBytes,
                throwOnEndOfStream: false,
                cancellationToken).ConfigureAwait(false);
            if (headerRead == 0) return null;
            if (headerRead < FrameHeaderBytes)
                throw new EndOfStreamException($"truncated binary render frame header ({headerRead}/{FrameHeaderBytes} bytes)");

            if (!TryParseFrameHeader(header.AsSpan(0, FrameHeaderBytes), out kind, out payloadLength, out string? error))
                throw new InvalidDataException(error);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }

        if (payloadLength == 0)
            return new RenderFrame(kind, Array.Empty<byte>());

        byte[] payload = new byte[payloadLength];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return new RenderFrame(kind, payload);
    }
}
