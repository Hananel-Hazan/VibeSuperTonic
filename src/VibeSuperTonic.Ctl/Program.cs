using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using VibeSuperTonic.Core.Diagnostics;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.SpeechD;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Telemetry;

// vst-ctl — the stateless client. Connect, write one line, exit.
//
//   vst-ctl read                read the selection, interrupting anything playing
//   vst-ctl toggle              press: speak, or stop if already speaking
//   vst-ctl speak "some text"   speak this specific text
//   vst-ctl seek 42             re-read from character 42 of what is on screen
//   vst-ctl seek --sentence +1  next sentence (-1 previous)
//   vst-ctl stop | pause | resume | pausetoggle
//   vst-ctl rate +1 | -1 | reset   hotkey speed, one 10% step at a time
//   vst-ctl read --clipboard    read the clipboard instead of the selection
//   vst-ctl status              one JSON line
//   vst-ctl subscribe           stream events until interrupted
//   vst-ctl reload              re-read settings.json and pronunciations.json
//   vst-ctl config              where config was read from, and what it made of it
//   vst-ctl diagnostics         RTF, latency, underruns, memory, last error (--json for one line)
//   vst-ctl benchmark           measure this machine and record its thread count
//   vst-ctl render "text"       synthesise to a WAV on stdout, playing nothing
//   vst-ctl render "text" --out f.mp3   export a file (wav; mp3, aac, flac via ffmpeg)
//   vst-ctl voices              what is installed, and what the catalog offers
//   vst-ctl voice install ID    download a catalog voice and calibrate it
//   vst-ctl voice remove ID     delete an installed downloadable voice (Supertonic/Piper/Kokoro/Phonon/BlueTTS)
//   vst-ctl shutdown            stop the daemon; the next press starts it again
//
// It holds no state. The daemon decides what a toggle means, which is what
// makes the hotkey, the tray menu and D-Bus behave identically — and what lets
// this be a process whose whole job is one write.
//
// `benchmark` and `voice install` are the two verbs that read more than one
// reply: the daemon reports a row, or a byte count, at a time over tens of
// seconds. Both are here rather than in the app because they have to work over
// ssh, on a server, and before any window exists — and because the Tune and
// Voices tabs call these same verbs rather than having paths of their own.

// HOW LONG TO WAIT FOR A DAEMON WE JUST STARTED.
//
// This was a flat 5000 ms, and it was losing presses. Measured across 81 launches
// in a real install's log: p50 0.85 s, but every morning's first start re-execs
// for the CUDA provider pack and takes 4.07-4.67 s — nine of the 81 landed inside
// one second of the budget, on an operation observed to vary by 2.6 s between
// identical runs. When it blew, the client printed to a stderr the desktop
// shortcut discards, exited 1, and the press was simply lost; the daemon then
// finished starting, so the NEXT press worked. That is a hotkey that "sometimes
// does nothing" with nothing anywhere recording it.
//
// The number was never the right lever. What the client actually wants to know is
// "is the thing I started still coming?", so it now waits WHILE THE PROCESS IS
// ALIVE and gives up early when it dies — a crash is reported in about a second
// instead of after five, and a slow honest start is waited out instead of being
// abandoned 300 ms short.
const int AutoStartCeilingMs = 30000;

// How long to keep trying after the process we started has exited. It is not
// necessarily a failure: a daemon is free to fork and let its parent go, and
// giving up the instant the parent exits would break that arrangement for a
// saving of one second.
const int AfterExitGraceMs = 1500;

var parsed = CtlArgs.Parse(args);
switch (parsed.Outcome)
{
    case CtlOutcome.Usage:
        PrintUsage();
        return 2;
    case CtlOutcome.Help:
        PrintUsage();
        return 0;
    case CtlOutcome.Error:
        // An unknown option, a bad value or a missing verb is refused with a
        // message and exit 2 (never an exception: out of NativeAOT that is
        // SIGABRT). The parser is Core/Ipc/CtlArgs.cs, where it is tested.
        Console.Error.WriteLine(parsed.Error);
        if (parsed.ShowUsage) PrintUsage();
        return 2;
}

// Answered before the verb check, because they are questions about this binary
// rather than requests to the daemon. build/pack-tar.sh runs --version on the
// SHIPPED ELF and refuses an archive whose three binaries disagree.
if (parsed.Outcome == CtlOutcome.Version)
{
    Console.WriteLine(AppVersion.Current());
    return 0;
}

// Which formats `render --out` can write here, and with which ffmpeg.
// pack-snap.sh and pack-flatpak.sh ask it INSIDE the sandbox. Exit 0 only when
// every format is available.
if (parsed.Outcome == CtlOutcome.ExportFormats)
{
    FfmpegTools? tools = FfmpegDetector.Detect();
    string? bundled = FfmpegDetector.BundledPath();
    string which = tools is null ? "none" : tools.Path == bundled ? $"{tools.Path} (bundled)" : tools.Path;
    Console.WriteLine($"ffmpeg: {which}");
    int unavailable = 0;
    foreach (ExportFormat f in Enum.GetValues<ExportFormat>())
    {
        if (FfmpegTools.Unavailable(f, tools, bundled) is { } why)
        {
            Console.WriteLine($"{ExportFormats.ShortName(f)}: no. {why}");
            unavailable++;
        }
        else
        {
            Console.WriteLine(f == ExportFormat.Wav
                ? "WAV: yes"
                : $"{ExportFormats.ShortName(f)}: yes ({tools!.EncoderFor(f)})");
        }
    }
    return unavailable == 0 ? 0 : 1;
}

