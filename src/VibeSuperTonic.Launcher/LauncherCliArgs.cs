using System.Globalization;

namespace VibeSuperTonic.Launcher;

internal enum LauncherCommand
{
    Gui,
    Help,
    Version,
    Register,
    Unregister,
    Repair,
    Bench,
    Sweep,
    Config,
    Diag,
    Set,
    CheckUpdates,
    Hygiene,
}

/// <summary>
/// Single-pass CLI argument parser for <c>VibeSuperTonic.exe</c>.
///
/// Consumes each value flag's argument token by index so a value like
/// <c>--bench --text --unregister</c> is never misread as a command flag, and
/// rejects unknown arguments, missing values, conflicting commands, and
/// mismatched modifiers before any action or GUI launch runs (#117).
/// </summary>
internal sealed class LauncherCliArgs
{
    public LauncherCommand Command { get; private init; } = LauncherCommand.Gui;
    public bool Elevated { get; private init; }
    public bool AllUsers { get; private init; }
    public bool ThisUser { get; private init; }
    public bool NoGpu { get; private init; }
    public bool Force { get; private init; }
    public bool DryRun { get; private init; }
    public string? Voice { get; private init; }
    public int? Words { get; private init; }
    public string? Text { get; private init; }
    public string? OutPath { get; private init; }
    public IReadOnlyList<(string Key, string Value)> Sets { get; private init; } = Array.Empty<(string, string)>();

    public static bool TryParse(string[] args, out LauncherCliArgs? parsed, out string? error)
    {
        parsed = null;
        error = null;

        if (args.Length == 0)
        {
            parsed = new LauncherCliArgs { Command = LauncherCommand.Gui };
            return true;
        }

        LauncherCommand? primary = null;
        string? primaryFlag = null;
        bool sawHelp = false;

        bool elevated = false;
        bool allUsers = false;
        bool thisUser = false;
        bool noGpu = false;
        bool force = false;
        bool dryRun = false;
        string? voice = null;
        int? words = null;
        string? text = null;
        string? outPath = null;
        var sets = new List<(string Key, string Value)>();
        var modifiersUsed = new List<string>();

        bool TrySelectPrimary(LauncherCommand cmd, string flag, out string? err)
        {
            err = null;
            if (primary is not null && primary.Value != cmd)
            {
                err = $"conflicting commands: {primaryFlag} and {flag} cannot both be given";
                return false;
            }
            primary = cmd;
            primaryFlag = flag;
            return true;
        }

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string lower = a.ToLowerInvariant();

            switch (lower)
            {
                case "--help":
                case "-h":
                case "-?":
                    sawHelp = true;
                    break;

                case "--version":
                    if (!TrySelectPrimary(LauncherCommand.Version, a, out error)) return false;
                    break;

                case "--register":
                    if (!TrySelectPrimary(LauncherCommand.Register, a, out error)) return false;
                    break;

                case "--unregister":
                    if (!TrySelectPrimary(LauncherCommand.Unregister, a, out error)) return false;
                    break;

                case "--repair":
                    if (!TrySelectPrimary(LauncherCommand.Repair, a, out error)) return false;
                    break;

                case "--bench":
                    if (!TrySelectPrimary(LauncherCommand.Bench, a, out error)) return false;
                    break;

                case "--sweep":
                    if (!TrySelectPrimary(LauncherCommand.Sweep, a, out error)) return false;
                    break;

                case "--config":
                    if (!TrySelectPrimary(LauncherCommand.Config, a, out error)) return false;
                    break;

                case "--diag":
                    if (!TrySelectPrimary(LauncherCommand.Diag, a, out error)) return false;
                    break;

                case "--check-updates":
                    if (!TrySelectPrimary(LauncherCommand.CheckUpdates, a, out error)) return false;
                    break;

                case "--hygiene":
                case "--cleanup":
                    if (!TrySelectPrimary(LauncherCommand.Hygiene, a, out error)) return false;
                    break;

                case "--dry-run":
                    dryRun = true;
                    modifiersUsed.Add("--dry-run");
                    break;

                case "--elevated":
                    elevated = true;
                    modifiersUsed.Add("--elevated");
                    break;

                case "--all-users":
                    allUsers = true;
                    modifiersUsed.Add("--all-users");
                    break;

                case "--this-user":
                    thisUser = true;
                    modifiersUsed.Add("--this-user");
                    break;

                case "--no-gpu":
                    noGpu = true;
                    modifiersUsed.Add("--no-gpu");
                    break;

                case "--force":
                    force = true;
                    modifiersUsed.Add("--force");
                    break;

                case "--voice":
                    if (i + 1 >= args.Length) { error = $"{a} needs a value"; return false; }
                    voice = args[++i];
                    modifiersUsed.Add("--voice");
                    break;

                case "--words":
                    if (i + 1 >= args.Length) { error = $"{a} needs a value"; return false; }
                    string wRaw = args[++i];
                    if (!int.TryParse(wRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int wVal) || wVal <= 0)
                    {
                        error = $"--words needs a positive integer, got '{wRaw}'";
                        return false;
                    }
                    words = wVal;
                    modifiersUsed.Add("--words");
                    break;

                case "--text":
                    if (i + 1 >= args.Length) { error = $"{a} needs a value"; return false; }
                    text = args[++i];
                    modifiersUsed.Add("--text");
                    break;

                case "--out":
                    if (i + 1 >= args.Length) { error = $"{a} needs a value"; return false; }
                    outPath = args[++i];
                    modifiersUsed.Add("--out");
                    break;

                case "--set":
                {
                    if (i + 1 >= args.Length) { error = $"{a} needs a value"; return false; }
                    string pair = args[++i];
                    int eq = pair.IndexOf('=');
                    if (eq <= 0)
                    {
                        error = $"--set needs <key>=<value>, got '{pair}'";
                        return false;
                    }
                    if (!TrySelectPrimary(LauncherCommand.Set, "--set", out error)) return false;
                    sets.Add((pair[..eq], pair[(eq + 1)..]));
                    break;
                }

                default:
                    error = $"unrecognised argument '{a}'";
                    return false;
            }
        }

