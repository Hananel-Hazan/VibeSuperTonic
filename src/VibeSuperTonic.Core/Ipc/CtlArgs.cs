using System.Globalization;
using VibeSuperTonic.Core.Export;

namespace VibeSuperTonic.Core.Ipc;

/// <summary>What <see cref="CtlArgs.Parse"/> decided the process should do.</summary>
public enum CtlOutcome
{
    /// <summary>Send <see cref="CtlArgs.Verb"/> to the daemon.</summary>
    Run,
    /// <summary>Print usage and exit 0 (<c>--help</c>).</summary>
    Help,
    /// <summary>Print usage and exit 2 (no arguments at all).</summary>
    Usage,
    /// <summary>Print this binary's version.</summary>
    Version,
    /// <summary>Report which export formats are available here.</summary>
    ExportFormats,
    /// <summary>Print <see cref="CtlArgs.Error"/> to stderr and exit 2.</summary>
    Error,
}

/// <summary>
/// vst-ctl's command line, parsed. It lives in Core rather than in the Ctl
/// program so the tests can reach it (review item 77): this is the first thing
/// the hotkey runs, and until now its parser could only be exercised by
/// starting the binary.
///
/// <para>Written for NativeAOT and a startup budget: no reflection, no regex,
/// one pass over the arguments. Verbs are matched by walking the enum's values
/// rather than <c>Enum.TryParse</c>, which would also accept "7" and
/// "Speak,Read" (item 68).</para>
///
/// <para>Every <c>--option</c> that is not listed here is an error (item 21);
/// before, <c>--voice=M4</c> was silently dropped and the default voice spoke.
/// An option that takes a value accepts <c>--opt value</c> and
/// <c>--opt=value</c>. A single-dash argument other than <c>-y</c> is text,
/// so a negative number or "-" is still readable.</para>
/// </summary>
public sealed class CtlArgs
{
    public CtlOutcome Outcome { get; private set; } = CtlOutcome.Run;
    public string? Error { get; private set; }
    /// <summary>With <see cref="CtlOutcome.Error"/>: also print the usage text.</summary>
    public bool ShowUsage { get; private set; }

    public bool NoStart { get; private set; }
    public bool AsJson { get; private set; }
    public bool WithText { get; private set; }
    public bool Force { get; private set; }
    public bool DryRun { get; private set; }
    public bool AcceptLicence { get; private set; }
    public bool Marks { get; private set; }
    /// <summary><c>--text-stdin</c> or its alias <c>--stdin</c>.</summary>
    public bool TextFromStdin { get; private set; }
    /// <summary><c>read --clipboard</c>: the clipboard instead of the selection (item 95).</summary>
    public bool FromClipboard { get; private set; }
    /// <summary><c>render --split-chapters</c>: split long text into numbered chapter files (#100).</summary>
    public bool SplitChapters { get; private set; }
    /// <summary><c>diagnostics --bundle</c>: write a text-redacted diagnostics ZIP bundle.</summary>
    public bool DiagnosticsBundle { get; private set; }
    /// <summary>Optional output path for <c>diagnostics --bundle=PATH</c>.</summary>
    public string? BundleOutPath { get; private set; }

    public string? Voice { get; private set; }
    public string? Language { get; private set; }
    public int? Rate { get; private set; }
    public int? Volume { get; private set; }
    public int? Pitch { get; private set; }
    public bool? TrimLeadingSilence { get; private set; }
    public int? Bitrate { get; private set; }
    public string OutPath { get; private set; } = "-";
    public ExportFormat? ExportFormat { get; private set; }

    public RequestVerb Verb { get; private set; }
    /// <summary>The subject of <c>voice install|remove</c>.</summary>
    public string? VoiceSubject { get; private set; }
    public int? SeekOffset { get; private set; }
    /// <summary><c>seek --sentence N</c>: sentences to skip, signed (item 93).</summary>
    public int? SeekSentences { get; private set; }
    /// <summary><c>rate +N|-N|N|reset</c>: the speed step (item 92).</summary>
    public int? RateSteps { get; private set; }
    /// <summary>With <see cref="RateSteps"/>: the number had no sign, so it is the new value.</summary>
    public bool RateAbsolute { get; private set; }
    /// <summary>The arguments that are not options; element 0 is the verb as typed.</summary>
    public string[] Positional { get; private set; } = [];

    private CtlArgs() { }

    private static CtlArgs Fail(string message, bool usage = false) =>
        new() { Outcome = CtlOutcome.Error, Error = message, ShowUsage = usage };

