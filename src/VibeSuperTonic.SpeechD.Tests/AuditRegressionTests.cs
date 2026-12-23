using System.Buffers.Binary;
using System.Text;
using VibeSuperTonic.Core.SpeechD;
using Xunit;

namespace VibeSuperTonic.SpeechD.Tests;

public sealed class AuditRegressionTests
{
    [Fact]
    public void Speechd_WavHeader_accepts_odd_fmt_and_rejects_non_pcm_or_wrapped_chunk()
    {
        using (var ms = new MemoryStream())
        {
            ms.Write("RIFF"u8);
            WriteU32(ms, 0xFFFFFFFFu);
            ms.Write("WAVE"u8);
            ms.Write("fmt "u8);
            WriteU32(ms, 17);
            WriteU16(ms, 1);
            WriteU16(ms, 1);
            WriteU32(ms, 16000);
            WriteU32(ms, 32000);
            WriteU16(ms, 2);
            WriteU16(ms, 16);
            ms.WriteByte(0x00);
            ms.WriteByte(0x00);
            ms.Write("data"u8);
            WriteU32(ms, 0xFFFFFFFFu);
            ms.Write([0x11, 0x22]);
            ms.Position = 0;

            var hdr = WavHeader.Read(ms);
            Assert.NotNull(hdr);
            Assert.Equal(16000, hdr.Value.SampleRate);
            Assert.Equal(0x11, ms.ReadByte());
        }

        using (var ms = new MemoryStream())
        {
            ms.Write("RIFF"u8);
            WriteU32(ms, 36);
            ms.Write("WAVE"u8);
            ms.Write("fmt "u8);
            WriteU32(ms, 16);
            WriteU16(ms, 6); // A-law, non-PCM
            WriteU16(ms, 1);
            WriteU32(ms, 8000);
            WriteU32(ms, 8000);
            WriteU16(ms, 1);
            WriteU16(ms, 8);
            ms.Write("data"u8);
            WriteU32(ms, 0);
            ms.Position = 0;

            Assert.Null(WavHeader.Read(ms));
        }

        using (var ms = new MemoryStream())
        {
            ms.Write("RIFF"u8);
            WriteU32(ms, 100);
            ms.Write("WAVE"u8);
            ms.Write("LIST"u8);
            WriteU32(ms, uint.MaxValue);
            ms.Position = 0;

            Assert.Null(WavHeader.Read(ms));
        }
    }

    private static void WriteU16(Stream s, ushort v)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buf, v);
        s.Write(buf);
    }

    private static void WriteU32(Stream s, uint v)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
        s.Write(buf);
    }
}