        if (sawHelp)
        {
            parsed = new LauncherCliArgs { Command = LauncherCommand.Help };
            return true;
        }

        if (allUsers && thisUser)
        {
            error = "--all-users and --this-user cannot both be given";
            return false;
        }

        foreach (string mod in modifiersUsed)
        {
            var (allowed, label) = mod switch
            {
                "--voice"     => (new[] { LauncherCommand.Bench, LauncherCommand.Sweep }, "--bench or --sweep"),
                "--words"     => (new[] { LauncherCommand.Bench }, "--bench"),
                "--text"      => (new[] { LauncherCommand.Bench }, "--bench"),
                "--no-gpu"    => (new[] { LauncherCommand.Sweep }, "--sweep"),
                "--force"     => (new[] { LauncherCommand.Sweep, LauncherCommand.CheckUpdates }, "--sweep or --check-updates"),
                "--dry-run"   => (new[] { LauncherCommand.Hygiene }, "--hygiene"),
                "--elevated"  => (new[] { LauncherCommand.Register, LauncherCommand.Unregister }, "--register or --unregister"),
                "--all-users" => (new[] { LauncherCommand.Register }, "--register"),
                "--this-user" => (new[] { LauncherCommand.Register }, "--register"),
                "--out"       => (new[] { LauncherCommand.Diag }, "--diag"),
                _             => (Array.Empty<LauncherCommand>(), ""),
            };
            if (primary is null || !allowed.Contains(primary.Value))
            {
                error = $"{mod} only applies to {label}";
                return false;
            }
        }

        if (primary is null)
        {
            error = "no command specified";
            return false;
        }

        parsed = new LauncherCliArgs
        {
            Command = primary.Value,
            Elevated = elevated,
            AllUsers = allUsers,
            ThisUser = thisUser,
            NoGpu = noGpu,
            Force = force,
            DryRun = dryRun,
            Voice = voice,
            Words = words,
            Text = text,
            OutPath = outPath,
            Sets = sets,
        };
        return true;
    }
}
