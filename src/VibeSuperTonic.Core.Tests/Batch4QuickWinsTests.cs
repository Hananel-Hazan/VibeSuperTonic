using System.IO.Compression;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Diagnostics;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Telemetry;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class Batch4QuickWinsTests
{
    [Theory]
    [InlineData(EarconKind.Pause)]
    [InlineData(EarconKind.Resume)]
    [InlineData(EarconKind.Notice)]
    [InlineData(EarconKind.RateUp)]
    [InlineData(EarconKind.RateDown)]
    public void Earcons_produce_bounded_non_zero_energy_pcm(EarconKind kind)
    {
        short[] pcm = Earcons.Generate(kind, 44100);
        Assert.NotEmpty(pcm);

        double sumSq = 0;
        int maxAbs = 0;
        foreach (short s in pcm)
        {
            int abs = Math.Abs((int)s);
            if (abs > maxAbs) maxAbs = abs;
            sumSq += (double)s * s;
        }
        double rms = Math.Sqrt(sumSq / pcm.Length);
        Assert.True(rms > 100, $"Expected non-zero acoustic energy for {kind}, got RMS {rms:F1}");
        Assert.True(maxAbs < 32767, $"Expected headroom without clipping for {kind}, got peak {maxAbs}");
        // Hann window starts and ends cleanly at zero (click-free).
        Assert.Equal(0, pcm[0]);
        Assert.Equal(0, pcm[^1]);
    }

    [Fact]
    public void DiagBundle_writes_zip_and_redacts_all_spoken_text()
    {
        string work = Path.Combine(Path.GetTempPath(), $"vst-diag-test-{Guid.NewGuid():N}");
        string dataDir = Path.Combine(work, "data");
        string logsDir = Path.Combine(dataDir, "logs");
        string zipPath = Path.Combine(work, "bundle.zip");
        Directory.CreateDirectory(logsDir);

        const string secret1 = "TOP_SECRET_BANK_ACCOUNT_987654";
        const string secret2 = "CONFIDENTIAL_MEDICAL_NOTE_XYZ";
        const string secret3 = "PRIVATE_DIARY_ENTRY_42";

        try
        {
            File.WriteAllText(Path.Combine(dataDir, "settings.json"), "{\"DefaultVoice\":\"M1\",\"TotalStep\":8}\n");
            File.WriteAllText(Path.Combine(dataDir, "benchmark.json"), "{\"Threads\":4}\n");
            File.WriteAllText(Path.Combine(dataDir, "usage.json"), "{\"Utterances\":12}\n");
            File.WriteAllText(
                Path.Combine(logsDir, "daemon.log"),
                $"2026-12-06 started ok\n2026-12-06 speaking: {secret3}\n2026-12-06 done\n");

            var status = new StatusPayload(
                SpeechState.Speaking, false, true, "supertonic:M1", "en", "0.3.2", Text: secret1);
            var diag = new SessionSnapshot { CurrentText = secret2, TextLength = secret2.Length };

            var entries = DiagBundle.Create(zipPath, new DiagBundleInput(
                AppVersion: "0.3.2",
                DataDir: dataDir,
                Status: status,
                Diagnostics: diag));

            Assert.True(File.Exists(zipPath));
            Assert.Contains("manifest.txt", entries);
            Assert.Contains("status.json", entries);
            Assert.Contains("diagnostics.json", entries);
            Assert.Contains("settings.json", entries);
            Assert.Contains("benchmark.json", entries);
            Assert.Contains("usage.json", entries);
            Assert.Contains("logs/daemon.log", entries);

            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                using var sr = new StreamReader(entry.Open());
                string body = sr.ReadToEnd();
                Assert.DoesNotContain(secret1, body);
                Assert.DoesNotContain(secret2, body);
                Assert.DoesNotContain(secret3, body);
            }
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// The Windows engine logs what it speaks as <c>spoken="..."</c>, and a
    /// multi-line utterance keeps its line breaks inside the quotes. Found on
    /// the 2026-12-18 Windows VM pass: both reached the bundle.
    /// </summary>
    [Fact]
    public void DiagBundle_redacts_the_windows_engine_spoken_lines_including_their_continuations()
    {
        string work = Path.Combine(Path.GetTempPath(), $"vst-diag-test-{Guid.NewGuid():N}");
        string logsDir = Path.Combine(work, "data", "logs");
        string zipPath = Path.Combine(work, "bundle.zip");
        Directory.CreateDirectory(logsDir);
        const string first = "PURPLE_ELEPHANT_4417";
        const string second = "SECOND_LINE_PARCEL_9";
        try
        {
            File.WriteAllText(Path.Combine(logsDir, "engine.log"),
                "[09:07:24.360] Speak: start\n" +
                $"[09:07:24.363] BuildSpeakPlan: frag action=SPVA_Speak volume=100 pitch=0 emph=0 spoken=\"{first} counted apples.\n" +
                $"{second} weighs 9 kilograms.\"\n" +
                "[09:07:25.001] Speak: done in 637 ms\n");

            DiagBundle.Create(zipPath, new DiagBundleInput(AppVersion: "0.3.2", DataDir: Path.Combine(work, "data")));

            using var zip = ZipFile.OpenRead(zipPath);
            using var sr = new StreamReader(zip.GetEntry("logs/engine.log")!.Open());
            string body = sr.ReadToEnd();
            Assert.DoesNotContain(first, body);
            Assert.DoesNotContain(second, body);
            // The lines around it survive: the log is still useful.
            Assert.Contains("Speak: done in 637 ms", body);
            Assert.Contains("frag action=SPVA_Speak", body);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ChapterSplitter_splits_deterministically_on_headings_dividers_and_paragraphs()
    {
        string doc = "# Chapter One\nFirst chapter body text.\n\n---\n\n# Chapter Two\nSecond chapter body text.\n\n## Part B\nMore text here.";
        var chapters = ChapterSplitter.Split(doc, maxChapterChars: 400, forceSplitOnHeadings: true);
        Assert.Equal(3, chapters.Count);
        Assert.Equal("Chapter One", chapters[0].Title);
        Assert.Equal("Chapter Two", chapters[1].Title);
        Assert.Equal("Part B", chapters[2].Title);

        // Deterministic across repeated runs.
        var again = ChapterSplitter.Split(doc, maxChapterChars: 400, forceSplitOnHeadings: true);
        Assert.Equal(chapters, again);

        // Numbered paths preserve directory & extension with zero-padded width.
        // Built with Path.Combine: the splitter rebuilds the path with the
        // platform's separator, so a literal "/tmp/..." failed on Windows
        // (2026-12-18 VM pass) while the splitter itself was right.
        string dir = Path.Combine(Path.GetTempPath(), "vst-books");
        string book = Path.Combine(dir, "book.mp3");
        Assert.Equal(Path.Combine(dir, "book-01.mp3"), ChapterSplitter.BuildChapterPath(book, 1, 3));
        Assert.Equal(Path.Combine(dir, "book-009.mp3"), ChapterSplitter.BuildChapterPath(book, 9, 120));
        Assert.Equal(book, ChapterSplitter.BuildChapterPath(book, 1, 1));
    }

    [Fact]
    public void CtlArgs_parses_bitrate_split_chapters_and_diagnostics_bundle()
    {
        var okRender = CtlArgs.Parse(["render", "--out", "out.mp3", "--bitrate", "192", "--split-chapters", "hello"]);
        Assert.Equal(CtlOutcome.Run, okRender.Outcome);
        Assert.Equal(192, okRender.Bitrate);
        Assert.True(okRender.SplitChapters);

        var badBitrate = CtlArgs.Parse(["render", "--out", "out.mp3", "--bitrate", "123", "hello"]);
        Assert.Equal(CtlOutcome.Error, badBitrate.Outcome);

        var scopedBitrate = CtlArgs.Parse(["speak", "--bitrate", "192", "hello"]);
        Assert.Equal(CtlOutcome.Error, scopedBitrate.Outcome);

        var splitNeedsOut = CtlArgs.Parse(["render", "--split-chapters", "hello"]);
        Assert.Equal(CtlOutcome.Error, splitNeedsOut.Outcome);

        var diagBundle = CtlArgs.Parse(["diagnostics", "--bundle", "report.zip"]);
        Assert.Equal(CtlOutcome.Run, diagBundle.Outcome);
        Assert.True(diagBundle.DiagnosticsBundle);
        Assert.Equal("report.zip", diagBundle.BundleOutPath);

        var diagBundleDefault = CtlArgs.Parse(["diagnostics", "--bundle"]);
        Assert.Equal(CtlOutcome.Run, diagBundleDefault.Outcome);
        Assert.True(diagBundleDefault.DiagnosticsBundle);
        Assert.Null(diagBundleDefault.BundleOutPath);

        var badBundleScope = CtlArgs.Parse(["status", "--bundle"]);
        Assert.Equal(CtlOutcome.Error, badBundleScope.Outcome);
    }
}
