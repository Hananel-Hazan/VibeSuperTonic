using Microsoft.Win32;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Launcher.Bench;
using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Launcher.Integrity;

internal enum CheckSeverity { Info, Warning, Error }

internal sealed record CheckResult(
    string Title,
    CheckSeverity Severity,
    bool Ok,
    string Detail,
    string? FixHint,
    Func<IProgress<string>?, CancellationToken, Task<bool>>? Repair,
    /// <summary>
    /// True when <see cref="Repair"/> changes something outside this install —
    /// currently only "install a .NET runtime machine-wide". Callers must ask
    /// first: "Repair all" writing registry keys and fetching models is what the
    /// button promises, silently installing a system runtime is not.
    /// </summary>
    bool NeedsConsent = false,

    /// <summary>
    /// Which heading this row sits under on the Status tab.
    ///
    /// <para>Carried on the check rather than decided by the renderer, so the
    /// benchmark row can sit with the inference facts it is the repair for
    /// without the tab having to recognise it by title.</para>
    /// </summary>
    string Group = Checks.InstallGroup,

    /// <summary>
    /// Shared identity for repairs that execute the same underlying action
    /// (for example <c>"register"</c> across token, CLSID, BaseDir, and scope checks,
    /// or <c>"vcpp-x86"</c> across VC++ and 32-bit SAPI checks). Batch repair
    /// runs each non-null key at most once (#143).
    /// </summary>
    string? RepairKey = null,

    /// <summary>
    /// Optional explicit consent dialog message shown by the Status tab instead of
    /// the default winget runtime prompt when <see cref="NeedsConsent"/> is true.
    /// </summary>
    string? ConsentPrompt = null);

internal static class RepairPlanner
{
    /// <summary>
    /// Filters failing checks with a repair action, keeping at most one entry per
    /// non-null <see cref="CheckResult.RepairKey"/> while preserving order (#143).
    /// </summary>
    public static IReadOnlyList<CheckResult> Deduplicate(IEnumerable<CheckResult> checks)
    {
        var result = new List<CheckResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in checks)
        {
            if (c.Ok || c.Repair is null) continue;
            if (c.RepairKey is not null && !seen.Add(c.RepairKey)) continue;
            result.Add(c);
        }
        return result;
    }

    /// <summary>
    /// Runs failing repairs in check order (deduplicated by <see cref="CheckResult.RepairKey"/>).
    /// Whenever a consent-gated prerequisite repair (for example installing the x86 .NET or
    /// Visual C++ runtime) succeeds, checks are refreshed immediately so newly unlocked
    /// repairs such as 32-bit voice registration run in the same batch — and before
    /// <c>Machine benchmark</c>. Each non-null <c>RepairKey</c> runs at most once, and a
    /// declined consent prompt is not repeated in the same batch.
    /// </summary>
    public static async Task ExecuteAllAsync(
        IReadOnlyList<CheckResult> initialChecks,
        Func<IReadOnlyList<CheckResult>> refreshChecks,
        Func<CheckResult, bool> confirmConsent,
        Action<string> log,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var current = initialChecks;
        var executedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var declinedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var handledNullKeyTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        const int maxSteps = 64;
        for (int step = 0; step < maxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();

            CheckResult? next = SelectNextRepair(Deduplicate(current), executedKeys, declinedKeys, handledNullKeyTitles);
            if (next is null) break;

            if (next.NeedsConsent && !confirmConsent(next))
            {
                if (next.RepairKey is not null) declinedKeys.Add(next.RepairKey);
                else handledNullKeyTitles.Add(next.Title);
                log($"--- Skipped: {next.Title} (not confirmed)");
                continue;
            }

            if (next.RepairKey is not null) executedKeys.Add(next.RepairKey);
            else handledNullKeyTitles.Add(next.Title);

            log($"--- Repair: {next.Title} ---");
            bool succeeded = false;
            try
            {
                succeeded = await next.Repair!(progress, ct);
            }
            catch (Exception ex)
            {
                log($"  exception: {ex.Message}");
            }

            if (next.NeedsConsent && succeeded)
                current = refreshChecks();
        }
    }

    private static CheckResult? SelectNextRepair(
        IReadOnlyList<CheckResult> plan,
        HashSet<string> executedKeys,
        HashSet<string> declinedKeys,
        HashSet<string> handledNullKeyTitles)
    {
        bool IsEligible(CheckResult r)
        {
            if (r.RepairKey is not null)
                return !executedKeys.Contains(r.RepairKey) && !declinedKeys.Contains(r.RepairKey);
            return !handledNullKeyTitles.Contains(r.Title);
        }

        static bool IsKey(CheckResult r, string key) =>
            r.RepairKey is not null && string.Equals(r.RepairKey, key, StringComparison.OrdinalIgnoreCase);

        // 1. Consent-gated prerequisites (DotNetRuntime, VcRuntime, ModelsCheck) first.
        foreach (var r in plan)
        {
            if (IsEligible(r) && r.NeedsConsent && !IsKey(r, "register") && !IsKey(r, "benchmark"))
                return r;
        }

        // 2. Non-benchmark repairs (including "register") before "benchmark".
        foreach (var r in plan)
        {
            if (IsEligible(r) && !IsKey(r, "benchmark"))
                return r;
        }

        // 3. Machine benchmark last.
        foreach (var r in plan)
        {
            if (IsEligible(r))
                return r;
        }

        return null;
    }
}