bool noStart = parsed.NoStart;
bool asJson = parsed.AsJson;
bool withText = parsed.WithText;
bool force = parsed.Force;
bool acceptLicence = parsed.AcceptLicence;
string? voice = parsed.Voice;
string? language = parsed.Language;
int? rate = parsed.Rate;
int? volume = parsed.Volume;
int? pitch = parsed.Pitch;
bool? trimLeadingSilence = parsed.TrimLeadingSilence;
bool marks = parsed.Marks;
bool textFromStdin = parsed.TextFromStdin;
string outPath = parsed.OutPath;
ExportFormat? exportFormat = parsed.ExportFormat;
string[] positional = parsed.Positional;
string? voiceSubject = parsed.VoiceSubject;
RequestVerb verb = parsed.Verb;
int? seekOffset = parsed.SeekOffset;

const int MaxStdinChars = 16 * 1024 * 1024;
string? stdinText = null;
if (textFromStdin)
{
    // UTF-8 whatever the locale, no BOM sniffing, and bounded to the daemon's
    // 16 MB request limit so huge piped input fails cleanly instead of OOMing.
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

var request = new Request
{
    Verb = verb,
    Text = verb is RequestVerb.Seek or RequestVerb.Rate
        ? null
        // The only meaning diagnostics gives its text field; see Protocol.DiagnosticsSnippet.
        : verb == RequestVerb.Diagnostics
            ? (withText ? Protocol.DiagnosticsSnippet : null)
        : verb == RequestVerb.VoiceClone && positional.Length > 1
            ? Path.GetFullPath(string.Join(' ', positional.Skip(1)))
        : textFromStdin ? stdinText
        : positional.Length > 1 ? string.Join(' ', positional.Skip(1)) : null,

    Offset = seekOffset,
    Sentences = parsed.SeekSentences,
    RateSteps = parsed.RateSteps,
    RateAbsolute = parsed.RateSteps is not null && parsed.RateAbsolute ? true : null,
    Clipboard = parsed.FromClipboard ? true : null,

    // Which voice, and therefore which ENGINE: the daemon routes to Piper
    // exactly when the id names an installed Piper voice, so this one flag is
    // how a person asks for the other engine. Null means the daemon's default.
    // For `voice install|remove` it is the SUBJECT rather than the voice to
    // speak with, which is the same field carrying the same kind of value.
    Voice = voiceSubject ?? voice,

    // Supertonic's language for this utterance. Null leaves the daemon's
    // configured one alone, which is every caller but the speechd module.
    Language = language,

    // The screen reader's rate for this utterance, and only for `render`. Null
    // is "as configured", which is every caller but the speechd module.
    Rate = rate,

    // The screen reader's volume, and the opt-in for bookmark positions. Both
    // `render` only, and both null otherwise so neither can acquire a second
    // meaning on another verb.
    Volume = verb == RequestVerb.Render ? volume : null,
    Pitch = verb == RequestVerb.Render ? pitch : null,
    TrimLeadingSilence = verb == RequestVerb.Render ? trimLeadingSilence : null,
    Marks = verb == RequestVerb.Render && marks ? true : null,
    ClientKind = verb == RequestVerb.Render
                 && Environment.GetEnvironmentVariable("VST_CLIENT") is { Length: > 0 } clientKind
        ? clientKind.Trim()
        : null,

    // The session travels with the request, because the daemon may not have one.
    // This process was started by the keybinding, the tray or a shell — all
    // inside the X session — while the daemon could have been started by
    // systemd --user or by a shell that had no $DISPLAY, and a process's
    // environment cannot change afterwards. Phase 4 reads PRIMARY from this.
    //
    // EXCEPT from the host into a Flatpak. The sandbox renames the display — the
    // host's :0 is :99 inside, with only that socket mounted — so the host's
    // name would make an X11 daemon open a display that does not exist in its
    // sandbox and read nothing. Sent as null, the daemon uses its own $DISPLAY,
    // which flatpak set correctly when it started it.
    Display = verb is RequestVerb.Toggle or RequestVerb.Read && FlatpakPeer.Current is not { Inside: false }
        ? Environment.GetEnvironmentVariable("DISPLAY")
        : null,

    // Beside DISPLAY, under the same rule: the X server's key changes at every
    // login, and a daemon that outlived one would open the tray's window with a
    // key file that no longer exists (ClientDisplay in Core).
    XAuthority = verb is RequestVerb.Toggle or RequestVerb.Read && FlatpakPeer.Current is not { Inside: false }
        ? Environment.GetEnvironmentVariable("XAUTHORITY")
        : null,

    // Only benchmark, voice remove, and update verbs read Force.
    Force = verb is RequestVerb.Benchmark or RequestVerb.VoiceRemove
                    or RequestVerb.UpdateCheck or RequestVerb.UpdateApply && force ? true : null,

    // Only voice install / voice clone / update apply read AcceptLicence.
    AcceptLicence = verb is RequestVerb.VoiceInstall or RequestVerb.VoiceClone
                            or RequestVerb.UpdateApply && acceptLicence ? true : null,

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

Socket? socket = Connect(path);
if (socket is null)
{
    // Asking a daemon how it is doing is not a reason to start one: the model
    // load would be the first thing it reported, and "nothing is running" is the
    // useful answer. Exit 1 so a script can tell.
    if (verb == RequestVerb.Diagnostics)
    {
        Console.Error.WriteLine($"no daemon listening on {path}");
        return 1;
    }

    // Starting a daemon in order to stop it is absurd, and "there is no daemon"
    // is the state the caller asked for — so this is a success, not an error.
    // Reporting it as a failure would make `benchmark && shutdown` fail on the
    // machine where it had the least to do.
    if (verb == RequestVerb.Shutdown)
    {
        Console.Error.WriteLine("no daemon running");
        return 0;
    }

    // R-5: a hotkey with a dead daemon is silence. Autostart may not have fired,
    // or the daemon may have crashed; either way the user pressed a key and is
    // owed something. Starting it here costs a cold load — slow, but audibly
    // *something* — against a key that does nothing at all and teaches the user
    // the feature is broken.
    if (noStart)
    {
        Console.Error.WriteLine($"no daemon listening on {path}");
        return 1;
    }

    if (!TryStartDaemon(out string startError, out string? startedFrom, out var started))
    {
        Console.Error.WriteLine($"no daemon listening on {path} and could not start one: {startError}");
        return 1;
    }

    using var startedProcess = started;
    socket = WaitForDaemon(path, startedProcess, out string waitOutcome);
    if (socket is null)
    {
        Console.Error.WriteLine($"started a daemon but it never accepted a connection: {waitOutcome}");

        // The AppImage case has one failure this sentence cannot name, and it is
        // the one a user cannot diagnose: no FUSE means the image never mounted,
        // so nothing inside it ran at all. See AppImageStartHint.
        if (startedFrom is { } image) Console.Error.WriteLine(AppImageStartHint(image));
        return 1;
    }
}

// Check multi-chapter splitting BEFORE sending the full-text request so we
// never waste a daemon render or shut down an in-flight connection.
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
            return RunChapterRender(path, request, chapters, outPath, exportFormat, renderBitrate, precheckedFfmpeg);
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

    // The one verb whose reply is a stream of replies. Handled before the
    // single-line path below rather than inside it, because "read exactly one
    // line" is the contract every other verb depends on and is worth leaving
    // undisturbed.
    if (verb == RequestVerb.Benchmark) return RunBenchmark(reader);

    // The second streaming verb (install + offline voice clone), and it reads
    // by the same rule: lines until one arrives without a progress field.
    if (verb is RequestVerb.VoiceInstall or RequestVerb.VoiceClone) return RunVoiceInstall(reader);
    if (verb == RequestVerb.UpdateApply) return RunUpdateApply(reader);

    // The third, and the only one whose payload is bytes rather than text.
    if (verb == RequestVerb.Render)
    {
        int renderBitrate = parsed.Bitrate ?? ExportFormats.DefaultBitrateKbps;
        return RunRender(reader, socket, outPath, exportFormat, marks, precheckedFfmpeg, renderBitrate, out _);
    }

    if (verb == RequestVerb.Diagnostics && parsed.DiagnosticsBundle)
    {
        return RunDiagnosticsBundle(reader, writer, parsed.BundleOutPath);
    }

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

    // Succeeded, with something worth saying — a selection truncated at the
    // R-9 cap is the only case so far. stderr, not stdout, so `vst-ctl status`
    // stays a clean JSON line for jq.
    if (response.Notice is { } notice) Console.Error.WriteLine(notice);

    if (verb == RequestVerb.Status)
    {
        Console.WriteLine(Protocol.Encode(response.Status));
        return 0;
    }

    // Same shape as status: one JSON line on stdout for jq. This is the verb
    // someone runs when a portable folder is not behaving -- "which data
    // directory is this instance actually using" -- so it has to be the easy
    // thing to read.
    if (verb == RequestVerb.Config)
    {
        Console.WriteLine(Protocol.Encode(response.Config));
        return 0;
    }

    if (verb == RequestVerb.Diagnostics)
    {
        if (response.Diagnostics is not { } diagnostics)
        {
            Console.Error.WriteLine("the daemon answered without diagnostics — is it an older build?");
            return 1;
        }

        if (asJson) Console.WriteLine(Protocol.Encode(diagnostics));
        else Console.Write(DiagnosticsFormat.Text(diagnostics, DateTime.UtcNow));
        return 0;
    }

    if (verb == RequestVerb.Reload)
    {
        Console.Error.WriteLine("reloaded");
        return 0;
    }

    if (verb is RequestVerb.Shortcuts or RequestVerb.ShortcutsConfigure)
    {
        if (response.Shortcuts is { } shortcutsPayload)
            Console.WriteLine(Protocol.Encode(shortcutsPayload));
        return 0;
    }

    if (verb == RequestVerb.Voices)
    {
        if (response.Voices is { } list) PrintVoices(list);
        return 0;
    }

    if (verb == RequestVerb.VoiceRemove)
    {
        Console.Error.WriteLine(response.Voice?.Message ?? "removed");
        return 0;
    }

    if (verb == RequestVerb.UpdateCheck)
    {
        if (response.Update is not { } upd)
        {
            Console.Error.WriteLine("the daemon answered without update info — is it an older build?");
            return 1;
        }
        if (asJson) Console.WriteLine(Protocol.Encode(upd));
        else PrintUpdateCheck(upd);
        return upd.Ok ? 0 : 1;
    }

    if (verb == RequestVerb.Hygiene)
    {
        if (response.Hygiene is not { } report)
        {
            Console.Error.WriteLine("the daemon answered without hygiene report — is it an older build?");
            return 1;
        }
        if (asJson) Console.WriteLine(Protocol.Encode(report));
        else PrintHygiene(report);
        return 0;
    }

    if (verb == RequestVerb.Shutdown)
    {
        // Says what happens next, because "stopped" on its own invites the
        // conclusion that the hotkey is now dead. It is not: the next press
        // starts a fresh daemon (R-5), and the only cost is the model load.
        Console.Error.WriteLine("daemon stopped — the next hotkey press will start it again");
        return 0;
    }

    // A debounced press is a success that does nothing. Saying so on stderr
    // keeps stdout clean for scripts while making "the key sometimes does
    // nothing" diagnosable instead of mysterious.
    // Labelled with the verb the user actually sent: a `read` reply saying
    // "toggle:" is a small lie that costs someone ten minutes one day.
    if (response.Action is { } taken)
        Console.Error.WriteLine(
            $"{verb.ToString().ToLowerInvariant()}: {taken.ToString().ToLowerInvariant()}");

    if (verb != RequestVerb.Subscribe) return 0;

    // The snapshot is the first line of the stream, not a separate thing to ask
    // for. A subscriber that arrives mid-read needs the text and position before
    // the events mean anything — a WordBoundary at offset 46 is unusable without
    // knowing what it indexes into — and fetching it with a second round trip
    // would miss every event in between.
    if (response.Status is { } snapshot) Console.WriteLine(Protocol.Encode(snapshot));

    // The connection now belongs to the event stream. One JSON object per line,
    // flushed as it arrives, so `vst-ctl subscribe | jq` works the way anyone
    // would expect it to.
    // Shut the socket down on Ctrl+C or SIGTERM: ReadLine() below blocks and
    // never looks at a token, so with an idle daemon a flag would go unnoticed
    // until the next event (item 20). RunRender does the same.
    int interrupted = 0;
    void Interrupt()
    {
        Volatile.Write(ref interrupted, 1);
        try { socket.Shutdown(SocketShutdown.Both); }
        catch (SocketException) { /* already gone */ }
        catch (ObjectDisposedException) { /* already gone */ }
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
            if (evt is null) break;              // daemon went away, or we shut down
            Console.WriteLine(evt);
        }
    }
    catch (IOException) { /* daemon went away mid-line, or the shutdown above */ }

    return 0;
}

