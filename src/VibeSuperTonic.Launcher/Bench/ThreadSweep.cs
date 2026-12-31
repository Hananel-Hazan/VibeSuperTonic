using System.Globalization;
using System.Text.Json;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Launcher.Host;
using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Launcher.Bench;

/// <summary>One configuration the sweep will try.</summary>
/// <param name="Threads">Intra-op threads to ask ORT for. 0 is <see cref="CpuBudget.Auto"/>.</param>
/// <param name="Provider">"cpu" or "directml".</param>
internal sealed record SweepCandidate(int Threads, string Provider)
{
    public bool IsGpu => Provider == ThreadSweep.DirectMlProvider;

    /// <summary>How this row is named to a human.</summary>
    public string Label => IsGpu
        ? "DirectML"
        : Threads == CpuBudget.Auto ? "auto" : Threads.ToString();
}

/// <summary>What a sweep produced, including the reasons it produced nothing.</summary>
/// <param name="Profile">Null when the sweep refused to run or nothing could be measured.</param>
/// <param name="Notes">Everything the user needs to know to read the table honestly.</param>
/// <param name="Refusal">Set when the sweep declined to start, with the reason.</param>
internal sealed record SweepOutcome(
    BenchmarkProfile? Profile,
    IReadOnlyList<string> Notes,
    string? Refusal = null);

/// <summary>
/// The sweep a Windows machine runs on itself to find its own thread count and
/// execution provider — the Windows half of
/// <see href="LINUX-PORT-PLAN.md">Phase 8a</see>, and phase W1 of the Windows plan.
///
/// <para><b>Why this is measured rather than derived.</b> The cost curve is not
/// monotonic. Measured by hand on a 20-thread i7-12800H, four threads beat ORT's
/// own pick on wall clock while using a quarter of the machine, and eight was the
/// worst row on the board — slower than two. No amount of reasoning from a core
/// count recovers that shape, which is why <c>OnnxThreads</c> defaulting to 0 has
/// been a guess since the first release.</para>
///
/// <para><b>Why it cannot reuse <see cref="BenchmarkSweep.Run"/>.</b> Core's sweep
/// times <c>ISynthesizer.Synthesize</c> with a stopwatch, and Windows has nothing
/// to time: the engine is a COM in-process server, this process is self-contained
/// single-file, and driving ONNX here access-violates
/// (<see cref="RenderHostProcess"/>). Worse, a stopwatch would be the wrong
/// instrument even if it worked — the engine paces its writes to real time so live
/// playback keeps its trailing words, and it cannot tell a file render from an
/// audio device, so wall-clock time through SAPI is pinned near the audio length
/// for every configuration. The engine measures its own throughput and publishes
/// it as <c>RollingRtf</c>; that is what these rows are built from.</para>
///
/// <para>What <em>is</em> shared with Linux is everything that can be wrong in a
/// way nobody notices: the candidate list, the pick rule, the tie band, the
/// staleness rules, the median and the spread, and the file the answer is written
/// to. Those are Core's, unchanged.</para>
///
/// <para><b>One persistent host, per-candidate in-memory overrides.</b> Previously
/// the sweep mutated live <c>settings.json</c> and spawned a fresh
/// <c>VibeSuperTonic.RenderHost.exe</c> per candidate row. Now
/// <see cref="RunAsync"/> drives all candidates over a single
/// <c>RenderHost --persistent</c> child session, passing each candidate's
/// configuration in-memory via <c>OverrideSettings</c> (which the child applies
/// through its private <c>VST_SETTINGS_OVERRIDE</c> temp file) without ever
/// mutating live <c>settings.json</c>. The engine's reported <c>onnxThreads</c>
/// and provider are still verified against the request on every row.</para>
/// </summary>
internal static class ThreadSweep
{
    public const string CpuProvider = "cpu";
    public const string DirectMlProvider = "directml";

