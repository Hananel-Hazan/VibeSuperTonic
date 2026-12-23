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

    [Fact]
    public void SpeechdModule_real_fd_EOF_completes_utterance_and_emits_index_marks_instead_of_STOP()
    {
        if (!OperatingSystem.IsLinux()) return;

        string root = Path.Combine(Path.GetTempPath(), $"vst-sd-eof-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "espeak"));
        try
        {
            string fakeEspeak = Path.Combine(root, "espeak", "espeak-ng");
            // Emit a minimal 22050 Hz 16-bit mono PCM WAV with 100 samples of audio.
            File.WriteAllText(fakeEspeak, """
                #!/bin/sh
                python3 -c 'import struct,sys; sys.stdout.buffer.write(b"RIFF" + struct.pack("<I", 36+200) + b"WAVEfmt " + struct.pack("<IHHIIHH", 16, 1, 1, 22050, 44100, 2, 16) + b"data" + struct.pack("<I", 200) + b"\x01\x00"*100)'
                """);
            File.SetUnixFileMode(fakeEspeak,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            string inPath = Path.Combine(root, "session.in");
            File.WriteAllText(inPath, "INIT\nCHAR\n<speak>one <mark name=\"m-eof\"/>two</speak>\n.\n");

            using var input = new FileStream(inPath, FileMode.Open, FileAccess.Read);
            using var output = new MemoryStream();
            int fd = checked((int)input.SafeFileHandle.DangerousGetHandle());

            new SpeechdModule(input, output, new Voices(root, root), _ => { }, inputFd: fd).Run();

            string text = Encoding.Latin1.GetString(output.ToArray());
            Assert.Contains("701 BEGIN\n", text);
            Assert.Contains("700-m-eof\n700 INDEX MARK\n", text);
            Assert.Contains("702 END\n", text);
            Assert.DoesNotContain("703 STOP\n", text);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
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