// ---------------------------------------------------------------------- helpers

/// <summary>
/// What this program accepts. Printed on <c>--help</c>, on no arguments at all,
/// and on options with no verb behind them — the three ways of arriving here
/// without having said what to do.
/// </summary>
static void PrintUsage() =>
    Console.WriteLine("""
        vst-ctl <verb> [text]

          read         read the selection, interrupting anything playing
          read --clipboard   read the clipboard instead of the selection
          toggle       speak the selection, or stop if already speaking
          speak TEXT   speak TEXT
          seek N       start again from character N of the current text
          seek --sentence +1   skip to the next sentence (-1 the previous,
                       0 the start of the one being heard)
          stop         stop speaking
          pause        stop feeding the device; buffered audio plays out
          resume       continue
          pausetoggle  pause if speaking, resume if paused
          rate +1      speak faster by one step of 10% (-1 slower, a bare N sets
                       the step, `rate reset` goes back to settings.json's speed).
                       Held by the daemon until it stops; a reading in progress
                       restarts from the current word
          status       print the daemon's state as one JSON line
          subscribe    print the event stream until interrupted
          reload       re-read settings.json and pronunciations.json
          config       print the effective configuration and its paths
          diagnostics  what the daemon has measured: RTF, pipeline latency,
                       underruns, memory, last error. A table; --json for one line
          benchmark    measure this machine's best thread count and record it
          voices       list installed voices and what the catalog offers
          voice install ID   download a catalog voice (Supertonic, Piper, Kokoro, Phonon, or BlueTTS;
                             `bluetts:hebrew` installs optional RenikudPlus Hebrew G2P)
          voice clone NAME WAV
                             clone a local 8–10 s WAV clip into a local BlueTTS voice
          voice remove ID    delete an installed Supertonic, Piper, Kokoro, Phonon, or BlueTTS voice
          update check       check GitHub Releases for a newer version (--force refreshes cache)
          update apply       download, verify, and apply a newer AppImage release
          hygiene            clean up old caches, stale backups, and temporary files (--dry-run previews)
          shutdown     stop the daemon; the next hotkey press starts it again

        Options:
          --voice ID   (`--voice=ID` works too, for every option with a value)
                       speak with this voice — a Supertonic style (M1) or an
                       installed Piper/Kokoro/Phonon/BlueTTS voice (e.g. kokoro:af_heart,
                       phonon:ada, bluetts:adam, en_US-lessac-medium), which also chooses
                       the engine
          --language C speak Supertonic or BlueTTS in this language (e.g. he, en, de, fr, es, it, ru);
                       fixed-language voices (Piper, Kokoro, Phonon) use their own trained language
          --rate N     render at a speech-dispatcher rate, -100..100, adjusting
                       whatever settings.json asks for. `render` only; 0 changes
                       nothing. This is what carries a screen reader's speed.
          --out PATH   `render` only: write a file instead of stdout. The file
                       appears whole or not at all (written beside it, then
                       renamed), so a cancel or a crash leaves nothing behind.
          --format F   `render --out` only: wav, mp3, aac or flac. Defaults to the
                       file's extension, then WAV. mp3/aac/flac are encoded by the
                       system's ffmpeg (a snap or Flatpak carries its own);
                       without one the command says how to get it.
          --bitrate N  `render --out` only: MP3/AAC bitrate in kbit/s (64, 96, 128,
                       192, 256 or 320; default 128).
          --split-chapters
                       `render --out` only: split long text on # headings, ---
                       dividers, and blank lines into numbered chapter files.
          --bundle [PATH]
                       `diagnostics` only: write a text-redacted diagnostics ZIP
                       bundle (versions, settings, benchmark, logs, status).
          --export-formats
                       say which formats `render --out` can write here, and with
                       which ffmpeg; exit 1 if any cannot. Needs no daemon.
          --json       `diagnostics` as one JSON line instead of a table
          --text       `diagnostics` includes a truncated snippet of the text being
                       read. Off by default: this is what gets pasted into reports
          --volume N   render at a speech-dispatcher volume, -100..100, as a gain
                       on top of the configured trim. `render` only; 0 changes
                       nothing, -100 is silence.
          --pitch N    render at a speech-dispatcher pitch, -100..100 (±6 semitones
                       on top of settings.json's PitchSemitones). `render` only;
                       0 changes nothing.
          --marks      with an SSML document, report each <mark> on stderr as
                       `@vst-mark <sample> <percent-encoded-name>`. `render` only.
          --text-stdin (or --stdin) read the text from stdin, to its end, instead of the
                       arguments. `render` and `speak` only; no length limit.
          --           end of options: everything after it is text, even
                       `vst-ctl render -- --version`
          --no-start  fail instead of starting a daemon that is not running
          --force      benchmark even on a busy machine (the result is worth less);
                       also removes a voice that is the configured default
          --accept-licence
                       accept the voice's own licence terms, which `voice install`
                       requires. Each voice carries its own — some are
                       NON-COMMERCIAL — and the refusal names them. (-y, --yes)
        """);