internal static class Checks
{
    /// <summary>Heading for the registration and prerequisite rows.</summary>
    public const string InstallGroup = "Install & registration";

    /// <summary>Heading for the rows about what inference will do — see <see cref="InferenceReport"/>.</summary>
    public const string InferenceGroup = "Inference";

    public static IReadOnlyList<CheckResult> RunAll(string? baseDirOverride = null)
    {
        var results = new List<CheckResult>();
        var state = Registration.Inspect(baseDirOverride);
        results.Add(BaseDirCheck(state));
        results.Add(DotNetX64Check(state));
        results.Add(DotNetX86Check(state));
        results.Add(VcRuntimeCheck(state, DotNetRuntime.Arch.X64));
        results.Add(VcRuntimeCheck(state, DotNetRuntime.Arch.X86));
        results.Add(X64ComHostFileCheck(state));
        results.Add(X86ComHostFileCheck(state));
        results.Add(HklmTokensCheck(state));
        results.Add(HkcuClsidX64Check(state));
        results.Add(HkcuClsidX86Check(state));
        results.Add(Sapi32BitCheck(state));
        results.Add(BaseDirRecordedCheck(state));
        results.Add(ScopeCheck(state));
        results.Add(ModelsCheck(state));
        results.Add(VoiceStylesCheck(state));
        results.Add(BlueTtsPolyg2pCheck(state));
        results.Add(EngineDllWritableCheck(state));
        // LAST, and the position is the point. "Repair all" walks this list in
        // order, and a sweep cannot run until the voices are registered and the
        // models are on disk — both of which are repairs earlier in this list.
        // Put it anywhere else and a fresh install measures nothing, reports a
        // failure, and blames the machine.
        results.Add(BenchmarkCheck());
        return results;
    }

    /// <summary>
    /// Has this machine ever measured itself?
    ///
    /// <para>A fresh install runs at ONNX Runtime's own thread pick, which on the
    /// machine that motivated this work was the <em>worst</em> configuration
    /// available: eleven times the cores to finish later than two threads. That
    /// is not a defect the user can see — everything works, it is merely slower
    /// and noisier than the same hardware can be — so it has to be something the
    /// install asks about rather than something the user discovers.</para>
    ///
    /// <para>It is a Warning, not an Error: an unmeasured install speaks
    /// perfectly well. What it must not be is silent.</para>
    /// </summary>
    private static CheckResult BenchmarkCheck()
    {
        const string title = "Machine benchmark";

        if (!EngineSettingsRegistry.TryLoadStrict(out var settings, out var settingsError) || settings is null)
        {
            return new(title, CheckSeverity.Warning, false,
                $"settings.json unreadable ({settingsError ?? "invalid JSON"})",
                $"Fix or remove {DataPaths.SettingsFilePath} before running Repair or Benchmark.",
                null,
                Group: InferenceGroup);
        }

        var registeredVoices = Voices.ForRegistration(Registration.DefaultBaseDir);
        return EvaluateBenchmarkCheck(
            registeredVoices,
            settings,
            DataPaths.MeasurementStateFilePath,
            DataPaths.BenchmarkFilePath,
            MeasurementCoordinator.BuildMachineFactsForVoice);
    }

