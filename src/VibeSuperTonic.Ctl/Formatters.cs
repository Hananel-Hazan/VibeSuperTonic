using System.Globalization;
using VibeSuperTonic.Core.Export;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Updates;

namespace VibeSuperTonic.Ctl;

/// <summary>
/// Terminal formatting helpers for <c>vst-ctl</c> usage, benchmark tables,
/// voice catalogs, update checks, and hygiene reports.
/// </summary>
internal static class Formatters
{
    public static void PrintUsage(TextWriter? output = null) =>
        (output ?? Console.Out).WriteLine("""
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

    public static int PrintExportFormats(TextWriter? output = null)
    {
        var outWriter = output ?? Console.Out;
        FfmpegTools? tools = FfmpegDetector.Detect();
        string? bundled = FfmpegDetector.BundledPath();
        string which = tools is null ? "none" : tools.Path == bundled ? $"{tools.Path} (bundled)" : tools.Path;
        outWriter.WriteLine($"ffmpeg: {which}");
        int unavailable = 0;
        foreach (ExportFormat f in Enum.GetValues<ExportFormat>())
        {
            if (FfmpegTools.Unavailable(f, tools, bundled) is { } why)
            {
                outWriter.WriteLine($"{ExportFormats.ShortName(f)}: no. {why}");
                unavailable++;
            }
            else
            {
                outWriter.WriteLine(f == ExportFormat.Wav
                    ? "WAV: yes"
                    : $"{ExportFormats.ShortName(f)}: yes ({tools!.EncoderFor(f)})");
            }
        }
        return unavailable == 0 ? 0 : 1;
    }

    public static void PrintTable(BenchmarkPayload result, TextWriter? error = null)
    {
        var err = error ?? Console.Error;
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

        err.WriteLine();
        err.WriteLine($"  {profile.Machine.Cpu} · {profile.Machine.LogicalProcessors} logical processors" +
                      $"{enginePart}{stepsPart} · {profile.Machine.PowerState}");
        err.WriteLine();
        err.WriteLine("  threads   median      RTF   cores   core-s");

        foreach (var row in profile.Table)
        {
            if (row.Failed)
            {
                err.WriteLine($"  {row.Label,-7}   (failed)");
                continue;
            }

            bool won = row.Threads == profile.Threads && row.Provider == profile.Provider;
            err.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {row.Label,-7} {row.MedianWallMs / 1000.0,7:F2} s  {row.Rtf,5:F3}  {row.AvgCores,6:F1}  {row.CoreSeconds,7:F1}{(won ? "   <- picked" : "")}"));
        }

        err.WriteLine();
        err.WriteLine(
            $"  picked {(profile.Threads == CpuBudget.Auto ? "auto" : profile.Threads + " threads")} " +
            $"({profile.Provider}), from {profile.SampleSeconds:F1} s of audio per run");

        if (result.Saved) err.WriteLine($"  saved to {result.Path}");
        if (result.AppliesNow) err.WriteLine("  in force now");

        foreach (string note in result.Notes) err.WriteLine($"  note: {note}");
        err.WriteLine();
    }

    public static void PrintVoices(VoicesPayload list, TextWriter? output = null)
    {
        var outWriter = output ?? Console.Out;
        outWriter.WriteLine("INSTALLED");
        if (list.Installed.Count == 0)
        {
            outWriter.WriteLine("  (none — no models found)");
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
                if (v.Speakers is > 1)
                    bits.Add($"{v.Speakers} {(desc.ExpandsStylesAsVoices ? "styles" : "speakers")}");
                if (v.Calibrated == false) bits.Add("not yet calibrated");

                outWriter.WriteLine($"  {(v.IsDefault ? "*" : " ")} {v.Id,-38} {string.Join(" · ", bits)}");
            }
        }

        if (list.Available.Count > 0)
        {
            outWriter.WriteLine();
            outWriter.WriteLine($"AVAILABLE ({list.Available.Count}" +
                                (list.CatalogRevision is { } rev ? $", pinned to {rev}" : "") + ")");

            foreach (var group in list.Available
                         .GroupBy(v => v.Language ?? "")
                         .OrderBy(g => g.Key, StringComparer.CurrentCulture))
            {
                outWriter.WriteLine($"  {group.Key}");
                foreach (var v in group.OrderBy(v => v.Quality switch
                         {
                             "high" => 0, "medium" => 1, "low" => 2, _ => 3,
                         }))
                {
                    string nc = v.LicenceClass == "nc" ? "  NON-COMMERCIAL" : "";
                    string sizeStr = v.Bytes is > 0 ? FormatSize(v.Bytes.Value) : "";
                    outWriter.WriteLine(
                        $"      {v.Id,-38} {v.Quality,-6} {v.SampleRate / 1000,2} kHz " +
                        $"{sizeStr,7}  {v.Licence}{nc}");
                }
            }
        }

        outWriter.WriteLine();
        outWriter.WriteLine($"store: {list.StoreRoot}");
        if (list.BlueTtsHebrewInstalled is not null || list.BlueTtsClonerInstalled is not null)
        {
            string he = list.BlueTtsHebrewInstalled == true ? "installed" : "not installed (`vst-ctl voice install bluetts:hebrew --accept-licence`)";
            string cl = list.BlueTtsClonerInstalled == true ? "installed" : "not installed (downloads on demand via `vst-ctl voice clone`)";
            outWriter.WriteLine($"bluetts packs: hebrew (RenikudPlus) {he}; voice cloner {cl}");
        }
        foreach (string note in list.Notes ?? Array.Empty<string>())
            outWriter.WriteLine($"note:  {note}");
    }

    public static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / (1024 * 1024)} MB"
            : $"{Math.Max(1, (bytes + 512) / 1024)} KB";

    public static void PrintUpdateCheck(UpdateCheckResult u, TextWriter? output = null, TextWriter? error = null)
    {
        var outWriter = output ?? Console.Out;
        var errWriter = error ?? Console.Error;
        outWriter.WriteLine($"current    {u.CurrentVersion} ({u.InstallKind})");
        if (!string.IsNullOrWhiteSpace(u.LatestVersion))
            outWriter.WriteLine($"latest     {u.LatestVersion}{(u.Prerelease ? " (pre-release)" : "")}");
        if (!string.IsNullOrWhiteSpace(u.StatusMessage))
            outWriter.WriteLine($"status     {u.StatusMessage}");
        if (u.Asset is { } a)
            outWriter.WriteLine($"asset      {a.Name} ({FormatSize(a.Size)}, {(string.IsNullOrWhiteSpace(a.Sha256) ? "no sha256" : "sha256 verified")})");
        if (!string.IsNullOrWhiteSpace(u.ReleaseUrl))
            outWriter.WriteLine($"release    {u.ReleaseUrl}");
        if (!string.IsNullOrWhiteSpace(u.Error))
            errWriter.WriteLine($"error: {u.Error}");
    }

    public static void PrintHygiene(HygieneReport r, TextWriter? output = null)
    {
        var outWriter = output ?? Console.Out;
        outWriter.WriteLine(r.Summary);
        foreach (var item in r.Items)
        {
            string tag = r.DryRun ? "would remove" : (item.Removed ? "removed" : "skipped");
            outWriter.WriteLine($"  [{tag}] {item.Path} ({FormatSize(item.Bytes)}) — {item.Reason}");
        }
    }
}