/// <summary>
/// Read the sweep: a row at a time on stderr, then the table and the verdict,
/// with the profile itself as one JSON line on stdout.
///
/// <para>Same split as <c>status</c> and <c>config</c> — stdout stays clean for
/// <c>jq</c>, everything a person reads goes to stderr. Here that split earns
/// more than consistency: the sweep takes the better part of a minute, and a
/// terminal printing nothing for that long is indistinguishable from one that
/// has hung.</para>
/// </summary>
static int RunBenchmark(StreamReader reader)
{
    while (true)
    {
        string? line = reader.ReadLine();
        if (line is null)
        {
            Console.Error.WriteLine("the daemon closed the connection mid-benchmark");
            return 1;
        }

        var reply = Protocol.TryDecode<Response>(line);
        if (reply is null)
        {
            Console.Error.WriteLine($"unparseable reply: {line}");
            return 1;
        }

        if (!reply.Ok)
        {
            Console.Error.WriteLine(reply.Error ?? "benchmark failed");
            return 1;
        }

        if (reply.Progress is { } progress)
        {
            var row = progress.Row;
            Console.Error.WriteLine(row.Failed
                ? $"  [{progress.Index}/{progress.Total}] {row.Label,-4} failed: {row.Error}"
                : $"  [{progress.Index}/{progress.Total}] {row.Label,-4} " +
                  $"{row.MedianWallMs / 1000.0,6:F2} s   RTF {row.Rtf,5:F3}   {row.AvgCores,4:F1} cores");
            continue;
        }

        if (reply.Benchmark is not { } result)
        {
            Console.Error.WriteLine("the daemon ended the benchmark without a result");
            return 1;
        }

        PrintTable(result);
        Console.WriteLine(Protocol.Encode(result.Profile));
        return 0;
    }
}