    /// <summary>
    /// Timed runs per configuration.
    ///
    /// <para><b>Three, and five was tried on hardware and made it worse.</b>
    /// Linux times <c>Synthesize</c> directly and measured 15–18% run-to-run.
    /// Windows can only see the engine's own <c>RollingRtf</c> through a paced SAPI
    /// render, and three sweeps on real hardware measured row spreads of 3–556%.
    /// The CPU rows did not reproduce: the fastest was 2 threads, then 3, then 4.
    /// That is 8a's failure on a new platform for a new reason.</para>
    ///
    /// <para>Raising the count only helps when the noise is sampling variance, and
    /// it is not. Over a multi-minute sweep the ambient load on a working desktop
    /// drifts, so a longer sweep straddles more of that drift: the five-run attempt
    /// produced the worst row of all three (556% spread, one run having stalled
    /// outright) and took 442 s against 327 s. "Take more samples" is the reflex
    /// this paragraph exists to stop the next person repeating.</para>
    ///
    /// <para><b>DirectML was the steady row throughout</b> — 1405, 1370 and 1292 ms
    /// across the three sweeps, fastest overall in two of them — precisely because
    /// the GPU is the one part of this machine nothing else on the desktop is
    /// competing for.</para>
    ///
    /// <para><b>The real fix is not a sample count.</b> Every render is paced to
    /// real time by the engine, so a 4.9 s sample costs ~6 s of wall clock to
    /// measure ~1.2 s of compute — which is also why the sweep is long enough to
    /// drift. An unpaced bench path would buy fifteen runs in less time than three
    /// cost here, and shrink the window over which the machine can change its mind.
    /// That is engine work, on the shipping platform, and it belongs in its own
    /// change rather than at the end of this one.</para>
    /// </summary>
    public const int RunsPerCandidate = 3;

    /// <summary>
    /// Untimed full-length renders before timing starts, on top of the render
    /// helper's own short warm-up.
    ///
    /// <para><b>Two, and the number was measured rather than chosen.</b> Seven
    /// consecutive timed runs of the same sample in one warm process, i7-12800H,
    /// 2026-08-19: 0.287, 0.261, 0.250, 0.248, 0.233, 0.248, 0.232. The first two
    /// are still settling — the helper's short warm-up phrase pays COM activation
    /// and the model load, but not the arena growth and clock ramp a full-length
    /// utterance provokes. From run 3 the numbers hold to about 7%.</para>
    ///
    /// <para>Without this the first timed run of every row is inflated by the same
    /// decay, the medians all land mid-curve, and the sweep orders its rows by how
    /// far through settling each one happened to be. It would have looked exactly
    /// like a measurement — and the spread would have reported ~50–100% for every
    /// row, which is the only reason it was caught.</para>
    /// </summary>
    public const int WarmupsPerCandidate = 2;

    /// <summary>
    /// Busy-percentage at or above which the sweep refuses to run unaided.
    ///
    /// <para><b>25, and it is deliberately NOT the Linux guard's 15.</b> It shipped
    /// as 15 on 2026-08-19 to match, and refused two of the first three sweeps on
    /// an ordinary working desktop — the exact failure the Linux note warns about,
    /// where a guard that fires on an idle machine gets its override ticked
    /// permanently and stops guarding anything.</para>
    ///
    /// <para>Measured with this guard's own instrument, twelve consecutive 1 s
    /// windows on the development machine at rest (browser and a dictionary open,
    /// nothing running):</para>
    ///
    /// <code>
    /// 12.5  12.2  10.6  10.6  14.6  16.6  11.1  11.6  9.7  8.4  12.8  15.0
    /// min 8.4   median 11.6   max 16.6
    /// </code>
    ///
    /// <para>A 15% threshold sits inside that distribution and fires on roughly one
    /// resting sample in six. 25% clears the observed maximum with margin while
    /// staying far below anything that actually competes for cores — a compile, an
    /// encode or a game pegs several of them and reads far higher.</para>
    ///
    /// <para><b>Why the platforms legitimately differ.</b> Windows measured 8–17%
    /// where Linux measured 5–9% over the same window length, and the two are not
    /// even the same instrument: <c>GetSystemTimes</c> against <c>/proc/stat</c>.
    /// Perfmon's own counter reported a 10.3% median on this machine at the same
    /// moment this one read 11.6%, so the number is instrument-specific as well as
    /// platform-specific. Copying the constant across would have been the tidier
    /// mistake — [trap 15] in the port plan is precisely that a threshold is a
    /// claim about the world, and only the world can check it.</para>
    /// </summary>
    public const double LoadGuardPercent = 25;

