using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Diagnostics;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.IO;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.SpeechD;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class AuditRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-audit-core-{Guid.NewGuid():N}");

    public AuditRegressionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task PiperVoiceInstaller_rejects_path_traversal_in_catalog_file_name()
    {
        var installer = new PiperVoiceInstaller(_root);
        var malicious = new PiperCatalogVoice
        {
            Id = "en_US-safe-low",
            Name = "safe",
            Quality = "low",
            SampleRate = 22050,
            Files =
            [
                new PiperCatalogFile
                {
                    Name = "../../escape.onnx",
                    Url = "https://example.invalid/escape.onnx",
                    Sha256 = new string('0', 64),
                    Bytes = 10,
                },
            ],
        };

        var result = await installer.InstallAsync(malicious, log: null, bytes: null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(File.Exists(Path.Combine(_root, "escape.onnx")));
    }

    [Fact]
    public void SettingsScope_Resolve_Engine_does_not_leak_PerVoice_overrides()
    {
        var root = JsonNode.Parse("""
            {
              "DspRate": 1.0,
              "PerEngine": { "supertonic": { "DspRate": 1.25 } },
              "PerVoice":  { "M1":         { "DspRate": 1.85 } }
            }
            """)!.AsObject();

        var resolvedEngine = SettingsScope.Resolve(root, SettingsScopeKind.Engine, "supertonic", "M1");
        var resolvedVoice = SettingsScope.Resolve(root, SettingsScopeKind.Voice, "supertonic", "M1");

        Assert.Equal(1.25, resolvedEngine["DspRate"]!.GetValue<double>(), 3);
        Assert.Equal(1.85, resolvedVoice["DspRate"]!.GetValue<double>(), 3);
    }

    [Fact]
    public void ScopedFields_handles_in_memory_CLR_long_and_int_values()
    {
        var file = new JsonObject
        {
            ["TotalStep"] = JsonValue.Create(8L),
            ["InterChunkSilenceMs"] = JsonValue.Create(150),
            ["DspRate"] = JsonValue.Create(1.25),
        };

        var fields = new ScopedFields("TotalStep", "InterChunkSilenceMs", "DspRate");
        fields.Load(file);

        Assert.Equal("8", fields["TotalStep"]);
        Assert.Equal("150", fields["InterChunkSilenceMs"]);
        Assert.Equal("1.25", fields["DspRate"]);
    }

    [Theory]
    [InlineData(0.75)]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void Sonic_ring_buffer_stretch_preserves_expected_duration_and_energy(double rate)
    {
        const int sr = 44100;
        var input = new short[sr]; // 1 second 220 Hz sine wave
        for (int i = 0; i < input.Length; i++)
            input[i] = (short)(Math.Sin(2.0 * Math.PI * 220.0 * i / sr) * 16000.0);

        short[] output = TimeStretch.Stretch(input, rate, sr);

        double expectedLen = input.Length / rate;
        Assert.InRange(output.Length, expectedLen * 0.85, expectedLen * 1.15);
        long peak = 0;
        foreach (short s in output) peak = Math.Max(peak, Math.Abs((long)s));
        Assert.True(peak > 4000, $"Expected audible signal peak, got {peak}");
    }

    [Fact]
    public void ChapterSplitter_splits_CRLF_paragraphs_cleanly_without_stray_CR()
    {
        string para1 = new string('A', 140) + ".";
        string para2 = new string('B', 140) + ".";
        string para3 = new string('C', 140) + ".";
        string input = para1 + "\r\n\r\n" + para2 + "\r\n\r\n" + para3;

        var chapters = ChapterSplitter.Split(input, maxChapterChars: 220);

        Assert.Equal(3, chapters.Count);
        Assert.Equal(para1, chapters[0].Text);
        Assert.Equal(para2, chapters[1].Text);
        Assert.Equal(para3, chapters[2].Text);
        Assert.All(chapters, c => Assert.DoesNotContain('\r', c.Text));
    }

    [Fact]
    public void ExportRunner_private_staging_handles_CJK_filename()
    {
        string outDir = Path.Combine(_root, "out");
        string stagingDir = Path.Combine(_root, "staging");
        Directory.CreateDirectory(outDir);
        string outPath = Path.Combine(outDir, "日本語テスト.wav");

        var pcm = new short[441];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(i % 100);
        byte[] bytes = new byte[pcm.Length * 2];
        Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
        string b64 = Convert.ToBase64String(bytes);

        var lines = new Queue<string>(
        [
            Protocol.Encode(new Response { Ok = true, Audio = new AudioChunk(22050, 1, null, Final: false) }),
            Protocol.Encode(new Response { Ok = true, Audio = new AudioChunk(22050, 1, b64, Final: false) }),
            Protocol.Encode(new Response { Ok = true, Audio = new AudioChunk(22050, 1, null, Final: true) }),
        ]);

        var outcome = ExportRunner.Run(
            () => lines.Count > 0 ? lines.Dequeue() : null,
            ExportFormat.Wav,
            outPath,
            ffmpeg: null,
            staging: new ExportStaging
            {
                PrivateDir = stagingDir,
                CreateBeside = _ => false,
            });

        Assert.Equal(ExportStatus.Done, outcome.Status);
        Assert.True(File.Exists(outPath));
        Assert.Equal(44 + bytes.Length, new FileInfo(outPath).Length);
    }

    [Fact]
    public void DiagBundle_redacts_usage_stats_SapiEngine_dumps_and_truncated_logs()
    {
        string dataDir = Path.Combine(_root, "data");
        string logsDir = Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(logsDir);

        File.WriteAllText(Path.Combine(dataDir, "usage-stats.json"),
            """{"Utterances":5,"TextSnippet":"SUPER_SECRET_USAGE_TEXT"}""");

        // Build a log larger than MaxLogBytesPerFile so tail truncation starts mid-entry,
        // plus SapiEngine forensic lines carrying quoted and escaped spoken payloads.
        var sb = new StringBuilder();
        sb.AppendLine("[12:00:00.000] Speak.Synthesize: preview=\"EARLY_SECRET_BEFORE_TAIL\"");
        sb.AppendLine(new string('X', 2000) + " SECRET_CONTINUATION_TAIL");
        sb.AppendLine("[12:00:01.000] Speak.SynthHang: Synth wait exceeded 85000 ms for 'SECRET_HANG_PHRASE' (first 60 with escapes: [SECRET_ESCAPED_PHRASE]).");
        sb.AppendLine("[12:00:02.000] Speak: spoken=\"SECRET_SPOKEN_LINE\"");
        File.WriteAllText(Path.Combine(logsDir, "engine.log"), sb.ToString());

        string zipPath = Path.Combine(_root, "diag.zip");
        var input = new DiagBundleInput(
            AppVersion: "0.3.2",
            DataDir: dataDir,
            Status: new StatusPayload(Core.Session.SpeechState.Speaking, false, true, "supertonic:M1", "en", "0.3.2", "SECRET_STATUS_TEXT", 0, 5),
            Diagnostics: new SessionSnapshot { CurrentText = "SECRET_DIAG_TEXT" },
            MaxLogBytesPerFile: 512);

        var entries = DiagBundle.Create(zipPath, input);
        Assert.NotEmpty(entries);

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            string body = reader.ReadToEnd();
            Assert.DoesNotContain("SUPER_SECRET_USAGE_TEXT", body);
            Assert.DoesNotContain("EARLY_SECRET_BEFORE_TAIL", body);
            Assert.DoesNotContain("SECRET_CONTINUATION_TAIL", body);
            Assert.DoesNotContain("SECRET_HANG_PHRASE", body);
            Assert.DoesNotContain("SECRET_ESCAPED_PHRASE", body);
            Assert.DoesNotContain("SECRET_SPOKEN_LINE", body);
            Assert.DoesNotContain("SECRET_STATUS_TEXT", body);
            Assert.DoesNotContain("SECRET_DIAG_TEXT", body);
        }
    }

    [Fact]
    public void DiagBundle_redacts_failed_chunk_escapes_and_unanchored_truncated_tails()
    {
        string dataDir = Path.Combine(_root, "data-h1");
        string logsDir = Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(logsDir);

        // 1. SapiEngine.cs:631 format with closing ')' before ':':
        //    "Failed chunk text (first 60 with escapes): [SECRET] | preview: \"...\""
        File.WriteAllText(
            Path.Combine(logsDir, "engine.log"),
            "[12:00:03.000] Speak.ChunkText: System.Exception: Failed chunk text (first 60 with escapes): [SECRET_ESCAPED_H1] | preview: \"SECRET_PREVIEW_H1\"\n");

        // 2. Truncated log (> MaxLogBytesPerFile) whose entire tail has NO timestamped entry
        //    (e.g. a very long multi-line utterance). ReadTailText must drop unanchored tail
        //    completely rather than letting orphan lines bypass RedactLogContent.
        var orphanSb = new StringBuilder();
        orphanSb.AppendLine("[12:00:00.000] Speak: spoken=\"START_SECRET_H1");
        for (int i = 0; i < 40; i++)
            orphanSb.AppendLine($"ORPHAN_LINE_{i:D2}_SECRET_PAYLOAD_H1 " + new string('z', 40));
        File.WriteAllText(Path.Combine(logsDir, "orphan.log"), orphanSb.ToString());

        // 3. Truncated log with NO newline in the last MaxLogBytesPerFile bytes at all.
        File.WriteAllText(
            Path.Combine(logsDir, "nonl.log"),
            "[12:00:00.000] Speak: spoken=\"" + new string('A', 600) + "SECRET_SINGLELINE_TAIL_H1");

        string zipPath = Path.Combine(_root, "diag-h1.zip");
        DiagBundle.Create(zipPath, new DiagBundleInput(
            AppVersion: "0.3.2",
            DataDir: dataDir,
            MaxLogBytesPerFile: 256));

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            string body = reader.ReadToEnd();
            Assert.DoesNotContain("SECRET_ESCAPED_H1", body);
            Assert.DoesNotContain("SECRET_PREVIEW_H1", body);
            Assert.DoesNotContain("START_SECRET_H1", body);
            Assert.DoesNotContain("SECRET_PAYLOAD_H1", body);
            Assert.DoesNotContain("SECRET_SINGLELINE_TAIL_H1", body);
        }
    }

    [Fact]
    public void Ssml_unwraps_CDATA_literally_and_decodes_sub_alias_once()
    {
        const string cdataDoc = "<speak>Hello <![CDATA[a < b &amp; c]]> &amp; world</speak>";

        string stripped = Ssml.Strip(cdataDoc);
        Assert.Contains("a < b &amp; c", stripped);
        Assert.Contains("& world", stripped);
        Assert.DoesNotContain("CDATA", stripped);

        const string subDoc = "<speak>Hello <![CDATA[x < y]]> from <sub alias=\"R &amp;amp; D\">RD</sub>!</speak>";
        Assert.True(SsmlDocument.TryParse(subDoc, out var frags));
        string combined = string.Concat(frags.Select(f => f.Text));
        Assert.Contains("x < y", combined);
        Assert.Contains("R &amp; D", combined);
        Assert.DoesNotContain("RD", combined);
    }

    [Fact]
    public void Pronunciations_whole_word_does_not_match_base_of_combining_mark()
    {
        var cfg = new PronunciationsConfig
        {
            Enabled = true,
            Rules =
            [
                new PronunciationRule
                {
                    Enabled = true,
                    Match = "a",
                    Replace = "ALPHA",
                    WholeWord = true,
                    CaseSensitive = true,
                },
            ],
        };
        var compiled = cfg.Rules.Select(PronunciationsConfig.Compile).ToList();

        string output = cfg.Apply("a\u0301 and a", compiled, "en", out _);
        Assert.Equal("a\u0301 and ALPHA", output);
    }

    [Fact]
    public void PiperCalibrator_handles_slightly_non_monotonic_jitter_without_throwing()
    {
        // Simulate a voice where two high-speed scales experience slight duration jitter
        // (0.20s slightly longer than 0.25s) alongside an otherwise normal monotonic curve.
        double RenderSeconds(float lengthScale) => lengthScale switch
        {
            >= 1.9f => 4.2,
            >= 1.4f => 3.1,
            >= 0.95f => 2.0,
            >= 0.65f => 1.5,
            >= 0.45f => 1.25,
            >= 0.30f => 1.05,
            >= 0.22f => 0.95,
            >= 0.17f => 0.96, // slight jitter regression
            _ => 0.90,
        };

        var curve = PiperCalibrator.Measure(RenderSeconds, DateTimeOffset.UtcNow);
        Assert.True(curve.Points.Count >= 2);
        for (int i = 1; i < curve.Points.Count; i++)
            Assert.True(curve.Points[i].DeliveredRate > curve.Points[i - 1].DeliveredRate);
    }

    [Fact]
    public void WavHeader_handles_odd_fmt_chunk_rejects_non_pcm_and_caps_huge_chunks()
    {
        // 1. Valid PCM WAV with an odd-sized 17-byte fmt chunk (+ 1 pad byte) before data.
        using (var ms = new MemoryStream())
        {
            WriteAscii(ms, "RIFF");
            WriteU32(ms, 0xFFFFFFFFu);
            WriteAscii(ms, "WAVE");
            WriteAscii(ms, "fmt ");
            WriteU32(ms, 17u); // odd size -> spec requires 1 pad byte
            WriteU16(ms, 1);   // PCM
            WriteU16(ms, 1);   // mono
            WriteU32(ms, 22050);
            WriteU32(ms, 44100);
            WriteU16(ms, 2);
            WriteU16(ms, 16);
            ms.WriteByte(0xAA); // 17th byte of fmt
            ms.WriteByte(0x00); // RIFF word-alignment pad byte
            WriteAscii(ms, "data");
            WriteU32(ms, 4);
            ms.Write([1, 2, 3, 4]);
            ms.Position = 0;

            var hdr = WavHeader.Read(ms);
            Assert.NotNull(hdr);
            Assert.Equal(22050, hdr.Value.SampleRate);
            Assert.Equal(1, hdr.Value.Channels);
            Assert.Equal(16, hdr.Value.Bits);
            Assert.Equal(1, ms.ReadByte());
        }

        // 2. Non-PCM wFormatTag = 3 (IEEE float) must be rejected.
        using (var ms = new MemoryStream())
        {
            WriteAscii(ms, "RIFF");
            WriteU32(ms, 36);
            WriteAscii(ms, "WAVE");
            WriteAscii(ms, "fmt ");
            WriteU32(ms, 16);
            WriteU16(ms, 3); // IEEE float, not PCM
            WriteU16(ms, 1);
            WriteU32(ms, 44100);
            WriteU32(ms, 176400);
            WriteU16(ms, 4);
            WriteU16(ms, 32);
            WriteAscii(ms, "data");
            WriteU32(ms, 0);
            ms.Position = 0;

            Assert.Null(WavHeader.Read(ms));
        }

        // 3. Unknown chunk with size = uint.MaxValue must NOT wrap to 0 or loop forever.
        using (var ms = new MemoryStream())
        {
            WriteAscii(ms, "RIFF");
            WriteU32(ms, 0xFFFFFFFFu);
            WriteAscii(ms, "WAVE");
            WriteAscii(ms, "JUNK");
            WriteU32(ms, uint.MaxValue);
            ms.Position = 0;

            Assert.Null(WavHeader.Read(ms));
        }
    }

    [Fact]
    public void Shared_core_primitives_AtomicFile_HashMachineId_SupertonicVoiceStore_ChunkPostProcessor()
    {
        string path = Path.Combine(_root, "sub", "atomic.txt");
        AtomicFile.WriteAllText(path, "hello world");
        Assert.Equal("hello world", File.ReadAllText(path));

        Assert.Equal("unknown-machine", BenchmarkMachine.HashMachineId(null));
        Assert.Equal("unknown-machine", BenchmarkMachine.HashMachineId("   "));
        string h1 = BenchmarkMachine.HashMachineId("abc-123");
        string h2 = BenchmarkMachine.HashMachineId("  abc-123\n");
        Assert.Equal(16, h1.Length);
        Assert.Equal(h1, h2);

        Directory.CreateDirectory(Path.Combine(_root, "voice_styles"));
        File.WriteAllText(Path.Combine(_root, "voice_styles", "M1.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "voice_styles", "F2.json"), "{}");
        var styles = SupertonicVoiceStore.InstalledStyles(_root);
        Assert.Equal(["F2", "M1"], styles);

        short[] pcm = [1000, -1000, 2000, -2000];
        short[] scaled = ChunkPostProcessor.Process(
            pcm, sourceRate: 44100, targetRate: 44100,
            stretchFactor: 1.0, pitchSemitones: 0.0, gain: 0.5f,
            keepLeadMs: -1, keepTrailMs: -1);
        Assert.Equal([500, -500, 1000, -1000], scaled);
    }

    private static void WriteAscii(Stream s, string text) => s.Write(Encoding.ASCII.GetBytes(text));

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