    public static CtlArgs Parse(string[] args)
    {
        if (args.Length == 0) return new CtlArgs { Outcome = CtlOutcome.Usage };
        if (args[0] is "--help" or "-h") return new CtlArgs { Outcome = CtlOutcome.Help };

        // `--` ends the options: everything after it is text, whatever it looks
        // like (text comes from whatever window has focus).
        int end = Array.IndexOf(args, "--");
        int optionCount = end >= 0 ? end : args.Length;

        // Questions about this binary, answered before anything else is judged.
        for (int i = 0; i < optionCount; i++)
        {
            if (args[i] is "--help" or "-h") return new CtlArgs { Outcome = CtlOutcome.Help };
        }
        for (int i = 0; i < optionCount; i++)
        {
            if (args[i] == "--version") return new CtlArgs { Outcome = CtlOutcome.Version };
        }
        for (int i = 0; i < optionCount; i++)
        {
            if (args[i] == "--export-formats") return new CtlArgs { Outcome = CtlOutcome.ExportFormats };
        }

        var r = new CtlArgs();
        var positional = new List<string>(args.Length);
        string? formatText = null;
        bool hasOut = false;

        for (int i = 0; i < optionCount; i++)
        {
            string a = args[i];
            if (a == "-y") { r.AcceptLicence = true; continue; }
            if (!a.StartsWith("--", StringComparison.Ordinal)) { positional.Add(a); continue; }

            int eq = a.IndexOf('=');
            string name = eq >= 0 ? a[..eq] : a;
            string? inline = eq >= 0 ? a[(eq + 1)..] : null;

            bool isFlag = true;
            switch (name)
            {
                case "--no-start": r.NoStart = true; break;
                case "--json": r.AsJson = true; break;
                case "--text": r.WithText = true; break;
                case "--force": r.Force = true; break;
                case "--dry-run": r.DryRun = true; break;
                case "--marks": r.Marks = true; break;
                case "--yes" or "--accept-licence" or "--accept-license": r.AcceptLicence = true; break;
                case "--text-stdin" or "--stdin": r.TextFromStdin = true; break;
                case "--clipboard": r.FromClipboard = true; break;
                case "--trim-leading-silence": r.TrimLeadingSilence = true; break;
                case "--no-trim-leading-silence": r.TrimLeadingSilence = false; break;
                case "--split-chapters": r.SplitChapters = true; break;
                case "--bundle":
                    r.DiagnosticsBundle = true;
                    if (inline is not null)
                    {
                        if (inline.Length == 0) return Fail("--bundle= needs a path, e.g. `--bundle=report.zip`");
                        r.BundleOutPath = inline;
                    }
                    else if (i + 1 < optionCount && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                             && args[i + 1].EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        r.BundleOutPath = args[++i];
                    continue;
                case "--voice" or "--language" or "--rate" or "--volume" or "--pitch" or "--bitrate" or "--out" or "--format" or "--sentence":
                    isFlag = false;
                    break;
                default:
                    return Fail($"unknown option: {a} (vst-ctl --help lists them)");
            }

            if (isFlag)
            {
                if (inline is not null) return Fail($"{name} takes no value");
                continue;
            }

            // A value option: `--opt=value` or the next argument. The next
            // argument may not itself be an option; a negative number is not
            // one (it starts with a single dash).
            string? value = inline;
            if (value is null && i + 1 < optionCount && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                value = args[++i];

            switch (name)
            {
                case "--voice":
                    if (string.IsNullOrEmpty(value)) return Fail("--voice needs a voice id, e.g. `--voice en_US-lessac-medium`");
                    r.Voice = value; break;
                case "--language":
                    if (string.IsNullOrEmpty(value)) return Fail("--language needs a code, e.g. `--language de`");
                    r.Language = value; break;
                case "--rate":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rate))
                        return Fail("--rate needs a whole number from -100 to 100, e.g. `--rate 30`");
                    r.Rate = rate; break;
                case "--volume":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int vol))
                        return Fail("--volume needs a whole number from -100 to 100, e.g. `--volume -20`");
                    r.Volume = vol; break;
                case "--pitch":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pitch))
                        return Fail("--pitch needs a whole number from -100 to 100, e.g. `--pitch 30`");
                    r.Pitch = pitch; break;
                case "--bitrate":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bitrate)
                        || !ExportFormats.Bitrates.Contains(bitrate))
                        return Fail($"--bitrate needs one of: {string.Join(", ", ExportFormats.Bitrates)} (kbit/s)");
                    r.Bitrate = bitrate; break;
                case "--out":
                    if (string.IsNullOrEmpty(value)) return Fail("--out needs a path, or - for stdout");
                    r.OutPath = value; hasOut = true; break;
                case "--format":
                    if (ExportFormats.Parse(value) is not { } f) return Fail("--format needs one of: wav, mp3, aac, flac");
                    r.ExportFormat = f; formatText = value; break;
                case "--sentence":
                    // Signed: +1 next, -1 previous, 0 the start of the current one.
                    if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int skip))
                        return Fail("--sentence needs a signed count, e.g. `seek --sentence +1` or `seek --sentence -1`");
                    r.SeekSentences = skip; break;
            }
        }

        for (int i = end >= 0 ? end + 1 : args.Length; i < args.Length; i++) positional.Add(args[i]);

        if (positional.Count == 0)
            return Fail($"no verb in: {string.Join(' ', args)}", usage: true);

        // `voice install <id>`, `voice remove <id>`, and `voice clone <name> <wavPath>`:
        // two words, one wire verb.
        string verbWord = positional[0];
        if (string.Equals(verbWord, "voice", StringComparison.OrdinalIgnoreCase))
        {
            if (positional.Count < 2)
                return Fail("voice needs an action: `voice install <id>`, `voice remove <id>`, or `voice clone <name> <wavPath>`");

            string action = positional[1].ToLowerInvariant();
            if (action is not ("install" or "remove" or "clone"))
                return Fail($"unknown voice action: {positional[1]} (install, remove, clone)");

            if (action == "clone")
            {
                if (positional.Count < 4 || string.IsNullOrWhiteSpace(positional[2]))
                    return Fail("voice clone needs a voice name and local WAV path: `voice clone <name> <wavPath>`");
                r.VoiceSubject = positional[2];
                string wavPath = string.Join(' ', positional.Skip(3));
                if (string.IsNullOrWhiteSpace(wavPath))
                    return Fail("voice clone needs a local WAV path: `voice clone <name> <wavPath>`");
                positional = ["voiceclone", wavPath];
            }
            else
            {
                r.VoiceSubject = positional.Count > 2 ? positional[2] : r.Voice;
                if (string.IsNullOrWhiteSpace(r.VoiceSubject))
                    return Fail($"voice {action} needs a voice id — `vst-ctl voices` lists them");

                positional = [action == "install" ? "voiceinstall" : "voiceremove"];
            }
            verbWord = positional[0];
        }
        else if (string.Equals(verbWord, "update", StringComparison.OrdinalIgnoreCase))
        {
            if (positional.Count < 2)
                return Fail("update needs an action: `update check` or `update apply`");

            string action = positional[1].ToLowerInvariant();
            if (action == "check")
                positional = ["updatecheck"];
            else if (action == "apply")
                positional = ["updateapply"];
            else
                return Fail($"unknown update action: {positional[1]} (check, apply)");

            verbWord = positional[0];
        }
        else if (string.Equals(verbWord, "cleanup", StringComparison.OrdinalIgnoreCase))
        {
            positional[0] = "hygiene";
            verbWord = "hygiene";
        }

        if (!TryParseVerb(verbWord, out var verb))
            return Fail($"unknown verb: {verbWord}");
        r.Verb = verb;
        r.Positional = positional.ToArray();

        if (verb != RequestVerb.Render)
        {
            if (r.Rate is not null) return Fail("--rate is for `render` (use `vst-ctl rate +1` to adjust hotkey speed)");
            if (r.Volume is not null) return Fail("--volume is for `render`");
            if (r.Pitch is not null) return Fail("--pitch is for `render`");
            if (r.TrimLeadingSilence is not null) return Fail("--trim-leading-silence is for `render`");
            if (r.Bitrate is not null) return Fail("--bitrate is for `render`");
            if (r.SplitChapters) return Fail("--split-chapters is for `render`");
            if (r.Marks) return Fail("--marks is for `render`");
            if (hasOut) return Fail("--out is for `render`");
            if (formatText is not null) return Fail("--format is for `render`");
        }

        if (r.SplitChapters && r.OutPath == "-")
            return Fail("--split-chapters needs --out FILE");

        if (r.DiagnosticsBundle && verb != RequestVerb.Diagnostics)
            return Fail("--bundle is for `diagnostics`");

        if (r.DryRun && verb != RequestVerb.Hygiene)
            return Fail("--dry-run is for `hygiene`");

        if (r.OutPath != "-" && r.OutPath.EndsWith(".aac", StringComparison.OrdinalIgnoreCase))
            return Fail("--out *.aac is not written: AAC is exported in an MP4 container, name it .m4a");

        if (r.ExportFormat is { } chosen)
        {
            if (r.OutPath == "-" && chosen != Export.ExportFormat.Wav)
                return Fail($"--format {formatText} needs --out FILE; only WAV can go to stdout");
        }
        else if (r.OutPath != "-")
        {
            r.ExportFormat = ExportFormats.FromPath(r.OutPath);
            if (r.ExportFormat is null)
                return Fail($"cannot infer export format from '{r.OutPath}'; name it .wav, .mp3, .m4a, .mp4 or .flac, or pass --format");
        }

        if (r.SeekSentences is not null && verb != RequestVerb.Seek)
            return Fail("--sentence is for `seek`");
        if (r.FromClipboard && verb != RequestVerb.Read)
            return Fail("--clipboard is for `read`");

        if (verb == RequestVerb.Seek && r.SeekSentences is not null)
        {
            if (positional.Count > 1)
                return Fail("seek takes a character offset or --sentence, not both");
        }
        else if (verb == RequestVerb.Seek)
        {
            if (positional.Count < 2 || !int.TryParse(positional[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int offset))
                return Fail("seek needs a character offset, e.g. `vst-ctl seek 42`, or `--sentence +1`");
            r.SeekOffset = offset;
        }

        if (verb == RequestVerb.Read && r.FromClipboard && positional.Count > 1)
            return Fail("read --clipboard and text on the command line: give one or the other");

        if (verb == RequestVerb.Rate)
        {
            // +N and -N step from where the speed is now; a bare N sets it;
            // `reset` is 0. Each step is Protocol.RateStepFactor.
            string? word = positional.Count == 2 ? positional[1] : null;
            if (string.Equals(word, "reset", StringComparison.OrdinalIgnoreCase))
            {
                r.RateSteps = 0;
                r.RateAbsolute = true;
            }
            else if (word is { Length: > 0 }
                     && int.TryParse(word, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int steps))
            {
                r.RateSteps = steps;
                r.RateAbsolute = word[0] is not ('+' or '-');
            }
            else
            {
                return Fail("rate needs a step: `rate +1` faster, `rate -1` slower, `rate reset`");
            }
        }

        if (r.TextFromStdin)
        {
            if (verb is not (RequestVerb.Render or RequestVerb.Speak))
                return Fail("--text-stdin is for `render` and `speak`");
            if (positional.Count > 1)
                return Fail("--text-stdin and text on the command line: give one or the other");
        }

        return r;
    }

    /// <summary>
    /// A verb by name, case-insensitively, and only by name: <c>Enum.TryParse</c>
    /// also takes "7" and "Speak,Read". Explicit switch for zero allocation on
    /// the NativeAOT hotkey hot path.
    /// </summary>
    public static bool TryParseVerb(string word, out RequestVerb verb)
    {
        if (string.IsNullOrEmpty(word)) { verb = default; return false; }

        if (word.Equals("toggle", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Toggle; return true; }
        if (word.Equals("speak", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Speak; return true; }
        if (word.Equals("read", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Read; return true; }
        if (word.Equals("seek", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Seek; return true; }
        if (word.Equals("stop", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Stop; return true; }
        if (word.Equals("pause", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Pause; return true; }
        if (word.Equals("resume", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Resume; return true; }
        if (word.Equals("status", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Status; return true; }
        if (word.Equals("subscribe", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Subscribe; return true; }
        if (word.Equals("reload", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Reload; return true; }
        if (word.Equals("config", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Config; return true; }
        if (word.Equals("benchmark", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Benchmark; return true; }
        if (word.Equals("voices", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Voices; return true; }
        if (word.Equals("voiceinstall", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.VoiceInstall; return true; }
        if (word.Equals("voiceremove", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.VoiceRemove; return true; }
        if (word.Equals("voiceclone", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.VoiceClone; return true; }
        if (word.Equals("render", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Render; return true; }
        if (word.Equals("diagnostics", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Diagnostics; return true; }
        if (word.Equals("shutdown", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Shutdown; return true; }
        if (word.Equals("pausetoggle", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.PauseToggle; return true; }
        if (word.Equals("rate", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Rate; return true; }
        if (word.Equals("shortcuts", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Shortcuts; return true; }
        if (word.Equals("shortcutsconfigure", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.ShortcutsConfigure; return true; }
        if (word.Equals("updatecheck", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.UpdateCheck; return true; }
        if (word.Equals("updateapply", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.UpdateApply; return true; }
        if (word.Equals("hygiene", StringComparison.OrdinalIgnoreCase)) { verb = RequestVerb.Hygiene; return true; }

        verb = default;
        return false;
    }
}
