using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using VibeSuperTonic.Core.Diagnostics;
using VibeSuperTonic.Launcher.Bench;
using VibeSuperTonic.Launcher.Integrity;
using VibeSuperTonic.Launcher.Ui;

namespace VibeSuperTonic.Launcher;

internal static class Program
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);
    private const int ATTACH_PARENT_PROCESS = -1;

    [STAThread]
    private static int Main(string[] args)
    {
        bool isCli = args.Length > 0;
        if (isCli) AttachConsole(ATTACH_PARENT_PROCESS); // best-effort; works only if launched from a console

        // Last-chance crash capture. These catch MANAGED exceptions that escape
        // the UI message loop or background threads and write a stack trace to
        // launcher.log. Note: native/COM access violations (the prime suspect
        // for the SAPI export crash) are corrupted-state exceptions that the
        // CLR will not deliver here on modern .NET — for those, the per-step
        // DiagLog breadcrumbs in the export path are what pinpoint the failure.
        DiagLog.Write($"=== Launcher start (pid {Environment.ProcessId}, args=[{FormatRedactedArgs(args)}]) ===");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) DiagLog.WriteException("AppDomain.UnhandledException", ex);
            else DiagLog.Write($"AppDomain.UnhandledException (non-CLR): {e.ExceptionObject}");
        };
        if (!isCli)
        {
            // Route UI-thread exceptions to our handler instead of the default
            // WinForms dialog, so they're logged before anything else.
            Application.ThreadException += (_, e) => DiagLog.WriteException("Application.ThreadException", e.Exception);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        }

        // Argument validation FIRST, and --version/--help before anything that can
        // fail. Single-pass parsing via LauncherCliArgs ensures value tokens (like
        // `--bench --text --unregister`) are never misinterpreted as flags (#117).
        if (!LauncherCliArgs.TryParse(args, out var cli, out var parseErr))
        {
            Console.Error.WriteLine($"VibeSuperTonic: {parseErr}");
            Console.Error.WriteLine();
            Console.Error.Write(UsageText());
            return 2;
        }

        if (cli!.Command == LauncherCommand.Help)
        {
            Console.Write(UsageText());
            return 0;
        }

        if (cli.Command == LauncherCommand.Version)
        {
            Console.WriteLine(VersionInfo.Own());
            return 0;
        }

        // One-shot schema migration — prunes stale per-voice overrides + flips GPU on
        // for installs from before that became the default. Safe to call every launch
        // (it no-ops once SchemaVersion is current).
        try { EngineSettingsRegistry.EnsureMigrated(); } catch { /* registry quirks are non-fatal */ }

        // If a previous run died holding temporary settings — a Benchmark sweep or
        // an Export that took the process down before its finally could run — the
        // user's global quality is still pinned to whatever that run applied, in
        // every SAPI client on the machine, with nothing on screen to say so. Put
        // it back before anything reads settings.
        try
        {
            if (EngineSettingsRegistry.TryReconcilePendingRestore(out var detail))
                DiagLog.Write($"Recovered engine settings from an interrupted run ({detail}).");
        }
        catch (Exception ex) { DiagLog.Write($"Settings recovery failed: {ex.Message}"); }

        try
        {
            switch (cli.Command)
            {
                case LauncherCommand.Unregister:
                    return Registration.Unregister(Console.WriteLine, elevatedChild: cli.Elevated);

                case LauncherCommand.Register:
                    return Registration.Register(Console.WriteLine, elevatedChild: cli.Elevated,
                        scope: cli.AllUsers ? RegistrationScope.AllUsers
                             : cli.ThisUser ? RegistrationScope.CurrentUser
                             : null);

                case LauncherCommand.Repair:
                    return RunRepairAsync().GetAwaiter().GetResult();

                case LauncherCommand.Bench:
                    return RunBenchAsync(cli).GetAwaiter().GetResult();

                case LauncherCommand.Sweep:
                    return RunSweepAsync(cli).GetAwaiter().GetResult();

                case LauncherCommand.Config:
                    Console.Write(InferenceReport.Build().ToPlainText());
                    return 0;

                case LauncherCommand.Diag:
                    return RunDiagnosticsBundle(cli);

                case LauncherCommand.CheckUpdates:
                    return RunCheckUpdatesAsync(cli.Force).GetAwaiter().GetResult();

                case LauncherCommand.Hygiene:
                    return RunHygiene(cli.DryRun);

                case LauncherCommand.Set:
                    // Every value is checked before anything is written: a bad
                    // value is a usage error (exit 2, like a bad flag), and a
                    // later bad pair must not leave earlier ones applied (#117).
                    // Exit 1 stays for a file that cannot be read or saved.
                    if (!EngineSettingsRegistry.ValidateAll(cli.Sets, out var badValue))
                    {
                        Console.Error.WriteLine($"--set refused, nothing was changed: {badValue}");
                        return 2;
                    }
                    foreach (var (key, value) in cli.Sets)
                    {
                        if (!EngineSettingsRegistry.TrySetSingle(key, value, out var err))
                        {
                            Console.Error.WriteLine($"--set failed: {err}");
                            return 1;
                        }
                        Console.WriteLine($"set {key}={value}");
                    }
                    return 0;

                default:
                    // ---- GUI default
                    ApplicationConfiguration.Initialize();
                    Application.Run(new MainForm());
                    return 0;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FATAL: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            return 1;
        }
    }

    private static string UsageText() =>
        $"""
        VibeSuperTonic {VersionInfo.Own()} — SAPI5 neural voices

        Run with no arguments to open the Control Panel.

          --version              Print the version and exit.
          --config               Print what inference will use, and why.
          --diag [--out <path>]  Write a redacted diagnostics ZIP bundle.
          --check-updates [--force]
                                 Check GitHub Releases for a newer version.
          --hygiene [--dry-run]  Clean leftover caches, backups, and old update ZIPs.
          --help, -h, -?         This text.

          --register             Register the voices. Keeps the scope already
                                 registered; on a first install, this user only.
              --all-users        For every account on this PC (administrator).
              --this-user        For this account only. Other accounts then list
                                 the voices but cannot use them.
          --unregister           Remove the registration, both scopes.
          --repair               Run every Status check and fix what it can,
                                 including measuring this machine on first run.

          --sweep                Measure this machine's thread and provider curve
                                 and store the winner in data\benchmark.json.
              --voice <id>       Voice to render the sample with (default M1).
              --no-gpu           Skip the DirectML row.
              --force            Measure even if the machine is busy. The result
                                 is shaped by whatever else is running.

          --bench                Time the quality presets and print JSON.
              --voice <id>       Voice to use (default M1).
              --words <n>        Words of the sample to read (default 500).
              --text <string>    Text to read instead of the bundled sample.

          --set <key>=<value>    Change one setting, e.g. --set onnxthreads=6

        Exit codes: 0 success, 1 failure, 2 bad arguments (and, for --sweep, a
        machine too busy to measure).

        This is a windowed program, so a command prompt does not wait for it and
        does not see its exit code. To wait and read the code:
          cmd:         start /wait VibeSuperTonic.exe --sweep & echo %errorlevel%
          PowerShell:  (Start-Process VibeSuperTonic.exe --sweep -Wait -PassThru).ExitCode

        """;

    private static async Task<int> RunCheckUpdatesAsync(bool force)
    {
        var svc = new WindowsUpdateService();
        var u = await svc.CheckAsync(force);
        Console.WriteLine($"Current: {u.CurrentVersion}");
        if (!string.IsNullOrWhiteSpace(u.LatestVersion))
            Console.WriteLine($"Latest:  {u.LatestVersion}{(u.Prerelease ? " (pre-release)" : "")}");
        if (!string.IsNullOrWhiteSpace(u.StatusMessage))
            Console.WriteLine($"Status:  {u.StatusMessage}");
        if (u.Asset is { } a)
            Console.WriteLine($"Asset:   {a.Name} ({a.Size / (1024.0 * 1024.0):F1} MB, {(string.IsNullOrWhiteSpace(a.Sha256) ? "no sha256" : "sha256 verified")})");
        if (!string.IsNullOrWhiteSpace(u.ReleaseUrl))
            Console.WriteLine($"Release: {u.ReleaseUrl}");
        if (!string.IsNullOrWhiteSpace(u.Error))
            Console.Error.WriteLine($"Error:   {u.Error}");
        return u.Ok ? 0 : 1;
    }

    private static int RunHygiene(bool dryRun)
    {
        var svc = new WindowsUpdateService();
        var r = svc.RunHygiene(dryRun);
        Console.WriteLine(r.Summary);
        foreach (var item in r.Items)
        {
            string tag = r.DryRun ? "would remove" : (item.Removed ? "removed" : "skipped");
            Console.WriteLine($"  [{tag}] {item.Path} ({item.Bytes} B) — {item.Reason}");
        }
        return 0;
    }

    private static async Task<int> RunRepairAsync()
    {
        var checks = Checks.RunAll();
        int unfixed = 0;
        var progress = new Progress<string>(Console.WriteLine);
        var executedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in checks.Where(c => !c.Ok))
        {
            Console.WriteLine($"--- {c.Title}: {c.Detail}");
            if (c.Repair is null) { unfixed++; continue; }
            if (c.RepairKey is not null && !executedKeys.Add(c.RepairKey))
            {
                Console.WriteLine($"    already addressed by an earlier repair ({c.RepairKey}).");
                continue;
            }
            // Installing a machine-wide runtime is not something a --repair run
            // should do unasked; print the command and let the operator decide.
            if (c.NeedsConsent)
            {
                Console.WriteLine($"    skipped (needs confirmation). {c.FixHint}");
                unfixed++;
                continue;
            }
            try { if (!await c.Repair(progress, CancellationToken.None)) unfixed++; }
            catch (Exception ex) { Console.Error.WriteLine($"  exception: {ex.Message}"); unfixed++; }
        }

        // Judge by a fresh check, not by the list taken before any repair ran.
        // One repair can fix another row: the model download brings the voice
        // style files, but "Voice style files" has no repair of its own, so on a
        // fresh install the old count reported it unfixed and exited 1 with all
        // 16 files on disk; a second run exited 0. The Status tab already
        // re-checks after "Repair all"; this is the same rule. Measured on
        // Windows 2026-11-20 (batch 5 and round 5c).
        if (unfixed > 0 || executedKeys.Count > 0)
        {
            var remaining = Checks.RunAll().Where(c => !c.Ok).ToList();
            foreach (var c in remaining) Console.WriteLine($"    still failing: {c.Title}: {c.Detail}");
            unfixed = remaining.Count;
        }
        Console.WriteLine(unfixed == 0 ? "All checks passed." : $"{unfixed} unfixable issue(s).");
        return unfixed == 0 ? 0 : 1;
    }

    private static string FormatRedactedArgs(string[] args)
    {
        if (args.Length == 0) return "";
        var safe = new string[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            if (i > 0 && string.Equals(args[i - 1], "--text", StringComparison.OrdinalIgnoreCase))
                safe[i] = DiagBundle.RedactedMarker;
            else if (args[i].StartsWith("--text=", StringComparison.OrdinalIgnoreCase))
                safe[i] = "--text=" + DiagBundle.RedactedMarker;
            else
                safe[i] = args[i];
        }
        return string.Join(' ', safe);
    }

    private static string? DefaultInstalledVoiceId()
    {
        var voices = Voices.ForRegistration(DataPaths.BaseDir);
        return voices.Count > 0 ? voices[0].QualifiedId : null;
    }

    private static async Task<int> RunBenchAsync(LauncherCliArgs cli)
    {
        int wordCap = cli.Words ?? 500;
        string? voiceId = cli.Voice ?? DefaultInstalledVoiceId();
        if (voiceId is null)
        {
            Console.Error.WriteLine("No voices are installed yet. Install a voice from the Voices tab (or pass --voice <id>) before running --bench.");
            return 1;
        }
        string text = cli.Text ?? LoadSampleText();
        var presets = new[] { QualityPreset.Draft, QualityPreset.Balanced, QualityPreset.Quality, QualityPreset.HiFi };

        var log = new Progress<string>(Console.Error.WriteLine);
        var results = new List<BenchmarkResult>();
        using (EngineSettingsRegistry.BeginTemporaryChange(log))
        {
            foreach (var p in presets)
                results.Add(await Benchmark.RunAsync(p, voiceId, text, wordCap, log, CancellationToken.None));
        }

        Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    /// <summary>
    /// The thread and provider sweep, headless.
    ///
    /// <para>The same code the Benchmark tab runs, reached without a window, for
    /// the same reason Linux made <c>vst-ctl benchmark</c> the primary surface and
    /// the button a caller of it: a measurement that only exists inside a GUI
    /// cannot be run over a remote session, scripted across a fleet, or asked for
    /// in a field report.</para>
    ///
    /// <para>Exit code is 0 when a profile was written, 1 when nothing could be
    /// measured, and 2 when the machine was too busy and <c>--force</c> was not
    /// given — a refusal is not a failure, and a script should be able to tell
    /// them apart.</para>
    /// </summary>
    private static async Task<int> RunSweepAsync(LauncherCliArgs cli)
    {
        string? voiceId = cli.Voice ?? DefaultInstalledVoiceId();
        if (voiceId is null)
        {
            Console.Error.WriteLine("No voices are installed yet. Install a voice from the Voices tab (or pass --voice <id>) before running --sweep.");
            return 1;
        }
        bool includeGpu = !cli.NoGpu;
        bool force = cli.Force;

        var log = new Progress<string>(Console.Error.WriteLine);
        var rows = new Progress<Core.Synthesis.BenchmarkProgress>(p =>
            Console.Error.WriteLine(p.Row.Failed
                ? $"  [{p.Index}/{p.Total}] {p.Row.Label,-10} failed: {p.Row.Error}"
                : $"  [{p.Index}/{p.Total}] {p.Row.Label,-10} {p.Row.MedianWallMs,8:F0} ms  " +
                  $"rtf {p.Row.Rtf:F3}  cores {p.Row.AvgCores:F1}  spread {p.Row.Spread:P0}"));

        // Same restore contract the tab has: the sweep writes a thread count into
        // settings.json for every SAPI client on the machine while it runs, and a
        // run that dies without putting them back leaves the user synthesizing at
        // whatever the dead run applied, silently, until they next open the app.
        using var restore = EngineSettingsRegistry.BeginTemporaryChange(log);

        var outcome = await ThreadSweep.RunAsync(voiceId, includeGpu, force, log, rows, CancellationToken.None);

        if (outcome.Refusal is not null)
        {
            Console.Error.WriteLine(outcome.Refusal);
            return 2;
        }

        foreach (var note in outcome.Notes) Console.Error.WriteLine(note);

        if (outcome.Profile is null) return 1;

        Console.WriteLine(JsonSerializer.Serialize(outcome.Profile,
            Core.Synthesis.BenchmarkJsonContext.Default.BenchmarkProfile));
        return 0;
    }

    private static int RunDiagnosticsBundle(LauncherCliArgs cli)
    {
        string outPath = cli.OutPath
            ?? Path.Combine(Environment.CurrentDirectory, $"vibesupertonic-diag-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip");

        string summary;
        try { summary = InferenceReport.Build().ToPlainText(); }
        catch (Exception ex) { summary = $"InferenceReport failed: {ex.Message}\n"; }

        var entries = DiagBundle.Create(outPath, new DiagBundleInput(
            AppVersion: VersionInfo.Own(),
            DataDir: DataPaths.DataDir,
            ExtraSummaryText: summary));

        Console.WriteLine(Path.GetFullPath(outPath));
        Console.Error.WriteLine($"wrote {entries.Count} redacted diagnostic entries to {Path.GetFullPath(outPath)}");
        return 0;
    }

    private static string LoadSampleText()
    {
        try
        {
            string p = Path.Combine(AppContext.BaseDirectory, "samples", "twenty-thousand-leagues.txt");
            if (File.Exists(p)) return File.ReadAllText(p);
        }
        catch { }
        return "The deep sea, sir, is unknown to us. Either I will know, or I will not exist.";
    }
}