    /// <summary>
    /// What the sweep did not vary, recorded onto every profile it writes.
    ///
    /// <para>A number with no stated scope reads as a number that considered
    /// everything. This one did not consider inter-op threads, ORT's spin
    /// behaviour, or the DirectML device — and it deliberately tries only one
    /// thread count on the GPU, because the question asked of a GPU row is whether
    /// the provider wins at all, not which thread count suits it.</para>
    /// </summary>
    public static readonly IReadOnlyList<string> NotVaried =
    [
        "inter-op threads (held at the configured value)",
        "ORT thread spin behaviour",
        "TotalStep (taken from settings)",
        "DirectML device id (held at the configured value)",
        "intra-op threads on the DirectML row (auto only)",
    ];

    /// <summary>
    /// Every configuration worth trying on this machine.
    ///
    /// <para>The CPU counts are Core's list, so the two platforms sweep the same
    /// shape. DirectML gets exactly one row, at auto: its ops run on the GPU, so
    /// the intra-op count mostly governs the CPU fallback ops, and sweeping seven
    /// GPU rows would double a sweep that is already minutes long to answer a
    /// question nobody asked.</para>
    /// </summary>
    public static IReadOnlyList<SweepCandidate> Candidates(int processorCount, bool includeGpu)
    {
        var list = BenchmarkSweep.Candidates(processorCount)
            .Select(t => new SweepCandidate(t, CpuProvider))
            .ToList();

        if (includeGpu) list.Add(new SweepCandidate(CpuBudget.Auto, DirectMlProvider));
        return list;
    }

