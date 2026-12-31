using System.Net.Sockets;
using System.Text;
using VibeSuperTonic.Core.Diagnostics;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Ctl;

var parsed = CtlArgs.Parse(args);
switch (parsed.Outcome)
{
    case CtlOutcome.Usage:
        Formatters.PrintUsage();
        return 2;
    case CtlOutcome.Help:
        Formatters.PrintUsage();
        return 0;
    case CtlOutcome.Error:
        Console.Error.WriteLine(parsed.Error);
        if (parsed.ShowUsage) Formatters.PrintUsage();
        return 2;
    case CtlOutcome.Version:
        Console.WriteLine(AppVersion.Current());
        return 0;
    case CtlOutcome.ExportFormats:
        return Formatters.PrintExportFormats();
}

const int MaxStdinChars = 16 * 1024 * 1024;
string? stdinText = null;
if (parsed.TextFromStdin)
{
    using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false),
                                       detectEncodingFromByteOrderMarks: false);
    var sb = new StringBuilder();
    char[] chunk = new char[8192];
    int n;
    while ((n = stdin.Read(chunk, 0, chunk.Length)) > 0)
    {
        if (sb.Length + n > MaxStdinChars)
        {
            Console.Error.WriteLine($"input exceeds the {MaxStdinChars:N0}-character limit");
            return 2;
        }
        sb.Append(chunk, 0, n);
    }
    stdinText = sb.ToString();
}

RequestVerb verb = parsed.Verb;
string[] positional = parsed.Positional;
string outPath = parsed.OutPath;
ExportFormat? exportFormat = parsed.ExportFormat;
bool asJson = parsed.AsJson;

var request = new Request
{
    Verb = verb,
    Text = verb is RequestVerb.Seek or RequestVerb.Rate
        ? null
        : verb == RequestVerb.Diagnostics
            ? (parsed.WithText ? Protocol.DiagnosticsSnippet : null)
        : verb == RequestVerb.VoiceClone && positional.Length > 1
            ? Path.GetFullPath(string.Join(' ', positional.Skip(1)))
        : parsed.TextFromStdin ? stdinText
        : positional.Length > 1 ? string.Join(' ', positional.Skip(1)) : null,

    Offset = parsed.SeekOffset,
    Sentences = parsed.SeekSentences,
    RateSteps = parsed.RateSteps,
    RateAbsolute = parsed.RateSteps is not null && parsed.RateAbsolute ? true : null,
    Clipboard = parsed.FromClipboard ? true : null,
    Voice = parsed.VoiceSubject ?? parsed.Voice,
    Language = parsed.Language,
    Rate = parsed.Rate,

    Volume = verb == RequestVerb.Render ? parsed.Volume : null,
    Pitch = verb == RequestVerb.Render ? parsed.Pitch : null,
    TrimLeadingSilence = verb == RequestVerb.Render ? parsed.TrimLeadingSilence : null,
    Marks = verb == RequestVerb.Render && parsed.Marks ? true : null,
    ClientKind = verb == RequestVerb.Render
                 && Environment.GetEnvironmentVariable("VST_CLIENT") is { Length: > 0 } clientKind
        ? clientKind.Trim()
        : null,

    Display = verb is RequestVerb.Toggle or RequestVerb.Read && FlatpakPeer.Current is not { Inside: false }
        ? Environment.GetEnvironmentVariable("DISPLAY")
        : null,
    XAuthority = verb is RequestVerb.Toggle or RequestVerb.Read && FlatpakPeer.Current is not { Inside: false }
        ? Environment.GetEnvironmentVariable("XAUTHORITY")
        : null,

    Force = verb is RequestVerb.Benchmark or RequestVerb.VoiceRemove
                    or RequestVerb.UpdateCheck or RequestVerb.UpdateApply && parsed.Force ? true : null,
    AcceptLicence = verb is RequestVerb.VoiceInstall or RequestVerb.VoiceClone
                            or RequestVerb.UpdateApply && parsed.AcceptLicence ? true : null,
    DryRun = verb == RequestVerb.Hygiene && parsed.DryRun ? true : null,
};

if (verb == RequestVerb.Speak && string.IsNullOrWhiteSpace(request.Text))
{
    Console.Error.WriteLine("speak needs text");
    return 2;
}

FfmpegTools? precheckedFfmpeg = null;
if (verb == RequestVerb.Render && outPath != "-")
{
    ExportFormat preFormat = exportFormat ?? ExportFormat.Wav;
    if (ExportFormats.NeedsFfmpeg(preFormat))
    {
        precheckedFfmpeg = FfmpegDetector.Detect();
        if (FfmpegTools.Unavailable(preFormat, precheckedFfmpeg, FfmpegDetector.BundledPath()) is { } why)
        {
            Console.Error.WriteLine(why);
            return 1;
        }
    }
}

string path = Protocol.SocketPath();
Socket? socket = DaemonClient.Connect(path);
if (socket is null)
{
    if (verb == RequestVerb.Diagnostics)
    {
        Console.Error.WriteLine($"no daemon listening on {path}");
        return 1;
    }
    if (verb == RequestVerb.Shutdown)
    {
        Console.Error.WriteLine("no daemon running");
        return 0;
    }
    if (parsed.NoStart)
    {
        Console.Error.WriteLine($"no daemon listening on {path}");
        return 1;
    }

    socket = DaemonClient.ConnectOrStart(
        path,
        autoStart: true,
        out string? connectError,
        out string? appImageHint);
    if (socket is null)
    {
        Console.Error.WriteLine(connectError);
        if (appImageHint is { } hint) Console.Error.WriteLine(hint);
        return 1;
    }
}

