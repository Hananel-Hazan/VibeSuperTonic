using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using VibeSuperTonic.Core.Ipc;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class RenderBinaryRoundtripTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(), $"vst-bin-{Guid.NewGuid():N}");

    public RenderBinaryRoundtripTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task Sync_and_async_frames_roundtrip_header_pcm16_marks_and_final_with_exact_parity()
    {
        // Include boundary/signed values and >64 KiB payload to cover both rented and direct write paths.
        short[] samples = new short[40_000];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (i % 7) switch
            {
                0 => short.MinValue,
                1 => short.MaxValue,
                2 => -1,
                3 => 0,
                4 => 0x0A7D,
                _ => unchecked((short)(i * 137 - 16_000)),
            };
        }

        var midMarks = new[]
        {
            new RenderMark("word-1", 0),
            new RenderMark("word-2", 12_345),
        };
        var trailingMarks = new[]
        {
            new RenderMark("end", samples.Length),
        };

        // 1. Synchronous write + reusable-buffer ReadFrame
        using var syncStream = new MemoryStream();
        RenderBinaryProtocol.WriteJsonFrame(
            syncStream,
            RenderFrameKind.HeaderJson,
            RenderBinaryProtocol.BuildHeaderSuccess(sampleRate: 24000, channels: 1));
        RenderBinaryProtocol.WriteJsonFrame(
            syncStream,
            RenderFrameKind.MarkJson,
            RenderBinaryProtocol.BuildMark(24000, midMarks, channels: 1));
        RenderBinaryProtocol.WritePcm16(syncStream, samples);
        RenderBinaryProtocol.WriteJsonFrame(
            syncStream,
            RenderFrameKind.FinalJson,
            RenderBinaryProtocol.BuildFinalSuccess(24000, channels: 1, trailingMarks));

        syncStream.Position = 0;
        byte[] reusable = new byte[16]; // Intentionally small to exercise buffer growth.

        Assert.True(RenderBinaryProtocol.ReadFrame(syncStream, ref reusable, out var k1, out int l1));
        Assert.Equal(RenderFrameKind.HeaderJson, k1);
        Assert.True(RenderBinaryProtocol.TryParseHeader(reusable.AsSpan(0, l1), out int rate, out int ch, out string? err));
        Assert.Equal(24000, rate);
        Assert.Equal(1, ch);
        Assert.Null(err);

        Assert.True(RenderBinaryProtocol.ReadFrame(syncStream, ref reusable, out var k2, out int l2));
        Assert.Equal(RenderFrameKind.MarkJson, k2);
        var parsedMarks = RenderBinaryProtocol.TryParseMarks(reusable.AsSpan(0, l2));
        Assert.NotNull(parsedMarks);
        Assert.Equal(midMarks, parsedMarks!);

        Assert.True(RenderBinaryProtocol.ReadFrame(syncStream, ref reusable, out var k3, out int l3));
        Assert.Equal(RenderFrameKind.Pcm16, k3);
        Assert.Equal(samples.Length * sizeof(short), l3);
        Assert.True(MemoryMarshal.AsBytes(samples.AsSpan()).SequenceEqual(reusable.AsSpan(0, l3)));

        Assert.True(RenderBinaryProtocol.ReadFrame(syncStream, ref reusable, out var k4, out int l4));
        Assert.Equal(RenderFrameKind.FinalJson, k4);
        Assert.True(RenderBinaryProtocol.TryParseFinal(
            reusable.AsSpan(0, l4), out bool ok, out string? finalErr, out var finalMarks));
        Assert.True(ok);
        Assert.Null(finalErr);
        Assert.Equal(trailingMarks, finalMarks!);

        Assert.False(RenderBinaryProtocol.ReadFrame(syncStream, ref reusable, out _, out _));

        // 2. Async write + ReadFrameAsync
        using var asyncStream = new MemoryStream();
        await RenderBinaryProtocol.WriteJsonFrameAsync(
            asyncStream,
            RenderFrameKind.HeaderJson,
            RenderBinaryProtocol.BuildHeaderSuccess(44100, 2));
        await RenderBinaryProtocol.WriteJsonFrameAsync(
            asyncStream,
            RenderFrameKind.MarkJson,
            RenderBinaryProtocol.BuildMark(44100, new RenderMark("solo", 10), 2));
        await RenderBinaryProtocol.WritePcm16Async(asyncStream, samples);
        await RenderBinaryProtocol.WriteJsonFrameAsync(
            asyncStream,
            RenderFrameKind.FinalJson,
            RenderBinaryProtocol.BuildFinalSuccess(44100, 2));

        asyncStream.Position = 0;

        var f1 = await RenderBinaryProtocol.ReadFrameAsync(asyncStream);
        Assert.NotNull(f1);
        Assert.Equal(RenderFrameKind.HeaderJson, f1!.Value.Kind);
        Assert.True(RenderBinaryProtocol.TryParseHeader(f1.Value.Payload, out rate, out ch, out err));
        Assert.Equal(44100, rate);
        Assert.Equal(2, ch);

        var f2 = await RenderBinaryProtocol.ReadFrameAsync(asyncStream);
        Assert.NotNull(f2);
        Assert.Equal(RenderFrameKind.MarkJson, f2!.Value.Kind);
        Assert.Equal([new RenderMark("solo", 10)], RenderBinaryProtocol.TryParseMarks(f2.Value.Payload)!);

        var f3 = await RenderBinaryProtocol.ReadFrameAsync(asyncStream);
        Assert.NotNull(f3);
        Assert.Equal(RenderFrameKind.Pcm16, f3!.Value.Kind);
        Assert.True(MemoryMarshal.AsBytes(samples.AsSpan()).SequenceEqual(f3.Value.Payload));

        var f4 = await RenderBinaryProtocol.ReadFrameAsync(asyncStream);
        Assert.NotNull(f4);
        Assert.Equal(RenderFrameKind.FinalJson, f4!.Value.Kind);
        Assert.True(RenderBinaryProtocol.TryParseFinal(f4.Value.Payload, out ok, out finalErr, out finalMarks));
        Assert.True(ok);
        Assert.Null(finalErr);
        Assert.Null(finalMarks);

        Assert.Null(await RenderBinaryProtocol.ReadFrameAsync(asyncStream));
    }

    [Fact]
    public void Header_and_final_error_responses_roundtrip_cleanly()
    {
        using var ms = new MemoryStream();
        RenderBinaryProtocol.WriteJsonFrame(
            ms, RenderFrameKind.HeaderJson, RenderBinaryProtocol.BuildHeaderError("no models installed"));
        RenderBinaryProtocol.WriteJsonFrame(
            ms, RenderFrameKind.FinalJson, RenderBinaryProtocol.BuildFinalError("synthesizer crashed", 22050, 1));

        ms.Position = 0;

        var header = RenderBinaryProtocol.ReadFrame(ms);
        Assert.NotNull(header);
        Assert.Equal(RenderFrameKind.HeaderJson, header!.Value.Kind);
        Assert.False(RenderBinaryProtocol.TryParseHeader(
            header.Value.Payload, out _, out _, out string? headerError));
        Assert.Equal("no models installed", headerError);

        var final = RenderBinaryProtocol.ReadFrame(ms);
        Assert.NotNull(final);
        Assert.Equal(RenderFrameKind.FinalJson, final!.Value.Kind);
        Assert.True(RenderBinaryProtocol.TryParseFinal(
            final.Value.Payload, out bool ok, out string? finalError, out _));
        Assert.False(ok);
        Assert.Equal("synthesizer crashed", finalError);
    }

    [Theory]
    [InlineData(0x00000000)]
    [InlineData(0x12345678)]
    [InlineData(0x31545356)] // Byte-swapped "VST1"
    public async Task Invalid_magic_fails_cleanly_in_header_parser_and_readers(int badMagic)
    {
        byte[] packet = new byte[RenderBinaryProtocol.FrameHeaderBytes + 4];
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), badMagic);
        packet[4] = (byte)RenderFrameKind.Pcm16;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(5, 4), 4);

        Assert.False(RenderBinaryProtocol.TryParseFrameHeader(
            packet.AsSpan(0, RenderBinaryProtocol.FrameHeaderBytes),
            out _,
            out _,
            out string? error));
        Assert.Contains("magic", error!, StringComparison.OrdinalIgnoreCase);

        byte[] buf = new byte[32];
        Assert.Throws<InvalidDataException>(() =>
            RenderBinaryProtocol.ReadFrame(new MemoryStream(packet), ref buf, out _, out _));
        Assert.Throws<InvalidDataException>(() =>
            RenderBinaryProtocol.ReadFrame(new MemoryStream(packet)));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await RenderBinaryProtocol.ReadFrameAsync(new MemoryStream(packet)));
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x05)]
    [InlineData(0xFF)]
    public void Unknown_frame_kind_fails_cleanly(byte badKind)
    {
        byte[] packet = new byte[RenderBinaryProtocol.FrameHeaderBytes];
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), RenderBinaryProtocol.BinaryAudioMagic);
        packet[4] = badKind;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(5, 4), 0);

        Assert.False(RenderBinaryProtocol.TryParseFrameHeader(packet, out _, out _, out string? error));
        Assert.Contains("kind", error!, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidDataException>(() => RenderBinaryProtocol.ReadFrame(new MemoryStream(packet)));
    }

    [Theory]
    [InlineData(RenderBinaryProtocol.MaxPayloadBytes + 1)]
    [InlineData(int.MaxValue)]
    [InlineData(-1)]
    public async Task Oversized_or_negative_payload_length_fails_cleanly(int badLength)
    {
        byte[] packet = new byte[RenderBinaryProtocol.FrameHeaderBytes];
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), RenderBinaryProtocol.BinaryAudioMagic);
        packet[4] = (byte)RenderFrameKind.Pcm16;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(5, 4), badLength);

        Assert.False(RenderBinaryProtocol.TryParseFrameHeader(packet, out _, out _, out string? error));
        Assert.Contains("length", error!, StringComparison.OrdinalIgnoreCase);

        byte[] buf = new byte[32];
        Assert.Throws<InvalidDataException>(() =>
            RenderBinaryProtocol.ReadFrame(new MemoryStream(packet), ref buf, out _, out _));
        Assert.Throws<InvalidDataException>(() =>
            RenderBinaryProtocol.ReadFrame(new MemoryStream(packet)));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await RenderBinaryProtocol.ReadFrameAsync(new MemoryStream(packet)));
    }

    [Fact]
    public async Task Truncated_header_and_truncated_payload_throw_EndOfStreamException()
    {
        // Truncated 5-byte header
        byte[] shortHeader = new byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(shortHeader.AsSpan(0, 4), RenderBinaryProtocol.BinaryAudioMagic);

        Assert.False(RenderBinaryProtocol.TryParseFrameHeader(shortHeader, out _, out _, out string? error));
        Assert.Contains("truncated", error!, StringComparison.OrdinalIgnoreCase);

        byte[] buf = new byte[32];
        Assert.Throws<EndOfStreamException>(() =>
            RenderBinaryProtocol.ReadFrame(new MemoryStream(shortHeader), ref buf, out _, out _));
        Assert.Throws<EndOfStreamException>(() =>
            RenderBinaryProtocol.ReadFrame(new MemoryStream(shortHeader)));
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
            await RenderBinaryProtocol.ReadFrameAsync(new MemoryStream(shortHeader)));

        // Valid header claiming 16 bytes, but only 6 bytes present in stream
        byte[] truncatedPayload = new byte[RenderBinaryProtocol.FrameHeaderBytes + 6];
        RenderBinaryProtocol.WriteHeaderBytes(truncatedPayload, RenderFrameKind.Pcm16, 16);

        Assert.Throws<EndOfStreamException>(() =>
            RenderBinaryProtocol.ReadFrame(new MemoryStream(truncatedPayload), ref buf, out _, out _));
        Assert.Throws<EndOfStreamException>(() =>
            RenderBinaryProtocol.ReadFrame(new MemoryStream(truncatedPayload)));
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
            await RenderBinaryProtocol.ReadFrameAsync(new MemoryStream(truncatedPayload)));
    }

    [Fact]
    public void Malformed_json_payloads_fail_without_throwing()
    {
        Assert.Null(RenderBinaryProtocol.TryParseJsonPayload(ReadOnlySpan<byte>.Empty));
        Assert.Null(RenderBinaryProtocol.TryParseJsonPayload("not json"u8));
        Assert.False(RenderBinaryProtocol.TryParseHeader("{bad"u8, out _, out _, out string? err));
        Assert.NotNull(err);
        Assert.False(RenderBinaryProtocol.TryParseHeader("{\"ok\":true}"u8, out _, out _, out err));
        Assert.Contains("no audio", err!, StringComparison.OrdinalIgnoreCase);
        Assert.Null(RenderBinaryProtocol.TryParseMarks("{bad"u8));
        Assert.False(RenderBinaryProtocol.TryParseFinal("{bad"u8, out bool ok, out _, out _));
        Assert.False(ok);
    }

    [Fact]
    public void WriteFrame_rejects_oversized_payload_before_writing()
    {
        byte[] header = new byte[RenderBinaryProtocol.FrameHeaderBytes];
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RenderBinaryProtocol.WriteHeaderBytes(
                header, RenderFrameKind.Pcm16, RenderBinaryProtocol.MaxPayloadBytes + 1));
    }

    [Fact]
    public void UdsDaemonClient_Connect_and_ConnectOrStart_handle_missing_socket_and_hints_without_host_dirs()
    {
        string missingSocket = Path.Combine(_tempDir, "missing.sock");
        string missingDaemon = Path.Combine(_tempDir, "missing-daemon");

        Assert.Null(UdsDaemonClient.Connect(missingSocket));

        var noAuto = UdsDaemonClient.ConnectOrStart(
            missingSocket,
            autoStart: false,
            out string? noAutoError,
            out string? noAutoHint,
            daemonBinaryPath: missingDaemon,
            baseDirectory: _tempDir);
        Assert.Null(noAuto);
        Assert.Contains("no daemon listening", noAutoError!, StringComparison.Ordinal);
        Assert.Null(noAutoHint);

        var autoMissing = UdsDaemonClient.ConnectOrStart(
            missingSocket,
            autoStart: true,
            out string? autoError,
            out string? autoHint,
            daemonBinaryPath: missingDaemon,
            baseDirectory: _tempDir);
        Assert.Null(autoMissing);
        Assert.Contains("could not start one", autoError!, StringComparison.Ordinal);
        Assert.Contains(missingDaemon, autoError!, StringComparison.Ordinal);
        Assert.Null(autoHint);

        // AppImage sidecar + AppImageStartHint tested strictly inside _tempDir.
        Assert.Null(UdsDaemonClient.ReadAppImageSidecar(_tempDir));
        string fakeAppImage = Path.Combine(_tempDir, "VibeSuperTonic.AppImage");
        File.WriteAllText(UdsDaemonClient.SidecarPath(_tempDir), $"  {fakeAppImage}\n");
        Assert.Equal(fakeAppImage, UdsDaemonClient.ReadAppImageSidecar(_tempDir));

        string hint = UdsDaemonClient.AppImageStartHint(fakeAppImage);
        Assert.Contains(fakeAppImage, hint, StringComparison.Ordinal);
        if (File.Exists("/dev/fuse"))
            Assert.Contains("daemon", hint, StringComparison.Ordinal);
        else
            Assert.Contains("--appimage-extract-and-run", hint, StringComparison.Ordinal);
    }
}