    /// <summary>
    /// Measure every candidate, pick one, and write the profile.
    ///
    /// <para>Candidate configurations are sent to a single persistent
    /// <c>RenderHost --persistent</c> session via per-request overrides without
    /// mutating live <c>settings.json</c>.</para>
    /// </summary>
    public static async Task<SweepOutcome> RunAsync(
        string voiceId,
        bool includeGpu,
        bool force,
        IProgress<string>? log,
        IProgress<BenchmarkProgress>? onRow,
        CancellationToken ct)
    {
        RenderHostProcess.EnsureAvailable();

        var notes = new List<string>();

        // Measure the machine BEFORE touching anything. A sweep run while a build
        // is going picks a profile shaped by the build and then keeps it, with a
        // timestamp, looking every bit as authoritative as a good one.
        double load = await MachineFacts.IdleCpuPercentAsync(cancellationToken: ct);
        if (load >= LoadGuardPercent && !force)
        {
            return new SweepOutcome(null, notes,
                $"This machine is {load:F0}% busy. A sweep run now measures whatever else is running, " +
                "and the result would be saved with a timestamp as if it were sound. " +
                "Close what is working and try again, or tick \"Measure anyway\".");
        }

        if (load >= LoadGuardPercent)
            notes.Add($"Measured with the machine {load:F0}% busy (forced): treat the table as indicative.");
        else if (load < 0)
            notes.Add("The machine's load before the sweep could not be read, so it is unknown rather than low.");

        var settings = EngineSettingsRegistry.Load();
        var effective = settings.ResolveFor(voiceId);
        var activeEngine = WindowsSapiVoices.ResolveVoiceEngine(voiceId, DataPaths.BaseDir);
        var desc = EngineCapabilities.For(activeEngine);
        string activePrecision = WindowsSapiVoices.ResolveInstalledPrecision(activeEngine, MachineFacts.ModelsRoot, effective.Precision);
        // Stamp global settings.TotalStep (and clear scoped TotalStep during Measure below)
        // so the saved profile genuinely measures at global TotalStep and matches the
        // staleness checks in BenchmarkProfileCache, MachineSweepPanel, Checks, and InferenceReport.
        var machine = MachineFacts.Current(
            MachineFacts.ModelsRoot, settings.TotalStep, voiceId, effective.Language,
            desc.Key, activePrecision, Math.Max(load, 0));
        string sampleText = SampleTextForVoice(voiceId);

        bool gpuAllowedForEngine = includeGpu
            && EngineExecutionPolicy.IsGpuEligible(desc, activePrecision, ExecutionProviders.DirectMl);
        var candidates = Candidates(machine.LogicalProcessors, gpuAllowedForEngine);
        log?.Report($"Sweeping {candidates.Count} configurations on {machine.LogicalProcessors} logical processors " +
                    $"({machine.Cpu}), TotalStep {machine.TotalStep}, voice {voiceId}.");

        var rows = new List<BenchmarkRow>(candidates.Count);
        double sampleSeconds = 0;
        bool anyPacedRow = false;

        using var hostState = new PersistentSweepState();
        for (int i = 0; i < candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var (row, seconds, unpaced) = await Task.Run(
                () => Measure(candidates[i], settings, voiceId, sampleText, hostState, log, ct), ct);

            rows.Add(row);
            if (seconds > 0) sampleSeconds = seconds;
            if (unpaced == false) anyPacedRow = true;
            onRow?.Report(new BenchmarkProgress(i + 1, candidates.Count, row));
        }

        foreach (var failed in rows.Where(r => r.Failed))
            notes.Add($"{failed.Label}: {failed.Error}");

        // Noted, not failed — and the distinction is the point. A row measured
        // through the pacing is still a real measurement of a real
        // configuration; it is just slower to take and noisier than it needed to
        // be. That is not the same class of problem as a thread count that never
        // reached ORT, which produces numbers describing a configuration nobody
        // asked for, and which is discarded above. Refuse what is fictional;
        // annotate what is merely worse.
        if (anyPacedRow)
            notes.Add(
                "The engine rendered these rows paced to real time — it is older than the Control Panel " +
                "and does not know how to skip the pacing. The sweep is valid, but each row cost about " +
                "five times the wall clock it needed to and carries more run-to-run noise as a result. " +
                "Close every SAPI client (readers, dictionaries, the browser) and re-extract the release " +
                "so the engine is replaced too, then re-run for a tighter answer.");

        var pick = BenchmarkSweep.PickAcross(rows, machine.LogicalProcessors);
        if (pick is null)
        {
            notes.Add("Nothing could be measured, so there is nothing to pick and nothing was saved.");
            return new SweepOutcome(null, notes);
        }

        var profile = new BenchmarkProfile(
            Threads: pick.Threads,
            Provider: pick.Provider,
            // Round-trip format: read by a machine before it is read by a person,
            // and a locale-formatted date in a portable folder is a date that
            // parses differently on the machine it moves to.
            MeasuredUtc: DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Machine: machine,
            Table: rows,
            NotVaried: NotVaried,
            SampleSeconds: sampleSeconds,
            TieBand: BenchmarkSweep.TieBandFraction);

        // The comparison 8a got wrong, made by looking rather than by remembering.
        if (!profile.BandClearsNoise)
            notes.Add(
                $"The runs varied by up to {profile.MaxSpread:P0} while the tie band is " +
                $"{profile.TieBand:P0} — so rows inside the band were separated by noise, not by speed. " +
                "The pick is still the quietest of the fast rows, but re-run on a quieter machine " +
                "before treating a close result as a finding.");

        string path = DataPaths.BenchmarkFilePath;
        if (!BenchmarkStore.TrySaveFor(path, profile, out string? saveError))
            notes.Add($"Could not save the profile to {path}: {saveError}. " +
                      "The measurement above is still correct; it just will not survive a restart.");
        else
            notes.Add($"Saved to {path}.");

        notes.Add(
            "ORT sizes its thread pool when the session is built, so this applies to SAPI clients " +
            "started from now on. A reader that is already running keeps the session it has.");

        return new SweepOutcome(profile, notes);
    }