    internal static CheckResult EvaluateBenchmarkCheck(
        IReadOnlyList<Voice> registeredVoices,
        EngineSettings settings,
        string measurementStatePath,
        string benchmarkPath,
        Func<string, BenchmarkMachine?> machineFactsForVoice)
    {
        const string title = "Machine benchmark";

        // A hand-set thread count beats any measurement by design — see the
        // precedence note in SupertonicAdapter. There is nothing for a profile to
        // change here, so "never measured" is not a finding.
        if (settings.OnnxThreads != CpuBudget.Auto)
            return new(title, CheckSeverity.Info, true,
                $"not used — ONNX threads is set to {settings.OnnxThreads} by hand on the Advanced tab",
                null, null, Group: InferenceGroup);

        if (registeredVoices.Count == 0)
            return new(title, CheckSeverity.Info, true,
                "no voices installed yet — install a voice before benchmarking",
                null, null, Group: InferenceGroup);

        var installedCanonical = registeredVoices
            .Select(v => MeasurementStateStore.NormalizeVoiceId(v.QualifiedId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        MeasurementStateDocument? doc = null;
        try
        {
            doc = MeasurementStateStore.Reconcile(
                measurementStatePath,
                installedCanonical,
                benchmarkPath,
                machineFactsForVoice);
        }
        catch { /* a damaged file falls back to direct profile check below */ }

        var defaultVoice = registeredVoices.FirstOrDefault(v =>
                v.QualifiedId.Equals(settings.EffectiveVoice, StringComparison.OrdinalIgnoreCase)
                || v.Id.Equals(settings.EffectiveVoice, StringComparison.OrdinalIgnoreCase))
            ?.QualifiedId ?? registeredVoices[0].QualifiedId;
        string defaultCanonical = MeasurementStateStore.NormalizeVoiceId(defaultVoice);

        BenchmarkMachine? now = null;
        try { now = machineFactsForVoice(defaultVoice); }
        catch { }

        if (now is null)
        {
            return new(title, CheckSeverity.Info, true,
                "benchmark check skipped — this machine could not be described",
                null, null, Group: InferenceGroup);
        }

        BenchmarkProfile? stored = null;
        try { stored = BenchmarkStore.LoadFor(benchmarkPath, now); }
        catch { /* a damaged file is "no profile", never a broken Status tab */ }

        if (doc is not null && doc.Voices.Count > 0)
        {
            var pending = new List<VoiceMeasurementRecord>();
            var measuredList = new List<VoiceMeasurementRecord>();
            foreach (string canonical in installedCanonical)
            {
                if (doc.Voices.TryGetValue(canonical, out var rec) && rec.Status == MeasurementStatus.Measured)
                    measuredList.Add(rec);
                else if (rec is not null)
                    pending.Add(rec);
                else
                    pending.Add(new VoiceMeasurementRecord(canonical, MeasurementStatus.NeedsMeasurement));
            }

            if (pending.Count > 0)
            {
                string pendingNames = string.Join(", ", pending.Take(3).Select(p => p.VoiceId))
                    + (pending.Count > 3 ? $", +{pending.Count - 3} more" : "");
                string detail;
                if (measuredList.Count == 0)
                {
                    if (stored is not null)
                    {
                        IReadOnlyList<string> stale = stored.StalenessAgainst(now);
                        string storedDate = stored.MeasuredUtc.Length >= 10 ? stored.MeasuredUtc[..10] : stored.MeasuredUtc;
                        string storedPick = stored.Threads == CpuBudget.Auto ? "auto threads" : $"{stored.Threads} threads";
                        detail = stale.Count > 0
                            ? $"the stored profile ({stored.Provider.ToUpperInvariant()}, {storedPick}, {storedDate}) "
                              + $"does not apply here — {string.Join("; ", stale)} ({pending.Count} downloaded voice(s) pending: {pendingNames})"
                            : $"{pending.Count} downloaded voice(s) pending measurement ({pendingNames})";
                    }
                    else
                    {
                        detail = $"never measured ({pending.Count} downloaded voice(s) pending: {pendingNames}) — "
                               + "the engine is using ONNX Runtime's own thread pick, "
                               + "which measured as the worst configuration on the machine that motivated this feature";
                    }
                }
                else
                {
                    detail = $"{measuredList.Count} voice(s) measured; {pending.Count} downloaded voice(s) pending measurement ({pendingNames})";
                }

                return new(title, CheckSeverity.Warning, Ok: false,
                    detail,
                    "Double-click to measure pending downloaded voice(s) on this machine. Best done while the machine is otherwise idle.",
                    Repair: MeasureThisMachineAsync, Group: InferenceGroup, RepairKey: "benchmark");
            }

            // All downloaded voices are Measured.
            var activeRec = doc.Voices.TryGetValue(defaultCanonical, out var defRec) ? defRec : measuredList[0];
            string recDate = activeRec.MeasuredUtc is { Length: >= 10 } d ? d[..10] : (activeRec.MeasuredUtc ?? "unknown");
            string recPick = activeRec.Threads is null or CpuBudget.Auto ? "auto threads" : $"{activeRec.Threads} threads";
            string recProvider = string.IsNullOrWhiteSpace(activeRec.Provider) ? "CPU" : activeRec.Provider.ToUpperInvariant();
            string countNote = installedCanonical.Length > 1 ? $" ({installedCanonical.Length} downloaded voices measured)" : "";
            return new(title, CheckSeverity.Info, true,
                $"{recProvider}, {recPick}, measured {recDate}{countNote}",
                null, null, Group: InferenceGroup);
        }

        if (stored is null)
            return new(title, CheckSeverity.Warning, Ok: false,
                "never measured — the engine is using ONNX Runtime's own thread pick, "
              + "which measured as the worst configuration on the machine that motivated this feature",
                "Double-click to measure this machine (about a minute and a half). "
              + "Best done while the machine is otherwise idle.",
                Repair: MeasureThisMachineAsync, Group: InferenceGroup, RepairKey: "benchmark");

        IReadOnlyList<string> legacyStale = stored.StalenessAgainst(now);

        string measured = stored.MeasuredUtc.Length >= 10 ? stored.MeasuredUtc[..10] : stored.MeasuredUtc;
        string pick = stored.Threads == CpuBudget.Auto ? "auto threads" : $"{stored.Threads} threads";

        if (legacyStale.Count > 0)
            return new(title, CheckSeverity.Warning, Ok: false,
                $"the stored profile ({stored.Provider.ToUpperInvariant()}, {pick}, {measured}) "
              + $"does not apply here — {string.Join("; ", legacyStale)}",
                "Double-click to measure this machine again. A profile is never scaled to fit: "
              + "the cost curve is not monotonic, so another machine's thread count cannot be converted into this one's.",
                Repair: MeasureThisMachineAsync, Group: InferenceGroup, RepairKey: "benchmark");

        return new(title, CheckSeverity.Info, true,
            $"{stored.Provider.ToUpperInvariant()}, {pick}, measured {measured}",
            null, null, Group: InferenceGroup);
    }

    /// <summary>
    /// Measure this machine across all pending downloaded voices and store the profiles.
    /// Used as the repair for <see cref="BenchmarkCheck"/>, so it must return false rather
    /// than throw: a refused or failed sweep is one unfixed row, not a failed install.
    /// </summary>
    private static Task<bool> MeasureThisMachineAsync(IProgress<string>? log, CancellationToken ct) =>
        MeasurePendingWithCoordinatorAsync(MeasurementCoordinator.Shared, log, ct);

    internal static async Task<bool> MeasurePendingWithCoordinatorAsync(
        MeasurementCoordinator coordinator,
        IProgress<string>? log,
        CancellationToken ct)
    {
        try
        {
            var batch = await coordinator.MeasurePendingAsync(
                includeGpu: true, force: false, log: log, onRow: null, ct: ct);

            if (batch.Cancelled)
                throw new OperationCanceledException(ct);

            if (batch.Refusal is not null)
            {
                log?.Report("Nothing was saved for pending voice(s). Re-run the benchmark from the Status tab, or Benchmark → This machine, when the machine is quiet.");
                return false;
            }

            if (batch.Attempted == 0)
            {
                var snap = coordinator.CurrentSnapshot;
                if (snap.Voices.Count == 0)
                {
                    log?.Report("No voices are installed yet — install a voice from the Voices tab before benchmarking.");
                    return false;
                }
                return snap.Pending.Count == 0;
            }

            return batch.MeasuredCount > 0 && batch.FailedCount == 0;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log?.Report($"The benchmark could not run: {ex.Message}");
            return false;
        }
    }

    private static CheckResult BaseDirCheck(Registration.State s) => new(
        "Install location",
        CheckSeverity.Info,
        Ok: Directory.Exists(s.BaseDir),
        Detail: s.BaseDir,
        FixHint: null,
        Repair: null);

    // Named ".NET 10 Runtime", not "Desktop Runtime". The engine targets
    // net10.0-windows but sets neither UseWindowsForms nor UseWPF, so its
    // runtimeconfig.json asks only for Microsoft.NETCore.App. Recommending the
    // Desktop Runtime worked, but sent users after a much larger download than
    // they need and misdescribed what was actually missing.
    private static CheckResult DotNetX64Check(Registration.State s)
    {
        bool ok = s.X64RuntimeInstalled;
        return new(
            $".NET {DotNetRuntime.RequiredMajor} Runtime (x64)",
            CheckSeverity.Error,
            ok,
            ok ? DotNetRuntime.Describe(DotNetRuntime.Arch.X64)
               : $"{DotNetRuntime.Describe(DotNetRuntime.Arch.X64)} — 64-bit SAPI clients cannot load the engine",
            $"Double-click this row to install it, or run: {DotNetRuntime.WingetCommand(DotNetRuntime.Arch.X64)}",
            Repair: (log, ct) => RuntimeInstaller.InstallAsync(DotNetRuntime.Arch.X64, log, ct),
            NeedsConsent: true,
            RepairKey: "dotnet-x64");
    }

    private static CheckResult DotNetX86Check(Registration.State s)
    {
        if (!s.X86ComHostExists)
            return new($".NET {DotNetRuntime.RequiredMajor} Runtime (x86)", CheckSeverity.Info, true,
                "not checked: the x86 engine is missing (see x86 engine COM host)", null, null);

        bool ok = s.X86RuntimeInstalled;
        return new(
            $".NET {DotNetRuntime.RequiredMajor} Runtime (x86)",
            // Error, not Warning. This build ships an x86 engine, which is a
            // promise that 32-bit hosts work; without the runtime they do not,
            // and a yellow "!" in a list of green ticks reads as a footnote
            // rather than as the reason nothing works.
            CheckSeverity.Error,
            ok,
            ok ? DotNetRuntime.Describe(DotNetRuntime.Arch.X86)
               : $"{DotNetRuntime.Describe(DotNetRuntime.Arch.X86)} — 32-bit clients (Balabolka, Lingoes, NVDA) see NO voices",
            $"Double-click this row to install it, or run: {DotNetRuntime.WingetCommand(DotNetRuntime.Arch.X86)}",
            Repair: (log, ct) => RuntimeInstaller.InstallAsync(DotNetRuntime.Arch.X86, log, ct),
            NeedsConsent: true,
            RepairKey: "dotnet-x86");
    }

    /// <summary>
    /// The Visual C++ runtime that ONNX Runtime's native DLL links against.
    ///
    /// Missing, the engine fails at the first ORT call with
    /// "Unable to load DLL '…\onnxruntime.dll' or one of its dependencies
    /// (0x8007007E)" — naming a file that is present and not naming the one that
    /// is not. It is worth a check row of its own precisely because that error
    /// sends everyone who reads it to look at the wrong file.
    ///
    /// The x64 redistributable is on most machines already, dragged in by
    /// something else; the x86 one usually is not. So this reproduces the .NET
    /// split exactly — 64-bit hosts fine, 32-bit hosts silent.
    /// </summary>
    private static CheckResult VcRuntimeCheck(Registration.State s, DotNetRuntime.Arch arch)
    {
        bool x86 = arch == DotNetRuntime.Arch.X86;
        string title = $"Visual C++ runtime ({(x86 ? "x86" : "x64")})";

        if (x86 && !s.X86ComHostExists)
            return new(title, CheckSeverity.Info, true, "not checked: the x86 engine is missing (see x86 engine COM host)", null, null);

        bool ok = VcRuntime.IsInstalled(arch);
        return new(
            title,
            CheckSeverity.Error,
            ok,
            ok ? VcRuntime.Describe(arch)
               : $"{VcRuntime.Describe(arch)} — ONNX Runtime cannot load, so {(x86 ? "32" : "64")}-bit clients get no audio",
            $"Double-click this row to install it, or run: {VcRuntime.WingetCommand(arch)}",
            Repair: (log, ct) => RuntimeInstaller.InstallVcRuntimeAsync(arch, log, ct),
            NeedsConsent: true,
            RepairKey: x86 ? "vcpp-x86" : "vcpp-x64");
    }

    /// <summary>
    /// The bottom line for a 32-bit host, stated once and plainly.
    ///
    /// Every other row here reports on a step; this one reports on the outcome.
    /// It exists because the Status tab could show eleven green ticks on a
    /// machine where Balabolka and Lingoes listed no VibeSuperTonic voices at
    /// all: the token check only inspected the 32-bit registry view when we had
    /// decided to populate it, and the x86 CLSID row rendered "(skipped)" as a
    /// pass. Both were self-consistent and together they told the user the
    /// install was fine.
    /// </summary>
    private static CheckResult Sapi32BitCheck(Registration.State s)
    {
        if (!s.X86ComHostExists)
            return new("32-bit SAPI clients", CheckSeverity.Info, true,
                "not checked: the x86 engine is missing (see x86 engine COM host)", null, null);

        // Listed and usable are different claims. Registration can be perfect
        // while the engine still cannot synthesise a sample, which is exactly what
        // a missing x86 Visual C++ runtime produces: the voices appear in the
        // reader, the user picks one, and nothing is ever heard. Reporting "all
        // voices visible" there would be true and useless.
        if (s.Sapi32BitWorks && !VcRuntime.IsInstalled(DotNetRuntime.Arch.X86))
            return new(
                "32-bit SAPI clients",
                CheckSeverity.Error,
                Ok: false,
                Detail: "voices are listed but produce NO audio — Visual C++ runtime (x86) is missing",
                FixHint: $"Install it, then restart your reader:  {VcRuntime.WingetCommand(DotNetRuntime.Arch.X86)}",
                Repair: (log, ct) => RuntimeInstaller.InstallVcRuntimeAsync(DotNetRuntime.Arch.X86, log, ct),
                NeedsConsent: true,
                RepairKey: "vcpp-x86");

        if (s.Sapi32BitWorks)
            return new("32-bit SAPI clients", CheckSeverity.Error, true,
                $"all {s.ExpectedVoiceCount} voice(s) visible to 32-bit hosts", null, null);

        string why = !s.X86RuntimeInstalled
            ? $"the 32-bit .NET {DotNetRuntime.RequiredMajor} runtime is not installed"
            : !s.X86TokensPresent
                ? "voice tokens are missing from the 32-bit registry view"
                : "the engine is not registered in the 32-bit CLSID view";

        return new(
            "32-bit SAPI clients",
            CheckSeverity.Error,
            Ok: false,
            Detail: $"NO voices — {why}",
            FixHint: !s.X86RuntimeInstalled
                ? $"Install the x86 runtime, then press Repair all:  {DotNetRuntime.WingetCommand(DotNetRuntime.Arch.X86)}"
                : "Press Repair all (UAC required to write the 32-bit voice tokens).",
            Repair: s.X86RuntimeInstalled
                ? async (log, ct) => await Task.Run(() => Registration.Register(msg => log?.Report(msg)) == 0, ct)
                // No Repair while the runtime is absent: registering would make the
                // voices appear and then fail on first Speak, which sends the user
                // hunting an engine bug instead of a missing download.
                : null,
            RepairKey: s.X86RuntimeInstalled ? "register" : null);
    }

    private static CheckResult X64ComHostFileCheck(Registration.State s) => new(
        "x64 engine COM host",
        CheckSeverity.Error,
        File.Exists(s.X64ComHostPath),
        File.Exists(s.X64ComHostPath) ? s.X64ComHostPath : $"missing: {s.X64ComHostPath}",
        "Reinstall: re-extract the ZIP over this folder.",
        Repair: null);

    // Required, like the x64 one. pack-zip.ps1 always ships engine\x86, because
    // most SAPI clients (Balabolka, NVDA's SAPI 5 driver, Lingoes) are 32-bit, so
    // a missing x86 COM host is a damaged install, not a build without x86. It
    // used to read "(not shipped)" and pass, through `!exists || exists` (the
    // flag is File.Exists of the same path), and every other x86 row skips when
    // it is missing: nothing on the Status tab could notice. Found on the
    // Windows VM, round 5d, 2026-11-20.
    private static CheckResult X86ComHostFileCheck(Registration.State s) => new(
        "x86 engine COM host",
        CheckSeverity.Error,
        s.X86ComHostExists,
        s.X86ComHostExists ? s.X86ComHostPath
            : $"missing: {s.X86ComHostPath} (32-bit SAPI clients cannot use the voices)",
        "Reinstall: re-extract the ZIP over this folder.",
        Repair: null);

    private static CheckResult HklmTokensCheck(Registration.State s) => new(
        "HKLM voice tokens (SAPI5 + OneCore)",
        CheckSeverity.Error,
        s.TokensComplete,
        s.TokensComplete
            // Says which views, because "all 10 voices registered" was true of the
            // 64-bit view alone and read as "registered everywhere" — on a machine
            // where no 32-bit client could see a single one.
            ? $"all {s.ExpectedVoiceCount} voice(s) registered — 64-bit{(s.X86TokensPresent ? " and 32-bit" : " only, NOT 32-bit")}"
            : "missing or stale — run Repair (UAC required)",
        "Repair will elevate and rewrite the tokens.",
        Repair: async (log, ct) => await Task.Run(() =>
        {
            int rc = Registration.Register(msg => log?.Report(msg));
            return rc == 0;
        }, ct),
        RepairKey: "register");

    private static CheckResult HkcuClsidX64Check(Registration.State s) => new(
        "COM CLSID InprocServer32 (x64)",
        CheckSeverity.Error,
        s.ClsidX64Correct,
        s.ClsidX64Correct ? s.X64ComHostPath : "missing or pointing to wrong path",
        "Repair will rewrite this from BaseDir.",
        Repair: async (log, ct) => await Task.Run(() =>
        {
            int rc = Registration.Register(msg => log?.Report(msg));
            return rc == 0;
        }, ct),
        RepairKey: "register");

    private static CheckResult HkcuClsidX86Check(Registration.State s) => new(
        "COM CLSID InprocServer32 (x86)",
        s.X86Available ? CheckSeverity.Warning : CheckSeverity.Info,
        Ok: s.ClsidX86Correct,
        // "(skipped)" used to render as a pass. It is a pass for *this* row — we
        // did what we intended — but the reason belongs in the text, because the
        // consequence is that 32-bit hosts get nothing. The blunt version of that
        // is the "32-bit SAPI clients" row below.
        Detail: !s.X86Available
            ? (s.X86ComHostExists
                ? "not registered — 32-bit runtime missing (see below)"
                : "(skipped — the x86 engine is missing, see x86 engine COM host)")
            : s.ClsidX86Correct ? s.X86ComHostPath : "missing or pointing to wrong path",
        FixHint: "Repair will rewrite from BaseDir.",
        Repair: async (log, ct) => await Task.Run(() =>
        {
            int rc = Registration.Register(msg => log?.Report(msg));
            return rc == 0;
        }, ct),
        RepairKey: "register");

    /// <summary>
    /// Says who can use the voices, because the answer is invisible otherwise:
    /// with a this-user registration, another account lists the voices (the
    /// tokens are machine-wide) and gets silence (review item 11).
    /// Also checks whether an all-users HKLM registration is stale (#142).
    /// </summary>
    private static CheckResult ScopeCheck(Registration.State s)
    {
        var scope = Registration.RegisteredScope();
        if (scope == RegistrationScope.AllUsers && Registration.HklmRegistrationIssue(s) is { } issue)
        {
            return new(
                "Registered for",
                CheckSeverity.Warning,
                Ok: false,
                Detail: $"all users — stale: {issue}",
                FixHint: "Run Repair (UAC required) to update the HKLM all-users registration to this folder.",
                Repair: async (log, ct) => await Task.Run(() =>
                {
                    int rc = Registration.Register(msg => log?.Report(msg), scope: RegistrationScope.AllUsers);
                    return rc == 0;
                }, ct),
                RepairKey: "register");
        }
        return new(
            "Registered for",
            CheckSeverity.Info,
            Ok: true,
            Detail: scope switch
            {
                RegistrationScope.AllUsers => "all users of this PC",
                RegistrationScope.CurrentUser => "this user only — other accounts see the voices but cannot use them",
                _ => "not registered yet",
            },
            FixHint: "To change it: VibeSuperTonic.exe --register --all-users, or --register --this-user.",
            Repair: null);
    }

    private static CheckResult BaseDirRecordedCheck(Registration.State s) => new(
        "BaseDir tracking",
        CheckSeverity.Warning,
        s.BaseDirRecorded,
        s.BaseDirRecorded ? s.BaseDir : "out of sync with current location",
        "Repair will record the current folder.",
        Repair: async (log, ct) => await Task.Run(() =>
        {
            int rc = Registration.Register(msg => log?.Report(msg));
            return rc == 0;
        }, ct),
        RepairKey: "register");

    internal static CheckResult ModelsCheck(Registration.State s)
    {
        var installedVoices = Voices.DiscoverInstalled(s.BaseDir);
        var engines = installedVoices.Select(v => Voices.EngineDisplayName(v.Engine))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Any installed engine satisfies readiness: users who install Apache-2.0/MIT
        // voices (Kokoro, Phonon, BlueTTS, Phonikud) must NOT be forced to download
        // Supertonic 3 (OpenRAIL-M).
        if (installedVoices.Count > 0)
        {
            return new(
                "Voice engines & models",
                CheckSeverity.Info,
                Ok: true,
                Detail: $"{installedVoices.Count} voice(s) ready ({string.Join(", ", engines)})",
                FixHint: null,
                Repair: null);
        }

        var manifest = Manifest.TryLoad(s.BaseDir);
        if (manifest is null)
        {
            bool anyModel = Voices.HasAnyInstalledEngine(s.BaseDir);
            return new(
                "Voice engines & models",
                CheckSeverity.Warning,
                Ok: anyModel,
                Detail: anyModel ? "present (no manifest to verify hashes)" : "no voices installed yet",
                FixHint: "Open the Voices tab to install Kokoro, Phonon, BlueTTS, Phonikud Hebrew, or Supertonic 3 voices.",
                Repair: null);
        }

        var missing = manifest.Files
            .Where(f => !File.Exists(Path.Combine(s.BaseDir, f.Path)))
            .ToArray();
        bool ok = missing.Length == 0;
        return new(
            "Voice engines & models",
            CheckSeverity.Error,
            ok,
            ok ? $"{manifest.Files.Count} files present" : $"no voices installed yet ({missing.Length} Supertonic files absent)",
            "Open the Voices tab to install Kokoro, Phonon, BlueTTS, or Phonikud Hebrew (Apache-2.0 / MIT), or confirm Repair to download Supertonic 3 (OpenRAIL-M).",
            Repair: async (log, ct) =>
            {
                // Core has no way to ask Windows who holds a file, so the
                // Restart Manager probe is supplied from this side (R-12: the
                // Windows-only machinery stays Windows-side).
                var dl = new ModelDownloader(s.BaseDir, manifest, DescribeLockHolders);
                bool downloaded = await dl.EnsureAllAsync(log, ct);
                if (downloaded)
                {
                    foreach (var v in Voices.DiscoverInstalled(s.BaseDir))
                    {
                        MeasurementStateStore.TryMarkNeedsMeasurement(
                            DataPaths.MeasurementStateFilePath, v.QualifiedId, "downloaded", out _);
                    }
                }
                return downloaded;
            },
            NeedsConsent: !ok,
            RepairKey: "models",
            ConsentPrompt: ok
                ? null
                : "No voices are installed yet.\n\n" +
                  "Repair can download the Supertonic 3 voice pack (~260 MB) distributed by Supertone, Inc. under the OpenRAIL-M licence " +
                  $"({SupertonicVoiceInstaller.LicenceUrl}). Every file is verified with SHA-256.\n\n" +
                  "If you prefer Apache-2.0 or MIT voices (Kokoro 82M, Phonon 31M, BlueTTS V3, or Phonikud Hebrew), click No and install from the Voices tab instead.\n\n" +
                  "Download and install Supertonic 3 now?");
    }

    internal static CheckResult VoiceStylesCheck(Registration.State s)
    {
        string modelsRoot = Path.Combine(s.BaseDir, "models");
        bool hasSupertonicOnnx = Voices.IsSupertonicModelInstalled(modelsRoot);
        var installedVoices = Voices.DiscoverInstalled(s.BaseDir);

        if (!hasSupertonicOnnx && installedVoices.Count == 0)
        {
            return new(
                "Installed voice assets",
                CheckSeverity.Info,
                Ok: true,
                Detail: "no Supertonic model installed (install any voice engine from the Voices tab)",
                FixHint: null,
                Repair: null);
        }

        if (!hasSupertonicOnnx && installedVoices.Count > 0)
        {
            return new(
                "Installed voice assets",
                CheckSeverity.Info,
                Ok: true,
                Detail: $"{installedVoices.Count} non-Supertonic voice(s) verified",
                FixHint: null,
                Repair: null);
        }

        var installedStyles = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Supertonic)
            .Snapshot().InstalledVoices;
        bool ok = installedStyles.Count > 0;
        return new(
            "Voice style files",
            CheckSeverity.Error,
            ok,
            ok
                ? $"{installedStyles.Count} Supertonic voice style(s) verified"
                : $"no Supertonic voice style JSON files found under {Path.Combine(modelsRoot, SupertonicVoiceInstaller.StylesFolderName)}",
            ok ? null : "Open the Voices tab to install a Supertonic voice style.",
            null);
    }

    internal static CheckResult BlueTtsPolyg2pCheck(Registration.State s)
    {
        string modelsRoot = Path.Combine(s.BaseDir, "models");
        bool hasBlueTts = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.BlueTts)
            .Snapshot().InstalledVoices.Count > 0;
        if (!hasBlueTts)
            return new("BlueTTS G2P native library (polyg2p.dll)", CheckSeverity.Info, true,
                "not needed (no BlueTTS voices installed)", null, null);

        string x64Dll = Path.Combine(s.BaseDir, "engine", "x64", "polyg2p.dll");
        string x86Dll = Path.Combine(s.BaseDir, "engine", "x86", "polyg2p.dll");
        bool x64Ok = File.Exists(x64Dll);
        bool x86Ok = !s.X86ComHostExists || File.Exists(x86Dll);
        bool ok = x64Ok && x86Ok;
        return new(
            "BlueTTS G2P native library (polyg2p.dll)",
            CheckSeverity.Error,
            ok,
            ok ? "present (x64" + (s.X86ComHostExists ? " + x86)" : ")")
               : $"missing: {(!x64Ok ? x64Dll : x86Dll)}",
            "Re-extract the release ZIP over this folder.",
            Repair: null);
    }