static void PrintTable(BenchmarkPayload result)
{
    var profile = result.Profile;

    bool showSteps = string.IsNullOrEmpty(profile.Machine.Engine)
        || (EngineCapabilities.TryParseEngine(profile.Machine.Engine, out var benchEngine)
            && EngineCapabilities.For(benchEngine).SupportsDiffusionSteps);
    string enginePart = !string.IsNullOrEmpty(profile.Machine.Engine)
        ? !string.IsNullOrEmpty(profile.Machine.Precision)
            ? $" · {profile.Machine.Engine} ({profile.Machine.Precision})"
            : $" · {profile.Machine.Engine}"
        : "";
    string stepsPart = showSteps ? $" · TotalStep {profile.Machine.TotalStep}" : "";

    Console.Error.WriteLine();
    Console.Error.WriteLine($"  {profile.Machine.Cpu} · {profile.Machine.LogicalProcessors} logical processors" +
                            $"{enginePart}{stepsPart} · {profile.Machine.PowerState}");
    Console.Error.WriteLine();
    Console.Error.WriteLine("  threads   median      RTF   cores   core-s");

    foreach (var row in profile.Table)
    {
        if (row.Failed)
        {
            Console.Error.WriteLine($"  {row.Label,-7}   (failed)");
            continue;
        }

        // The winner is marked in the table rather than only announced below it:
        // the reason the whole table is printed is so the pick can be argued
        // with, and that needs the pick visible in its own row.
        bool won = row.Threads == profile.Threads && row.Provider == profile.Provider;
        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  {row.Label,-7} {row.MedianWallMs / 1000.0,7:F2} s  {row.Rtf,5:F3}  {row.AvgCores,6:F1}  {row.CoreSeconds,7:F1}{(won ? "   <- picked" : "")}"));
    }

    Console.Error.WriteLine();
    Console.Error.WriteLine(
        $"  picked {(profile.Threads == CpuBudget.Auto ? "auto" : profile.Threads + " threads")} " +
        $"({profile.Provider}), from {profile.SampleSeconds:F1} s of audio per run");

    if (result.Saved) Console.Error.WriteLine($"  saved to {result.Path}");
    if (result.AppliesNow) Console.Error.WriteLine("  in force now");

    foreach (string note in result.Notes) Console.Error.WriteLine($"  note: {note}");
    Console.Error.WriteLine();
}

/// <summary>
/// Connect, or return null to mean "there is genuinely no daemon there".
///
/// <para>The distinction matters more than it looks. Returning null is what
/// makes the caller start a daemon (R-5), so treating every failure as "nothing
/// is listening" turns a busy daemon into a second daemon — and the second one
/// would go on to unlink the first one's socket. A unix socket with a full
/// accept queue fails connect() with EAGAIN immediately rather than waiting,
/// and under stress that was 158 failures in 400 calls, so this is a transient
/// worth riding out rather than an absence worth acting on.</para>
/// </summary>
static Socket? Connect(string path)
{
    // An abstract name (a snap's) is not a file, so there is nothing to look
    // for: a connect that nobody answers is ECONNREFUSED, handled below.
    if (!Protocol.IsAbstract(path) && !File.Exists(path)) return null;

    // Short and bounded: this sits in front of every hotkey press, so the
    // budget here is tens of milliseconds, not seconds. Only reached at all
    // when the daemon is too busy to accept.
    const int TransientRetries = 5;

    for (int attempt = 0; ; attempt++)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(Protocol.EndPoint(path));
            return socket;
        }
        catch (SocketException ex)
        {
            socket.Dispose();

            // Nobody is listening: the file outlived the daemon — a crash, or a
            // kill -9. The daemon clears it on its next start. This is the one
            // error that means "start one".
            if (ex.SocketErrorCode == SocketError.ConnectionRefused) return null;

            // Busy, not absent. Back off briefly and ask again.
            if (attempt >= TransientRetries) return null;
            Thread.Sleep(10 * (attempt + 1));
        }
    }
}

