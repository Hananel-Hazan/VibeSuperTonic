using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using VibeSuperTonic.Core.Diagnostics;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.SpeechD;
using VibeSuperTonic.Core.Telemetry;

namespace VibeSuperTonic.Ctl;

/// <summary>
/// Multi-reply and byte-streaming verb runners for <c>vst-ctl</c>.
/// </summary>
internal static class StreamRunners
{
    public static int RunBenchmark(
        StreamReader reader,
        TextWriter? output = null,
        TextWriter? error = null)
    {
        var outWriter = output ?? Console.Out;
        var errWriter = error ?? Console.Error;

        while (true)
        {
            string? line = reader.ReadLine();
            if (line is null)
            {
                errWriter.WriteLine("the daemon closed the connection mid-benchmark");
                return 1;
            }

            var reply = Protocol.TryDecode<Response>(line);
            if (reply is null)
            {
                errWriter.WriteLine($"unparseable reply: {line}");
                return 1;
            }

            if (!reply.Ok)
            {
                errWriter.WriteLine(reply.Error ?? "benchmark failed");
                return 1;
            }

            if (reply.Progress is { } progress)
            {
                var row = progress.Row;
                errWriter.WriteLine(row.Failed
                    ? $"  [{progress.Index}/{progress.Total}] {row.Label,-4} failed: {row.Error}"
                    : $"  [{progress.Index}/{progress.Total}] {row.Label,-4} " +
                      $"{row.MedianWallMs / 1000.0,6:F2} s   RTF {row.Rtf,5:F3}   {row.AvgCores,4:F1} cores");
                continue;
            }

            if (reply.Benchmark is not { } result)
            {
                errWriter.WriteLine("the daemon ended the benchmark without a result");
                return 1;
            }

            Formatters.PrintTable(result, errWriter);
            outWriter.WriteLine(Protocol.Encode(result.Profile));
            return 0;
        }
    }