if (verb == RequestVerb.Render)
{
    int renderBitrate = parsed.Bitrate ?? ExportFormats.DefaultBitrateKbps;
    bool shouldSplit = outPath != "-"
                       && !string.IsNullOrWhiteSpace(request.Text)
                       && (parsed.SplitChapters || ChapterSplitter.ShouldAutoSplit(request.Text));
    if (shouldSplit)
    {
        var chapters = ChapterSplitter.Split(
            request.Text!,
            forceSplitOnHeadings: parsed.SplitChapters);
        if (chapters.Count > 1)
        {
            socket.Dispose();
            return StreamRunners.RunChapterRender(path, request, chapters, outPath, exportFormat, renderBitrate, precheckedFfmpeg);
        }
    }
}

socket.SendTimeout = 10_000;
if (verb is RequestVerb.Status or RequestVerb.Config or RequestVerb.Reload
    or RequestVerb.Stop or RequestVerb.Pause or RequestVerb.Resume or RequestVerb.PauseToggle
    or RequestVerb.Rate or RequestVerb.Voices or RequestVerb.Shutdown or RequestVerb.Shortcuts
    or RequestVerb.UpdateCheck or RequestVerb.Hygiene)
{
    socket.ReceiveTimeout = 30_000;
}

using (socket)
using (var stream = new NetworkStream(socket, ownsSocket: false))
using (var reader = new StreamReader(stream, Encoding.UTF8))
using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true })
{
    writer.WriteLine(Protocol.Encode(request));

    if (verb == RequestVerb.Benchmark) return StreamRunners.RunBenchmark(reader);
    if (verb is RequestVerb.VoiceInstall or RequestVerb.VoiceClone) return StreamRunners.RunVoiceInstall(reader);
    if (verb == RequestVerb.UpdateApply) return StreamRunners.RunUpdateApply(reader);
    if (verb == RequestVerb.Render)
    {
        int renderBitrate = parsed.Bitrate ?? ExportFormats.DefaultBitrateKbps;
        return StreamRunners.RunRender(reader, socket, outPath, exportFormat, parsed.Marks, precheckedFfmpeg, renderBitrate, out _);
    }
    if (verb == RequestVerb.Diagnostics && parsed.DiagnosticsBundle)
        return StreamRunners.RunDiagnosticsBundle(reader, writer, parsed.BundleOutPath);

    string? line = reader.ReadLine();
    if (line is null)
    {
        Console.Error.WriteLine("daemon closed the connection without replying");
        return 1;
    }

    var response = Protocol.TryDecode<Response>(line);
    if (response is null)
    {
        Console.Error.WriteLine($"unparseable reply: {line}");
        return 1;
    }
    if (!response.Ok)
    {
        Console.Error.WriteLine(response.Error ?? "failed");
        return 1;
    }

    if (response.Notice is { } notice) Console.Error.WriteLine(notice);

    switch (verb)
    {
        case RequestVerb.Status:
            Console.WriteLine(Protocol.Encode(response.Status));
            return 0;
        case RequestVerb.Config:
            Console.WriteLine(Protocol.Encode(response.Config));
            return 0;
        case RequestVerb.Diagnostics:
            if (response.Diagnostics is not { } diagnostics)
            {
                Console.Error.WriteLine("the daemon answered without diagnostics — is it an older build?");
                return 1;
            }
            if (asJson) Console.WriteLine(Protocol.Encode(diagnostics));
            else Console.Write(DiagnosticsFormat.Text(diagnostics, DateTime.UtcNow));
            return 0;
        case RequestVerb.Reload:
            Console.Error.WriteLine("reloaded");
            return 0;
        case RequestVerb.Shortcuts or RequestVerb.ShortcutsConfigure:
            if (response.Shortcuts is { } shortcutsPayload)
                Console.WriteLine(Protocol.Encode(shortcutsPayload));
            return 0;
        case RequestVerb.Voices:
            if (response.Voices is { } list) Formatters.PrintVoices(list);
            return 0;
        case RequestVerb.VoiceRemove:
            Console.Error.WriteLine(response.Voice?.Message ?? "removed");
            return 0;
        case RequestVerb.UpdateCheck:
            if (response.Update is not { } upd)
            {
                Console.Error.WriteLine("the daemon answered without update info — is it an older build?");
                return 1;
            }
            if (asJson) Console.WriteLine(Protocol.Encode(upd));
            else Formatters.PrintUpdateCheck(upd);
            return upd.Ok ? 0 : 1;
        case RequestVerb.Hygiene:
            if (response.Hygiene is not { } report)
            {
                Console.Error.WriteLine("the daemon answered without hygiene report — is it an older build?");
                return 1;
            }
            if (asJson) Console.WriteLine(Protocol.Encode(report));
            else Formatters.PrintHygiene(report);
            return 0;
        case RequestVerb.Shutdown:
            Console.Error.WriteLine("daemon stopped — the next hotkey press will start it again");
            return 0;
    }

    if (response.Action is { } taken)
        Console.Error.WriteLine(
            $"{verb.ToString().ToLowerInvariant()}: {taken.ToString().ToLowerInvariant()}");

    if (verb != RequestVerb.Subscribe) return 0;
    return StreamRunners.RunSubscribe(reader, socket, response.Status);
}