/// <summary>
/// Wait for the daemon we just started to accept a connection.
///
/// <para><b>Bounded by the process, not by a stopwatch.</b> See
/// <c>AutoStartCeilingMs</c> for the presses the old flat budget lost. Polling
/// the socket is unchanged; what is new is that the wait ends for a REASON — the
/// daemon answered, the daemon died, or it is still not listening after the
/// ceiling — and the reason is reported instead of a bare number.</para>
/// </summary>
static Socket? WaitForDaemon(string path, Process? started, out string outcome)
{
    long begin = Environment.TickCount64;
    long ceiling = begin + AutoStartCeilingMs;
    long? exitedAt = null;

    while (true)
    {
        if (Connect(path) is { } socket) { outcome = ""; return socket; }

        long now = Environment.TickCount64;

        // It died. Say so quickly rather than sitting out the ceiling: a daemon
        // that cannot start is a different problem from one that is slow, and the
        // sentence a user needs is different too.
        if (started is not null && started.HasExited)
        {
            exitedAt ??= now;
            if (now - exitedAt.Value >= AfterExitGraceMs)
            {
                outcome = $"it exited with code {started.ExitCode} after " +
                          $"{(exitedAt.Value - begin) / 1000.0:0.0} s without listening on {path}";
                return null;
            }
        }

        if (now >= ceiling)
        {
            outcome = $"still not listening on {path} after {AutoStartCeilingMs / 1000} s";
            return null;
        }

        Thread.Sleep(50);
    }
}

/// <summary>
/// One absolute path, written by <c>&lt;AppImage&gt; bind</c> beside this binary.
/// Absent for a tarball install, which is the common case and needs nothing.
/// </summary>
static string SidecarPath() => Path.Combine(AppContext.BaseDirectory, "vst-ctl.appimage");

static string? ReadAppImageSidecar()
{
    try
    {
        string path = SidecarPath();
        if (!File.Exists(path)) return null;
        string value = File.ReadAllText(path).Trim();
        return value.Length > 0 ? value : null;
    }
    catch { return null; }
}

/// <summary>
/// Why an AppImage-hosted daemon might have gone nowhere, in the one case the
/// generic message cannot name.
///
/// <para>Without <c>/dev/fuse</c> the image never mounts, so <c>AppRun</c> never
/// runs and neither does anything inside it — <c>Process.Start</c> still
/// succeeds, the child exits immediately, and all this process can honestly say
/// is that nothing connected. A hotkey press has no terminal to print any of
/// this to, which is why the sentence has to be worth reading when someone
/// finally runs the verb by hand.</para>
/// </summary>
static string AppImageStartHint(string image)
{
    if (File.Exists("/dev/fuse"))
        return $"The daemon is started from {image}. Run `{image} daemon` in a terminal to see why it stopped.";

    return $"/dev/fuse is not present, so {image} cannot be mounted and nothing inside it can run.\n" +
           "Install FUSE — libfuse2 on Debian and Ubuntu — or start the daemon once with:\n" +
           $"    {image} --appimage-extract-and-run daemon &\n" +
           "which unpacks to /tmp instead. That is four times slower to start and leaves\n" +
           "about 125 MB there, so it is a way through rather than a way to live.";
}

/// <param name="startedFrom">
/// The AppImage the daemon was launched from, or null for an ordinary install.
/// Carried out so the caller can say something useful when nothing connects.
/// </param>
static bool TryStartDaemon(out string error, out string? startedFrom, out Process? started)
{
    startedFrom = null;
    started = null;
    // Three places, in order of how specific they are.
    //
    //   1. $VST_DAEMON, which is a person overriding everything.
    //   2. An AppImage recorded beside this binary. This client was copied out
    //      of an image to ~/.local/bin so the hotkey would not pay a squashfs
    //      mount per press, which means there is no vibesupertonicd next to it —
    //      and starting one on the first press is R-5, the rule that keeps a
    //      hotkey from silently doing nothing.
    //   3. Next to this executable, which is what the tarball ships.
    string exe = Environment.GetEnvironmentVariable("VST_DAEMON") ?? "";
    string? appImage = exe.Length == 0 ? ReadAppImageSidecar() : null;
    var arguments = new List<string>();

    if (exe.Length == 0 && appImage is not null)
    {
        exe = appImage;
        startedFrom = appImage;
        arguments.Add("daemon");
    }
    else if (exe.Length == 0)
    {
        exe = Path.Combine(AppContext.BaseDirectory, "vibesupertonicd");
    }

    if (!File.Exists(exe))
    {
        // The sidecar case gets its own sentence: the file it names has been
        // moved or deleted since the hotkeys were bound, and re-binding is the
        // fix. "vibesupertonicd not found" would send the user looking for a
        // binary that was never supposed to be there.
        error = appImage is not null
            ? $"{exe} is recorded in {SidecarPath()} but is not there any more — " +
              "the AppImage was moved or deleted. Run `<AppImage> bind` again from where it is now."
            : $"{exe} not found (set VST_DAEMON to override)";
        return false;
    }

    // A Flatpak install cannot start the daemon as a plain child: the child
    // would die with this process's sandbox, which for a hotkey press is a few
    // milliseconds from now. DaemonLaunch says how instead. Not for an override
    // or an AppImage, which name exactly what to run.
    bool named = Environment.GetEnvironmentVariable("VST_DAEMON") is { Length: > 0 } || appImage is not null;
    var (fileName, launchArguments) = named
        ? (exe, (IReadOnlyList<string>)arguments)
        : DaemonLaunch.Plan(exe, arguments, FlatpakPeer.Current);

    try
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            // The daemon outlives this process, so its output cannot go to a
            // terminal that is about to disappear. Discarded rather than
            // captured: a client that held the pipe would keep the daemon's
            // stderr blocked once the buffer filled, which is a hang hours
            // later with no apparent cause.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (string argument in launchArguments) psi.ArgumentList.Add(argument);

        var proc = Process.Start(psi);
        if (proc is null) { error = "Process.Start returned null"; return false; }
        started = proc;

        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, _) => { };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        error = "";
        return true;
    }
    catch (Exception ex)
    {
        error = $"{ex.GetType().Name}: {ex.Message}";
        return false;
    }
}