    internal static EngineSettings BuildCandidateSettings(
        EngineSettings baseline, SweepCandidate candidate, string voiceId)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        var settings = baseline.Clone();
        settings.OnnxThreads = candidate.Threads;
        settings.UseDirectML = candidate.IsGpu;
        var parsedVoice = VoiceId.Parse(voiceId);
        string engineKey = SettingsScope.EngineNameFor(parsedVoice);
        if (settings.PerEngine.TryGetValue(engineKey, out var pe))
        {
            pe.OnnxThreads = null;
            pe.TotalStep = null;
        }
        foreach (string key in new[] { voiceId, SettingsScope.KeyFor(parsedVoice), parsedVoice.Bare })
        {
            if (settings.PerVoice.TryGetValue(key, out var pv))
            {
                pv.OnnxThreads = null;
                pv.TotalStep = null;
            }
        }
        return settings;
    }

    internal static PersistentRenderRequest BuildPersistentBenchRequest(
        string voiceId,
        string sampleText,
        string? telemetryDir,
        int runs,
        int warmups,
        EngineSettings candidateSettings)
    {
        var overrideElem = JsonSerializer.SerializeToElement(
            candidateSettings, EngineSettingsJsonContext.Default.EngineSettings);
        return new PersistentRenderRequest
        {
            Cmd = "bench",
            Voice = voiceId,
            Text = sampleText,
            TelemetryDir = telemetryDir,
            Runs = runs,
            Warmups = warmups,
            Unpaced = true,
            NoProfile = true,
            OverrideSettings = overrideElem,
        };
    }

    private sealed class PersistentSweepState : IDisposable
    {
        public PersistentRenderHostSession? Session { get; set; }
        public bool Disabled { get; set; }

        public PersistentRenderHostSession? EnsureSession(IProgress<string>? log)
        {
            if (Disabled) return null;
            if (Session is not null && Session.IsAlive) return Session;
            ResetSession();
            try
            {
                Session = RenderHostProcess.StartPersistent(log);
                return Session;
            }
            catch (Exception ex)
            {
                log?.Report($"Persistent render helper unavailable ({ex.Message}); falling back to one-shot override mode.");
                Disabled = true;
                return null;
            }
        }

        public void ResetSession()
        {
            try { Session?.Dispose(); } catch { }
            Session = null;
        }

        public void Dispose() => ResetSession();
    }

    private static void RunOneShotWithOverride(
        EngineSettings candidateSettings,
        string voiceId,
        string sampleText,
        IProgress<string>? log,
        CancellationToken ct,
        Action<string> onLine)
    {
        string overridePath = Path.Combine(
            Path.GetTempPath(), $"vst_sweep_override_{Guid.NewGuid():N}.json");
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
                candidateSettings, EngineSettingsJsonContext.Default.EngineSettings);
            File.WriteAllBytes(overridePath, bytes);
            var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["VST_SETTINGS_OVERRIDE"] = overridePath,
            };

            RenderHostProcess.RunWithText(
                new[]
                {
                    "--mode", "bench",
                    "--voice", voiceId,
                    "--telemetry", DataPaths.SessionsDir,
                    "--runs", RunsPerCandidate.ToString(CultureInfo.InvariantCulture),
                    "--warmups", WarmupsPerCandidate.ToString(CultureInfo.InvariantCulture),
                    "--unpaced",
                    "--no-profile",
                },
                sampleText, log, ct, progress: null, onLine: onLine, envOverrides: env);
        }
        finally
        {
            try { File.Delete(overridePath); } catch { }
        }
    }

    /// <summary>
    /// One configuration, measured over the persistent render-helper session
    /// (falling back cleanly to one-shot with <c>VST_SETTINGS_OVERRIDE</c> if
    /// needed) without mutating live <c>settings.json</c>.
    /// </summary>
    /// <returns>
    /// The row, the sample's audio duration, and whether the engine confirmed it
    /// rendered unpaced — <c>null</c> where the run never got far enough to say,
    /// which is a different thing from saying no.
    /// </returns>
    private static (BenchmarkRow Row, double SampleSeconds, bool? Unpaced) Measure(
        SweepCandidate candidate,
        EngineSettings baselineSettings,
        string voiceId,
        string sampleText,
        PersistentSweepState hostState,
        IProgress<string>? log,
        CancellationToken ct)
    {
        log?.Report($"— {candidate.Label} ({candidate.Provider}) …");

        var candidateSettings = BuildCandidateSettings(baselineSettings, candidate, voiceId);
        var metrics = new Benchmark.Metrics();
        bool dmlAppended = false;
        bool dmlFellBack = false;
        string? dmlFailure = null;

        void OnLine(string line)
        {
            metrics.Absorb(line);

            // The engine announces its provider on stdout and falls back to CPU in
            // silence otherwise. Without reading this back, a machine with no DX12
            // device produces a "DirectML" row that is really a CPU row — the one
            // outcome that would make the GPU question look answered when it was
            // not even asked.
            if (line.Contains("DirectML provider appended", StringComparison.OrdinalIgnoreCase))
                dmlAppended = true;
            else if (line.Contains("DirectML init failed", StringComparison.OrdinalIgnoreCase))
                dmlFailure = line.Trim();
            else if (line.Contains("DirectML device-loss", StringComparison.OrdinalIgnoreCase)
                     || line.Contains("falling back to CPU", StringComparison.OrdinalIgnoreCase))
            {
                dmlFellBack = true;
                dmlFailure ??= line.Trim();
            }
        }

        try
        {
            var session = hostState.EnsureSession(log);
            if (session is not null)
            {
                try
                {
                    var req = BuildPersistentBenchRequest(
                        voiceId, sampleText, DataPaths.SessionsDir,
                        RunsPerCandidate, WarmupsPerCandidate, candidateSettings);
                    session.Execute(req, log, ct, progress: null, onLine: OnLine);
                }
                catch (PersistentRenderHostTransportException tex)
                {
                    hostState.ResetSession();
                    if (tex.ExitCode == 2)
                        hostState.Disabled = true;
                    log?.Report($"Persistent render helper interrupted ({tex.Message}); retrying row with one-shot override.");
                    RunOneShotWithOverride(candidateSettings, voiceId, sampleText, log, ct, OnLine);
                }
            }
            else
            {
                RunOneShotWithOverride(candidateSettings, voiceId, sampleText, log, ct, OnLine);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // One configuration failing is not the sweep failing. A machine that
            // cannot build a session at 8 threads still deserves an answer about
            // the counts that worked, and the row records why rather than
            // vanishing — a gap in the table reads as "not tried".
            return (Failed(candidate, $"{ex.GetType().Name}: {ex.Message}"), 0, null);
        }

        // Did the engine actually honour --unpaced? An engine built before the
        // unpaced path existed ignores the request and renders paced: same rows,
        // same shape, six times the wall clock and the old noise. Since the
        // engine is precisely the binary a half-finished upgrade leaves behind
        // (trap 16 — a running reader holds engine\x64 or engine\x86 open and
        // the copy fails there alone), the sweep asks rather than assumes.
        //
        // No line at all means the RENDER HELPER is the old one, which is the
        // same diagnosis from the other end.
        var unpacedReports = metrics.GetAll("unpaced");
        bool? unpaced = unpacedReports.Count == 0 ? null : unpacedReports.All(v => v > 0);

        var dmlReports = metrics.GetAll("directml");
        bool dmlConfirmed = dmlAppended || (dmlReports.Count > 0 && dmlReports.All(v => v > 0));
        bool dmlTelemetryFellBack = dmlReports.Count > 0 && dmlReports.Any(v => v <= 0);
        if (candidate.IsGpu && (!dmlConfirmed || dmlFellBack || dmlTelemetryFellBack))
            return (Failed(candidate, dmlFailure ?? "DirectML did not stay active on this machine, so the run fell back to the CPU. Nothing was measured about the GPU."), 0, unpaced);

        var rtfs = metrics.GetAll("engineRtf").Where(v => v > 0).ToList();
        var cpuSeconds = metrics.GetAll("cpuSeconds").ToList();
        double audioSeconds = metrics.Get("audioSeconds");

        if (rtfs.Count == 0)
            return (Failed(candidate,
                "the engine reported no synthesis rate — its telemetry was unreadable, " +
                "so this configuration produced audio but no measurement"), audioSeconds, unpaced);

        // A row with no audio behind it would compute a cost of zero, and zero is
        // the fastest number there is. Pick already refuses rows at zero, but a
        // zero row still SHOWS as the best line in the table, which is worse than
        // showing as the failure it is.
        if (audioSeconds <= 0)
            return (Failed(candidate,
                "the rendered sample had no audio in it, so there is nothing to have been fast at"), 0, unpaced);

        // The guard that covers the row the thread check cannot. A profile
        // substituted for the settings replaces the whole configuration —
        // threads AND provider — and the "auto" candidate is the one it targets,
        // because auto is spelled with the same 0 that asks for the profile.
        // Discarded rather than recorded: a baseline that is really the previous
        // sweep's answer is the reason no two sweeps agreed.
        if (metrics.GetAll("profileApplied").Any(v => v > 0))
            return (Failed(candidate,
                "the engine built this session from the stored benchmark profile instead of the settings " +
                "under test, so this row describes the last sweep's answer rather than this configuration. " +
                "The engine is older than the Control Panel — re-extract the release with every SAPI client closed."),
                audioSeconds, unpaced);

        // The guard against the shared-session trap. Every way in which the
        // requested thread count could fail to reach ORT has the same symptom: a
        // full table whose rows all describe one configuration. Auto is exempt
        // because the engine reports the count ORT chose, not the 0 we asked for
        // — which is precisely why the profile check above exists.
        double reported = metrics.Get("onnxThreads");
        if (!candidate.IsGpu && candidate.Threads != CpuBudget.Auto && reported > 0 && (int)reported != candidate.Threads)
            return (Failed(candidate,
                $"asked the engine for {candidate.Threads} threads and it reported building with {reported:F0}. " +
                "The row is discarded rather than recorded, because a sweep that measures the same " +
                "configuration repeatedly looks exactly like a sweep that worked."), audioSeconds, unpaced);

        // Cost of the sample, from the engine's own rate rather than from a wall
        // clock the pacing has flattened. Same units as the Linux table so the two
        // can be read side by side; the ranking is unchanged by the conversion
        // because the sample is fixed.
        var computeMs = rtfs.Select(rtf => rtf * audioSeconds * 1000.0).ToList();
        double medianComputeMs = Measurement.Median(computeMs);
        double medianCpu = cpuSeconds.Count > 0 ? Measurement.Median(cpuSeconds) : 0;
        double computeSeconds = medianComputeMs / 1000.0;

        return (new BenchmarkRow(
            Label: candidate.Label,
            Threads: candidate.Threads,
            Provider: candidate.Provider,
            MedianWallMs: medianComputeMs,
            Rtf: Measurement.Median(rtfs),
            AvgCores: computeSeconds > 0 ? medianCpu / computeSeconds : 0,
            CoreSeconds: medianCpu,
            Spread: Measurement.Spread(computeMs)), audioSeconds, unpaced);
    }

    private static string SampleTextForVoice(string voiceId)
    {
        var parsed = VoiceId.Parse(voiceId);
        string? primaryLang = null;
        try
        {
            var match = Voices.ForRegistration(DataPaths.BaseDir)
                .FirstOrDefault(v => string.Equals(v.QualifiedId, voiceId, StringComparison.OrdinalIgnoreCase)
                                     || string.Equals(v.Id, parsed.Bare, StringComparison.OrdinalIgnoreCase));
            primaryLang = VoiceSampleText.NormalizePrimary(match?.PrimaryIsoCode);
        }
        catch { /* fall back to prefix heuristics */ }

        if (primaryLang is null && parsed.Engine == VoiceEngine.Kokoro)
        {
            string bare = parsed.Bare.ToLowerInvariant();
            if (bare.StartsWith("zf_") || bare.StartsWith("zm_")) primaryLang = "zh";
            else if (bare.StartsWith("jf_") || bare.StartsWith("jm_")) primaryLang = "ja";
        }
        else if (primaryLang is null && parsed.Bare.StartsWith("he_", StringComparison.OrdinalIgnoreCase))
        {
            primaryLang = "he";
        }

        // Non-Latin phonemizers (Kokoro CJK, Phonikud Hebrew) skip Latin letters;
        // feed a multi-sentence native-script sample so sweeps produce real audio.
        if (primaryLang is "zh" or "ja" or "he")
        {
            string sentence = VoiceSampleText.ForLanguage(primaryLang, tuneTest: false);
            string alt = VoiceSampleText.ForLanguage(primaryLang, tuneTest: true);
            return $"{sentence} {alt} {sentence} {alt}";
        }
        return BenchmarkSweep.SampleText;
    }

    private static BenchmarkRow Failed(SweepCandidate candidate, string error) =>
        new(candidate.Label, candidate.Threads, candidate.Provider, 0, 0, 0, 0,
            Spread: 0, Failed: true, Error: error);
}