    public static int RunRender(
        StreamReader reader,
        Socket socket,
        string outPath,
        ExportFormat? format,
        bool reportMarks,
        FfmpegTools? precheckedFfmpeg,
        int bitrateKbps,
        out bool cancelled)
    {
        cancelled = false;
        bool toFile = outPath != "-";
        ExportFormat fileFormat = format ?? ExportFormat.Wav;
        FfmpegTools? ffmpeg = precheckedFfmpeg;

        if (toFile && ExportFormats.NeedsFfmpeg(fileFormat) && ffmpeg is null)
        {
            ffmpeg = FfmpegDetector.Detect();
            if (FfmpegTools.Unavailable(fileFormat, ffmpeg, FfmpegDetector.BundledPath()) is { } why)
            {
                Console.Error.WriteLine(why);
                return 1;
            }
        }

        Stream? output = null;
        if (!toFile)
            output = Console.OpenStandardOutput();

        using var _ = output;
        int stopping = 0;

        void Stop()
        {
            Volatile.Write(ref stopping, 1);
            try { socket.Shutdown(SocketShutdown.Both); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        using var sigterm = PosixSignalRegistration.Create(
            PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; Stop(); });
        using var sigint = PosixSignalRegistration.Create(
            PosixSignal.SIGINT, ctx => { ctx.Cancel = true; Stop(); });

        string? ReadLine()
        {
            try { return reader.ReadLine(); }
            catch (IOException) { return null; }
            catch (ObjectDisposedException) { return null; }
        }

        if (toFile)
        {
            var outcome = ExportRunner.Run(
                ReadLine, fileFormat, outPath, ffmpeg,
                () => Volatile.Read(ref stopping) != 0,
                bitrateKbps: bitrateKbps);
            switch (outcome.Status)
            {
                case ExportStatus.Done:
                    return 0;
                case ExportStatus.Cancelled:
                    cancelled = true;
                    Console.Error.WriteLine("cancelled; no file was written");
                    return 0;
                default:
                    Console.Error.WriteLine(outcome.Message);
                    return 1;
            }
        }

        Action<RenderMark>? onMark = reportMarks
            ? mark => Console.Error.WriteLine(MarkLine.Format(mark))
            : null;

        int rc = RenderWav.Read(ReadLine, output!, Console.Error, () => Volatile.Read(ref stopping) != 0, null, onMark);
        cancelled = Volatile.Read(ref stopping) != 0;
        return rc;
    }

    public static int RunChapterRender(
        string socketPath,
        Request baseRequest,
        IReadOnlyList<ExportChapter> chapters,
        string baseOutPath,
        ExportFormat? format,
        int bitrateKbps,
        FfmpegTools? precheckedFfmpeg)
    {
        for (int i = 0; i < chapters.Count; i++)
        {
            var ch = chapters[i];
            string chapterPath = ChapterSplitter.BuildChapterPath(baseOutPath, ch.Index, chapters.Count);
            Console.Error.WriteLine($"chapter {ch.Index}/{chapters.Count}: {chapterPath}");
            using var sock = DaemonClient.Connect(socketPath);
            if (sock is null)
            {
                Console.Error.WriteLine($"lost connection to daemon at {socketPath} on chapter {ch.Index}");
                return 1;
            }
            using var stream = new NetworkStream(sock, ownsSocket: false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            writer.WriteLine(Protocol.Encode(baseRequest with { Text = ch.Text }));
            int rc = RunRender(reader, sock, chapterPath, format, reportMarks: false, precheckedFfmpeg, bitrateKbps, out bool cancelled);
            if (cancelled) return 0;
            if (rc != 0) return rc;
        }
        return 0;
    }

    public static int RunDiagnosticsBundle(
        StreamReader reader,
        StreamWriter writer,
        string? outPath,
        TextWriter? output = null,
        TextWriter? error = null)
    {
        var outWriter = output ?? Console.Out;
        var errWriter = error ?? Console.Error;

        string? diagLine = reader.ReadLine();
        var diagReply = diagLine is not null ? Protocol.TryDecode<Response>(diagLine) : null;
        if (diagReply is not { Ok: true })
        {
            errWriter.WriteLine(diagReply?.Error ?? "diagnostics request failed");
            return 1;
        }

        writer.WriteLine(Protocol.Encode(new Request { Verb = RequestVerb.Status }));
        var statusReply = reader.ReadLine() is { } sLine ? Protocol.TryDecode<Response>(sLine) : null;

        writer.WriteLine(Protocol.Encode(new Request { Verb = RequestVerb.Config }));
        var configReply = reader.ReadLine() is { } cLine ? Protocol.TryDecode<Response>(cLine) : null;

        string ver = AppVersion.Current();
        string target = string.IsNullOrWhiteSpace(outPath)
            ? Path.Combine(Environment.CurrentDirectory, $"vibesupertonic-diag-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip")
            : outPath;

        try
        {
            var entries = DiagBundle.Create(target, new DiagBundleInput(
                AppVersion: ver,
                DataDir: configReply?.Config?.DataDir,
                Status: statusReply?.Status,
                Config: configReply?.Config,
                Diagnostics: diagReply.Diagnostics));

            outWriter.WriteLine(Path.GetFullPath(target));
            errWriter.WriteLine($"wrote {entries.Count} redacted diagnostic entries to {Path.GetFullPath(target)}");
            return 0;
        }
        catch (Exception ex)
        {
            errWriter.WriteLine($"could not write diagnostics bundle to {target}: {ex.Message}");
            return 1;
        }
    }

    public static int RunVoiceInstall(
        StreamReader reader,
        TextWriter? error = null,
        bool? isErrorRedirected = null)
    {
        var errWriter = error ?? Console.Error;
        bool tty = !(isErrorRedirected ?? Console.IsErrorRedirected);
        bool wroteBar = false;

        while (true)
        {
            string? line = reader.ReadLine();
            if (line is null)
            {
                errWriter.WriteLine("the daemon closed the connection mid-install");
                return 1;
            }

            var reply = Protocol.TryDecode<Response>(line);
            if (reply is null)
            {
                errWriter.WriteLine($"unparseable reply: {line}");
                return 1;
            }

            if (reply.VoiceProgress is { } p)
            {
                if (p.Message is { } message)
                {
                    if (wroteBar) { errWriter.WriteLine(); wroteBar = false; }
                    errWriter.WriteLine(message);
                }
                else if (p.BytesTotal > 0)
                {
                    double pct = 100.0 * p.BytesReceived / p.BytesTotal;
                    string bar = p.BytesTotal >= 1024 * 1024
                        ? $"  {p.File} {p.BytesReceived / (1024 * 1024),4}/{p.BytesTotal / (1024 * 1024)} MB  {pct,5:F1}%"
                        : $"  {p.File} {p.BytesReceived / 1024,4}/{Math.Max(1, (p.BytesTotal + 512) / 1024)} KB  {pct,5:F1}%";
                    if (tty) { errWriter.Write($"\r{bar}   "); wroteBar = true; }
                    else errWriter.WriteLine(bar);
                }
                continue;
            }

            if (wroteBar) errWriter.WriteLine();

            if (!reply.Ok)
            {
                errWriter.WriteLine(reply.Error ?? "install failed");
                return 1;
            }

            errWriter.WriteLine(reply.Voice?.Message ?? "installed");
            if (reply.Notice is { } notice) errWriter.WriteLine(notice);
            return 0;
        }
    }

    public static int RunUpdateApply(
        StreamReader reader,
        TextWriter? error = null,
        bool? isErrorRedirected = null)
    {
        var errWriter = error ?? Console.Error;
        bool tty = !(isErrorRedirected ?? Console.IsErrorRedirected);
        bool wroteBar = false;

        while (true)
        {
            string? line = reader.ReadLine();
            if (line is null)
            {
                errWriter.WriteLine("the daemon closed the connection during update");
                return 1;
            }

            var reply = Protocol.TryDecode<Response>(line);
            if (reply is null)
            {
                errWriter.WriteLine($"unparseable reply: {line}");
                return 1;
            }

            if (reply.UpdateProgress is { } p)
            {
                if (p.Message is { } message)
                {
                    if (wroteBar) { errWriter.WriteLine(); wroteBar = false; }
                    errWriter.WriteLine(message);
                }
                else if (p.BytesTotal > 0)
                {
                    double pct = 100.0 * p.BytesReceived / p.BytesTotal;
                    string bar = $"  {p.Stage} {p.BytesReceived / (1024 * 1024),4}/{Math.Max(1, p.BytesTotal / (1024 * 1024))} MB  {pct,5:F1}%";
                    if (tty) { errWriter.Write($"\r{bar}   "); wroteBar = true; }
                    else errWriter.WriteLine(bar);
                }
                continue;
            }

            if (wroteBar) errWriter.WriteLine();

            if (!reply.Ok)
            {
                errWriter.WriteLine(reply.Error ?? "update failed");
                return 1;
            }

            errWriter.WriteLine(reply.Update?.StatusMessage ?? reply.Notice ?? "updated");
            return 0;
        }
    }

    public static int RunSubscribe(
        StreamReader reader,
        Socket socket,
        StatusPayload? snapshot,
        TextWriter? output = null)
    {
        var outWriter = output ?? Console.Out;
        if (snapshot is not null)
            outWriter.WriteLine(Protocol.Encode(snapshot));

        int interrupted = 0;
        void Interrupt()
        {
            Volatile.Write(ref interrupted, 1);
            try { socket.Shutdown(SocketShutdown.Both); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        using var sigint = PosixSignalRegistration.Create(
            PosixSignal.SIGINT, ctx => { ctx.Cancel = true; Interrupt(); });
        using var sigterm = PosixSignalRegistration.Create(
            PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; Interrupt(); });

        try
        {
            while (Volatile.Read(ref interrupted) == 0)
            {
                string? evt = reader.ReadLine();
                if (evt is null) break;
                outWriter.WriteLine(evt);
            }
        }
        catch (IOException) { }

        return 0;
    }
}