/// <summary>
/// Print the voice list for a person: what is installed, then what the catalog
/// offers, grouped by language.
///
/// <para>Not JSON on stdout, unlike <c>status</c> and <c>config</c>. Those two
/// exist to be piped into <c>jq</c> when something is misbehaving; this one is a
/// menu, and 43 catalog entries as one JSON line is not a menu. Anyone scripting
/// against it can send the verb themselves — the wire format is the same
/// one-object-per-line it has always been.</para>
/// </summary>
static void PrintVoices(VoicesPayload list)
{
    Console.WriteLine("INSTALLED");
    if (list.Installed.Count == 0)
    {
        Console.WriteLine("  (none — no models found)");
    }
    else
    {
        foreach (var v in list.Installed)
        {
            var desc = EngineCapabilities.For(v.Engine);
            var bits = new List<string> { v.Engine };
            if (v.Quality is { } q) bits.Add(q);
            if (v.Language is { } lang) bits.Add(lang);
            if (v.SampleRate is { } rate) bits.Add($"{rate / 1000} kHz");
            if (v.Bytes is > 0) bits.Add(FormatSize(v.Bytes.Value));
            if (v.EstimatedRamMb is > 0) bits.Add($"~{v.EstimatedRamMb} MB RAM");
            if (v.Licence is { } lic) bits.Add(lic);
            // "styles" for Supertonic and "speakers" for multi-speaker voices, because they are
            // not the same thing: a style is a separate voice file, a speaker is
            // a sid inside one graph.
            if (v.Speakers is > 1)
                bits.Add($"{v.Speakers} {(desc.ExpandsStylesAsVoices ? "styles" : "speakers")}");

            // Uncalibrated is worth a mark rather than a footnote: until the
            // curve is measured a requested rate is served by the reciprocal and
            // can be 20% out, which is audible and otherwise unexplained.
            if (v.Calibrated == false) bits.Add("not yet calibrated");

            Console.WriteLine($"  {(v.IsDefault ? "*" : " ")} {v.Id,-38} {string.Join(" · ", bits)}");
        }
    }

    if (list.Available.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine($"AVAILABLE ({list.Available.Count}" +
                          (list.CatalogRevision is { } rev ? $", pinned to {rev}" : "") + ")");

        foreach (var group in list.Available
                     .GroupBy(v => v.Language ?? "")
                     .OrderBy(g => g.Key, StringComparer.CurrentCulture))
        {
            Console.WriteLine($"  {group.Key}");
            foreach (var v in group.OrderBy(v => v.Quality switch
                     {
                         "high" => 0, "medium" => 1, "low" => 2, _ => 3,
                     }))
            {
                string nc = v.LicenceClass == "nc" ? "  NON-COMMERCIAL" : "";
                string sizeStr = v.Bytes is > 0 ? FormatSize(v.Bytes.Value) : "";
                Console.WriteLine(
                    $"      {v.Id,-38} {v.Quality,-6} {v.SampleRate / 1000,2} kHz " +
                    $"{sizeStr,7}  {v.Licence}{nc}");
            }
        }
    }

    Console.WriteLine();
    Console.WriteLine($"store: {list.StoreRoot}");
    if (list.BlueTtsHebrewInstalled is not null || list.BlueTtsClonerInstalled is not null)
    {
        string he = list.BlueTtsHebrewInstalled == true ? "installed" : "not installed (`vst-ctl voice install bluetts:hebrew --accept-licence`)";
        string cl = list.BlueTtsClonerInstalled == true ? "installed" : "not installed (downloads on demand via `vst-ctl voice clone`)";
        Console.WriteLine($"bluetts packs: hebrew (RenikudPlus) {he}; voice cloner {cl}");
    }
    foreach (string note in list.Notes ?? Array.Empty<string>())
        Console.WriteLine($"note:  {note}");
}

