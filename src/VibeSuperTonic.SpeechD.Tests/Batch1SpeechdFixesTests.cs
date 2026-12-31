using System.Diagnostics;
using System.Text;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.SpeechD;
using Xunit;

namespace VibeSuperTonic.SpeechD.Tests;

public sealed class Batch1SpeechdFixesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-sd-b1-{Guid.NewGuid():N}");

    public Batch1SpeechdFixesTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "voice_styles"));
        File.WriteAllText(Path.Combine(_root, "voice_styles", "M1.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_root, "onnx"));
        foreach (string file in SupertonicVoiceInstaller.RequiredOnnxFiles)
            File.WriteAllText(Path.Combine(_root, "onnx", file), "{}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void LineReader_marks_POLLNVAL_fd_invalid_so_HasFd_stops_polling_bad_descriptor()
    {
        // Unallocated high fd triggers POLLNVAL (0x020) from poll(2) (#164).
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("SPEAK\nhello\n.\n"));
        var reader = new LineReader(ms, fd: 987654);

        Assert.True(reader.HasFd);
        _ = reader.ReadUnseen(out _);
        Assert.False(reader.HasFd);
    }

    [Fact]
    public void LineReader_reads_multi_chunk_512KB_line_in_linear_time()
    {
        string payload = new string('a', 512 * 1024);
        byte[] wire = Encoding.UTF8.GetBytes(payload + "\r\nSECOND\n");
        using var ms = new MemoryStream(wire);
        var reader = new LineReader(ms, fd: -1);

        var sw = Stopwatch.StartNew();
        string? first = reader.ReadLine(block: true);
        string? second = reader.ReadLine(block: true);
        sw.Stop();

        Assert.Equal(payload, first);
        Assert.Equal("SECOND", second);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Long line took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void InstalledVoices_caches_unchanged_directories_and_rebuilds_when_voice_added()
    {
        var installed = new InstalledVoices(_root);

        var first = installed.Read();
        Assert.NotEmpty(first);
        Assert.Equal(1, installed.RebuildCount);

        for (int i = 0; i < 4; i++)
            _ = installed.Read();

        Assert.Equal(1, installed.RebuildCount);

        // Installing a new Piper voice updates models/piper/<id> and triggers an immediate rebuild.
        string piperVoiceDir = Path.Combine(_root, "piper", "en_US-lessac-medium");
        Directory.CreateDirectory(piperVoiceDir);
        string onnx = Path.Combine(piperVoiceDir, "en_US-lessac-medium.onnx");
        File.WriteAllBytes(onnx, [1, 2, 3, 4]);
        File.WriteAllText(onnx + ".json", """
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);

        var afterInstall = installed.Read();
        Assert.Equal(2, installed.RebuildCount);
        Assert.Contains(afterInstall, v => v.Name.Contains("en_US-lessac-medium", StringComparison.Ordinal));
    }
}