    private static CheckResult EngineDllWritableCheck(Registration.State s)
    {
        var paths = new[] { s.X64ComHostPath, s.X86ComHostPath }.Where(File.Exists).ToArray();
        if (paths.Length == 0)
            return new("Engine DLLs writable", CheckSeverity.Info, true, "(no engine DLLs present)", null, null);

        var holders = LockProbe.GetHolders(paths);
        if (holders.Count == 0)
            return new("Engine DLLs writable", CheckSeverity.Info, true, "no SAPI client is using the engine", null, null);

        var who = string.Join(", ", holders.Select(h => $"{h.FriendlyName} (PID {h.Pid})"));
        return new(
            "Engine DLLs writable",
            CheckSeverity.Warning,
            Ok: false,
            Detail: $"In use by: {who}",
            FixHint: "Close the listed program(s) before running Repair or replacing model files.",
            Repair: null);
    }

    /// <summary>
    /// Who is holding a model file open, or null when nobody is. Shaped for
    /// Core's <c>FileLockDescriber</c>.
    /// </summary>
    private static string? DescribeLockHolders(string path)
    {
        if (LockProbe.IsWritable(path)) return null;
        var holders = LockProbe.GetHolders(path);
        return holders.Count > 0
            ? string.Join(", ", holders.Select(h => $"{h.FriendlyName} (PID {h.Pid})"))
            : "(unknown processes)";
    }
}