/// <summary>
/// Read a render's replies and write a WAV.
///
/// <para>The loop itself is <see cref="RenderWav.Read"/>, in Core, because every
/// rule it enforces fails silently and none of them could be tested from here —
/// see that type. What is left in this file is the part that is genuinely about
/// a process: a socket, a destination, and a signal.</para>
///
/// <para><b>SIGTERM is a stop, not a failure.</b> Under route B the Speech
/// Dispatcher module runs this as a child process and terminates it when speechd
/// sends <c>STOP</c> — which Orca does on very nearly every keystroke. Left to
/// the default disposition the process is killed mid-write and speechd logs a
/// dead child every time; handled, the render stops, whatever was already
/// produced is flushed, and the exit is 0. docs/SPEECHD-PLAN.md, S1.</para>
/// </summary>
static int RunRender(
    StreamReader reader, Socket socket, string outPath, ExportFormat? format, bool reportMarks,
    FfmpegTools? precheckedFfmpeg, int bitrateKbps, out bool cancelled)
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
    {
        output = Console.OpenStandardOutput();
    }

    using var _ = output;

    int stopping = 0;

    void Stop()
    {
        Volatile.Write(ref stopping, 1);
        try { socket.Shutdown(SocketShutdown.Both); }
        catch (SocketException) { /* already gone */ }
        catch (ObjectDisposedException) { /* already gone */ }
    }

    using var sigterm = PosixSignalRegistration.Create(
        PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; Stop(); });
    using var sigint = PosixSignalRegistration.Create(
        PosixSignal.SIGINT, ctx => { ctx.Cancel = true; Stop(); });

    string? ReadLine()
    {
        try { return reader.ReadLine(); }
        catch (IOException) { return null; }            // shut down under us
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

static int RunChapterRender(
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
        using var sock = Connect(socketPath);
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

static int RunDiagnosticsBundle(StreamReader reader, StreamWriter writer, string? outPath)
{
    string? diagLine = reader.ReadLine();
    var diagReply = diagLine is not null ? Protocol.TryDecode<Response>(diagLine) : null;
    if (diagReply is not { Ok: true })
    {
        Console.Error.WriteLine(diagReply?.Error ?? "diagnostics request failed");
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

        Console.WriteLine(Path.GetFullPath(target));
        Console.Error.WriteLine($"wrote {entries.Count} redacted diagnostic entries to {Path.GetFullPath(target)}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"could not write diagnostics bundle to {target}: {ex.Message}");
        return 1;
    }
}


/// <summary>
/// Read an install: a progress line as the bytes arrive, then the verdict.
///
/// <para>Same contract as the sweep — lines until one arrives without a progress
/// field — and the same stdout/stderr split, so the progress that would otherwise
/// fill a pipe stays on stderr. The bar is rewritten in place with a carriage
/// return when stderr is a terminal, and printed as ordinary lines when it is
/// not: a log file full of \r is worse than no bar at all.</para>
/// </summary>
static string FormatSize(long bytes) =>
    bytes >= 1024 * 1024
        ? $"{bytes / (1024 * 1024)} MB"
        : $"{Math.Max(1, (bytes + 512) / 1024)} KB";

static int RunVoiceInstall(StreamReader reader)
{
    bool tty = !Console.IsErrorRedirected;
    bool wroteBar = false;

    while (true)
    {
        string? line = reader.ReadLine();
        if (line is null)
        {
            Console.Error.WriteLine("the daemon closed the connection mid-install");
            return 1;
        }

        var reply = Protocol.TryDecode<Response>(line);
        if (reply is null)
        {
            Console.Error.WriteLine($"unparseable reply: {line}");
            return 1;
        }

        if (reply.VoiceProgress is { } p)
        {
            if (p.Message is { } message)
            {
                if (wroteBar) { Console.Error.WriteLine(); wroteBar = false; }
                Console.Error.WriteLine(message);
            }
            else if (p.BytesTotal > 0)
            {
                double pct = 100.0 * p.BytesReceived / p.BytesTotal;
                string bar = p.BytesTotal >= 1024 * 1024
                    ? $"  {p.File} {p.BytesReceived / (1024 * 1024),4}/{p.BytesTotal / (1024 * 1024)} MB  {pct,5:F1}%"
                    : $"  {p.File} {p.BytesReceived / 1024,4}/{Math.Max(1, (p.BytesTotal + 512) / 1024)} KB  {pct,5:F1}%";
                if (tty) { Console.Error.Write($"\r{bar}   "); wroteBar = true; }
                else Console.Error.WriteLine(bar);
            }
            continue;
        }

        if (wroteBar) Console.Error.WriteLine();

        if (!reply.Ok)
        {
            Console.Error.WriteLine(reply.Error ?? "install failed");
            return 1;
        }

        Console.Error.WriteLine(reply.Voice?.Message ?? "installed");
        if (reply.Notice is { } notice) Console.Error.WriteLine(notice);
        return 0;
    }
}

static int RunUpdateApply(StreamReader reader)
{
    bool tty = !Console.IsErrorRedirected;
    bool wroteBar = false;

    while (true)
    {
        string? line = reader.ReadLine();
        if (line is null)
        {
            Console.Error.WriteLine("the daemon closed the connection during update");
            return 1;
        }

        var reply = Protocol.TryDecode<Response>(line);
        if (reply is null)
        {
            Console.Error.WriteLine($"unparseable reply: {line}");
            return 1;
        }

        if (reply.UpdateProgress is { } p)
        {
            if (p.Message is { } message)
            {
                if (wroteBar) { Console.Error.WriteLine(); wroteBar = false; }
                Console.Error.WriteLine(message);
            }
            else if (p.BytesTotal > 0)
            {
                double pct = 100.0 * p.BytesReceived / p.BytesTotal;
                string bar = $"  {p.Stage} {p.BytesReceived / (1024 * 1024),4}/{Math.Max(1, p.BytesTotal / (1024 * 1024))} MB  {pct,5:F1}%";
                if (tty) { Console.Error.Write($"\r{bar}   "); wroteBar = true; }
                else Console.Error.WriteLine(bar);
            }
            continue;
        }

        if (wroteBar) Console.Error.WriteLine();

        if (!reply.Ok)
        {
            Console.Error.WriteLine(reply.Error ?? "update failed");
            return 1;
        }

        Console.Error.WriteLine(reply.Update?.StatusMessage ?? reply.Notice ?? "updated");
        return 0;
    }
}

static void PrintUpdateCheck(VibeSuperTonic.Core.Updates.UpdateCheckResult u)
{
    Console.WriteLine($"current    {u.CurrentVersion} ({u.InstallKind})");
    if (!string.IsNullOrWhiteSpace(u.LatestVersion))
        Console.WriteLine($"latest     {u.LatestVersion}{(u.Prerelease ? " (pre-release)" : "")}");
    if (!string.IsNullOrWhiteSpace(u.StatusMessage))
        Console.WriteLine($"status     {u.StatusMessage}");
    if (u.Asset is { } a)
        Console.WriteLine($"asset      {a.Name} ({FormatSize(a.Size)}, {(string.IsNullOrWhiteSpace(a.Sha256) ? "no sha256" : "sha256 verified")})");
    if (!string.IsNullOrWhiteSpace(u.ReleaseUrl))
        Console.WriteLine($"release    {u.ReleaseUrl}");
    if (!string.IsNullOrWhiteSpace(u.Error))
        Console.Error.WriteLine($"error: {u.Error}");
}

static void PrintHygiene(VibeSuperTonic.Core.Install.HygieneReport r)
{
    Console.WriteLine(r.Summary);
    foreach (var item in r.Items)
    {
        string tag = r.DryRun ? "would remove" : (item.Removed ? "removed" : "skipped");
        Console.WriteLine($"  [{tag}] {item.Path} ({FormatSize(item.Bytes)}) — {item.Reason}");
    }
}
