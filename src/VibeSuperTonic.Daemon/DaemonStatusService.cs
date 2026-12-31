using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Install;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Telemetry;
using VibeSuperTonic.Core.Updates;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Configuration reloads, status/config/diagnostics snapshots, earcons,
/// hygiene, and snap/GitHub AppImage update lifecycle.
/// </summary>
internal sealed class DaemonStatusService(
    DaemonOptions options,
    HostConfig config,
    SpeechSession session,
    EngineRegistry? engines,
    InstallCheck? installCheck,
    DiagnosticsTracker diagnostics,
    object utteranceGate,
    object configGate)
{
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private readonly object _cpuGate = new();
    private long _lastCpuTicks;
    private long _lastCpuWallMs;
    private int _pendingRevision;

    private Func<bool> _isModelLoaded = static () => false;
    private Func<int> _getRateSteps = static () => 0;
    private Action _advanceEpochAndClearLoading = static () => { };
    private Action<SessionEvent> _emitSessionEvent = static _ => { };
    private Action _requestShutdown = static () => { };

    internal void BindRuntimeCallbacks(
        Func<bool> isModelLoaded,
        Func<int> getRateSteps,
        Action advanceEpochAndClearLoading,
        Action<SessionEvent> emitSessionEvent,
        Action requestShutdown)
    {
        _isModelLoaded = isModelLoaded;
        _getRateSteps = getRateSteps;
        _advanceEpochAndClearLoading = advanceEpochAndClearLoading;
        _emitSessionEvent = emitSessionEvent;
        _requestShutdown = requestShutdown;
    }

    public event Action? ConfigReloaded;
    public event Action<int>? UpdatePending;
    public event Action<UpdateCheckResult>? GitHubUpdateAvailable;

    internal AppUpdateService? UpdateService { get; set; }
    public string? PendingRestartAppImage { get; private set; }
    public Func<string>? TrayStatus { get; set; }
    public Func<ShortcutsPayload>? ShortcutsStatus { get; set; }
    public Func<string?, Task<Response>>? ShortcutsConfigureHandler { get; set; }
    public Action<EarconKind>? EarconPlayer { get; set; }

    internal static string? NonBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal string EffectiveVoice
    {
        get { lock (configGate) return NonBlank(options.VoiceOverride) ?? config.ConfiguredVoice; }
    }

    internal string EffectiveLanguage
    {
        get { lock (configGate) return NonBlank(options.LanguageOverride) ?? config.Settings.Language; }
    }

    internal ExecutionDecision Execution =>
        engines?.ResolveExecutionFor(config.ResolveEngine(EffectiveVoice), config.PrecisionFor(EffectiveVoice)).Decision
        ?? new ExecutionDecision(CpuBudget.Auto, "cpu", "not recorded", FromProfile: false);

    internal (ExecutionDecision? Decision, int InterOpThreads) ExecutionAndInterOpFor(string? engineKey, string? precision)
    {
        if (engines is null || !EngineCapabilities.TryParseEngine(engineKey, out var engine))
            return (null, 0);

        var (engDecision, engInterOp) = engines.ResolveExecutionFor(engine, precision);
        if (engDecision is null) return (null, 0);
        int interOp = engInterOp > 0 ? engInterOp : CpuBudget.InterOpThreads(config.Settings.OnnxInterOpThreads);
        return (engDecision, interOp);
    }

    internal ExecutionDecision? ExecutionFor(string? engineKey, string? precision) =>
        ExecutionAndInterOpFor(engineKey, precision).Decision;

    internal void PlayEarcon(EarconKind kind)
    {
        bool enabled;
        lock (configGate) enabled = config.Settings.EarconsEnabled;
        if (!enabled) return;
        try { EarconPlayer?.Invoke(kind); } catch { }
    }

    internal void RecordError(string message) => diagnostics.RecordError(message);
    internal void NotifyConfigReloaded() => ConfigReloaded?.Invoke();

    internal void RecordSessionDiagnostics(SessionEvent e)
    {
        if (e.Kind == SessionEventKind.Error)
        {
            DaemonLog.Write($"utterance failed: {e.Message}");
            diagnostics.RecordError(e.Message);
        }
        else if (e.Kind == SessionEventKind.Notice && (e.Notice ?? e.Message) is { Length: > 0 } noticeText)
        {
            DaemonLog.Write($"notice: {noticeText}");
        }

        switch (e.Kind)
        {
            case SessionEventKind.StateChanged when e.State == SpeechState.Preparing:
                diagnostics.UtteranceStarting(e.Text);
                break;
            case SessionEventKind.Started:
                diagnostics.FirstAudio();
                break;
            case SessionEventKind.Finished or SessionEventKind.Stopped:
                diagnostics.UtteranceEnded();
                break;
        }
    }

    /// <summary>Reloads config safely; never invokes <see cref="ConfigReloaded"/> inside <c>_utteranceGate</c>.</summary>
    internal string? RefreshConfig(bool force)
    {
        bool reloaded;
        string? note;
        lock (utteranceGate)
            note = RefreshConfigLocked(force, out reloaded);
        if (reloaded) ConfigReloaded?.Invoke();
        return note;
    }

    /// <summary>Caller holds <c>_utteranceGate</c>; caller fires <see cref="ConfigReloaded"/> after releasing it.</summary>
    internal string? RefreshConfigLocked(bool force, out bool reloaded)
    {
        reloaded = false;
        SpeechSessionOptions? updated = null;
        IReadOnlyList<string> notes;
        lock (configGate)
        {
            if (config.Reload(force))
            {
                updated = config.SessionOptions;
                reloaded = true;
            }
            notes = config.Notes;
        }
        if (updated is not null) session.Options = updated;
        return notes.Count > 0 ? string.Join(" ", notes) : null;
    }

    internal StatusPayload Snapshot()
    {
        var at = session.LastBoundary;
        string voice, language;
        string? engine = null, precision = null;
        lock (configGate)
        {
            voice = EffectiveVoice;
            language = EffectiveLanguage;
            if (engines is not null)
            {
                engine = config.Utterance(NonBlank(options.VoiceOverride), NonBlank(options.LanguageOverride)).Engine;
                precision = config.PrecisionFor(voice);
            }
        }
        var loadedEngines = engines?.LoadedEnginesSnapshot;
        var activeExec = ExecutionFor(engine, precision);
        int rateSteps = _getRateSteps();
        return new StatusPayload(
            session.State, session.IsPaused, _isModelLoaded(),
            voice, language, options.Version,
            session.CurrentText, at?.SourceOffset, at?.SourceLength,
            TrayStatus?.Invoke(), activeExec?.Describe(), engine,
            rateSteps != 0 ? rateSteps : null,
            Precision: precision,
            ResidentModelMb: engines?.ResidentModelMb,
            MaxResidentModelMb: engines?.MaxResidentModelMb,
            LoadedEngines: loadedEngines is { Count: > 0 } ? loadedEngines : null);
    }

    internal ConfigPayload ConfigSnapshot()
    {
        IReadOnlyList<string> configNotes;
        bool writable, pronEnabled;
        int ruleCount, totalStep, maxChunkChars, minChunkChars, interChunkSilenceMs;
        string effectiveVoice, effectiveLanguage, activeEngine, activePrecision;
        HostConfig.BenchmarkTarget? activeTarget;

        lock (configGate)
        {
            configNotes = config.Notes;
            writable = config.Writable;
            ruleCount = config.Pronunciations.Rules.Count;
            pronEnabled = config.Pronunciations.Enabled;
            effectiveVoice = EffectiveVoice;
            effectiveLanguage = EffectiveLanguage;
            totalStep = config.TotalStepFor(effectiveVoice);
            maxChunkChars = config.Settings.MaxChunkChars;
            minChunkChars = config.Settings.MinChunkChars;
            interChunkSilenceMs = config.Settings.InterChunkSilenceMs;
            activeEngine = config.Utterance(NonBlank(options.VoiceOverride), NonBlank(options.LanguageOverride)).Engine;
            activePrecision = config.PrecisionFor(effectiveVoice);
            activeTarget = engines is not null
                ? config.ResolveBenchmarkTarget(NonBlank(options.VoiceOverride), NonBlank(options.LanguageOverride))
                : null;
        }

        var notes = LinuxDataPaths.IsAppImage
            ? configNotes.Append(
                $"running from {LinuxDataPaths.AppImageFile} — models and data are in " +
                $"{LinuxDataPaths.StoreRoot} ({LinuxDataPaths.Store.Reason}), " +
                "not beside the program, because an AppImage is read-only.").ToList()
            : LinuxDataPaths.Sandbox is { } sandbox
                ? configNotes
                    .Append($"running as a {(sandbox.Kind == LinuxDataPaths.SandboxKind.Snap ? "snap" : "Flatpak")} " +
                            $"({sandbox.Id}) — models and data are in {LinuxDataPaths.StoreRoot} " +
                            $"({LinuxDataPaths.Store.Reason}), not beside the program, because the program's own directory is read-only.")
                    .Append("hotkeys and the screen reader module are set up once, from a terminal: " +
                            $"{LinuxDataPaths.SetupCommand(sandbox, "bind")} and {LinuxDataPaths.SetupCommand(sandbox, "speechd-install")}")
                    .ToList()
                : configNotes;

        var fallbackExec = new ExecutionDecision(CpuBudget.Auto, ExecutionProviders.Cpu, "not recorded", FromProfile: false);
        var exec = ExecutionFor(activeEngine, activePrecision) ?? fallbackExec;
        var rawBenchmark = BenchmarkStore.Load(LinuxDataPaths.BenchmarkFile(config.DataDir));
        BenchmarkMachine? machineNow = null;
        BenchmarkProfile? storedProfile = null;
        ExecutionDecision snapshotExec = exec;

        if (activeTarget is not null)
        {
            string targetEngineKey = EngineCapabilities.KeyFor(activeTarget.Engine);
            snapshotExec = ExecutionFor(targetEngineKey, activeTarget.Precision) ?? exec;
            machineNow = MachineFacts.Current(
                config.ModelsRoot, activeTarget.TotalStep, activeTarget.VoiceId, activeTarget.Language,
                engine: targetEngineKey, precision: activeTarget.Precision);
            storedProfile = BenchmarkStore.SelectFor(rawBenchmark, machineNow);
        }

        if (storedProfile is null && rawBenchmark is { Machine: not null })
        {
            string otherEngine = rawBenchmark.Machine.Engine;
            if (!string.IsNullOrWhiteSpace(otherEngine) && !string.Equals(otherEngine, activeEngine, StringComparison.Ordinal))
            {
                string displayName = EngineCapabilities.ForOrNull(activeEngine)?.DisplayName ?? activeEngine;
                notes = notes.Append(
                    $"the stored benchmark was measured on {otherEngine} and this daemon is speaking through {activeEngine}. " +
                    $"Run a measurement to tune {displayName} directly; until then it uses {exec.Describe()}.").ToList();
            }
        }

        var liveInstallCheck = installCheck is null
            ? null
            : installCheck with
            {
                BenchmarkStale = storedProfile is not null && machineNow is not null
                    ? storedProfile.StalenessAgainst(machineNow) : Array.Empty<string>(),
            };

        if (LinuxDataPaths.PortableHome is { } portable)
            notes = notes.Append(
                $"a portable home is in use ({portable}), so $HOME points inside it. " +
                "Binding writes the desktop's shortcut configuration to your real home; " +
                "the rest of this install stays self-contained.").ToList();

        return new ConfigPayload(
            LinuxDataPaths.BaseDir, config.DataDir, config.ModelsRoot, writable,
            File.Exists(config.SettingsPath), File.Exists(config.PronunciationsPath),
            ruleCount, pronEnabled, effectiveVoice, effectiveLanguage, totalStep,
            maxChunkChars, minChunkChars, interChunkSilenceMs, notes,
            exec.Provider, exec.Threads, exec.Reason,
            machineNow is not null ? BenchmarkService.BenchmarkSnapshot(storedProfile, snapshotExec, machineNow) : null,
            LinuxDataPaths.StoreRoot, liveInstallCheck, File.Exists(SteppedAsidePath() ?? ""));
    }

    internal SessionSnapshot DiagnosticsSnapshot(bool includeSnippet)
    {
        var snap = diagnostics.Snapshot(includeSnippet);
        string voiceId, precision;
        HostConfig.UtterancePlan plan;
        lock (configGate)
        {
            voiceId = EffectiveVoice;
            plan = config.Utterance(NonBlank(options.VoiceOverride), NonBlank(options.LanguageOverride));
            precision = config.PrecisionFor(voiceId);
        }

        var (decision, interOp) = ExecutionAndInterOpFor(plan.Engine, precision);
        snap.SchemaVersion = 1;
        snap.Pid = Environment.ProcessId;
        snap.ProcessName = "vibesupertonicd";
        snap.VoiceId = voiceId;
        snap.Engine = plan.Engine;
        snap.Precision = precision;
        snap.ResidentModelMb = engines?.ResidentModelMb ?? 0;
        snap.MaxResidentModelMb = engines?.MaxResidentModelMb ?? 0;
        snap.LoadedEngines = engines is { LoadedEnginesSnapshot: { Count: > 0 } loaded } ? string.Join(", ", loaded) : "";
        snap.UnderrunCount = session.UnderrunCount;
        snap.UptimeSec = Math.Round((DateTime.UtcNow - _startedUtc).TotalSeconds, 1);
        snap.Provider = decision is null ? "" : decision.Provider;
        snap.OnnxThreads = decision is null ? 0 : decision.Threads;
        snap.OnnxInterOpThreads = interOp;
        snap.ProfileApplied = decision?.FromProfile ?? false;

        switch (plan.Synthesis)
        {
            case SupertonicOptions st: snap.TotalStep = st.TotalStep; snap.EngineSpeed = st.Speed; break;
            case BlueTtsOptions bt: snap.TotalStep = bt.TotalStep; snap.EngineSpeed = bt.Speed; break;
            case KokoroOptions kk: snap.EngineSpeed = kk.Speed; break;
        }
        snap.DspRate = (float)plan.StretchFactor;

        try
        {
            snap.EngineRssMb = Math.Round(EngineRegistry.ProcessResidentMb(), 1);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            long nowMs = Environment.TickCount64, cpuTicks = process.TotalProcessorTime.Ticks;
            lock (_cpuGate)
            {
                long wall = nowMs - _lastCpuWallMs;
                if (_lastCpuWallMs != 0 && wall > 0)
                    snap.EngineCpuPct = Math.Round(TimeSpan.FromTicks(cpuTicks - _lastCpuTicks).TotalMilliseconds / wall * 100.0, 1);
                _lastCpuTicks = cpuTicks;
                _lastCpuWallMs = nowMs;
            }
        }
        catch { /* unreadable /proc is non-fatal */ }

        return snap;
    }

    internal Response Hygiene(Request request)
    {
        RefreshConfig(force: false);
        return UpdateService is { } hygieneSvc
            ? new Response { Ok = true, Hygiene = hygieneSvc.RunHygiene(request.DryRun == true) }
            : Response.Fail("hygiene service is not active on this daemon");
    }

    internal Response Shortcuts() => ShortcutsStatus is { } status
        ? new Response { Ok = true, Shortcuts = status() }
        : Response.Fail("global shortcuts integration is not active on this daemon");

    internal Response ShortcutsConfigureSync(Request request) => ShortcutsConfigureHandler is { } handler
        ? handler(request.Text).GetAwaiter().GetResult()
        : Response.Fail("global shortcuts integration is not active on this daemon");

    internal static string? SteppedAsidePath() =>
        SnapPeer.Current is null ? null
            : SnapUpdateMarker.PathIn(Environment.GetEnvironmentVariable("SNAP_USER_COMMON")) is { } marker
                ? Path.Combine(Path.GetDirectoryName(marker)!, SnapUpdateMarker.SteppedAsideFileName)
                : null;

    internal async Task WatchForUpdateAsync(CancellationToken token)
    {
        if (SnapPeer.Current is null) return;
        string? snap = Environment.GetEnvironmentVariable("SNAP");
        string? instance = Environment.GetEnvironmentVariable("SNAP_INSTANCE_NAME");
        string? own = SnapUpdateWatch.OwnRevision(snap);
        if (own is null || instance is null) return;
        ClearStaleUpdateMarker(own);

        try
        {
            do
            {
                int? pending = SnapUpdateWatch.Pending(instance, own, SnapUpdateWatch.CurrentRevision(snap), File.Exists);
                if (pending is { } rev && rev != _pendingRevision)
                {
                    _pendingRevision = rev;
                    DaemonLog.Write($"update: revision {rev} is waiting to replace revision {own}; asking the user");
                    UpdatePending?.Invoke(rev);
                }
                await Task.Delay(SnapUpdateWatch.Interval, token);
            }
            while (!token.IsCancellationRequested);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DaemonLog.Write($"update watch stopped: {ex.GetType().Name}: {ex.Message}"); }
    }

    public void ApplyUpdate()
    {
        string? own = SnapUpdateWatch.OwnRevision(Environment.GetEnvironmentVariable("SNAP"));
        string? common = Environment.GetEnvironmentVariable("SNAP_USER_COMMON");
        if (SnapPeer.Current is null || own is null || string.IsNullOrEmpty(common)) return;

        try { File.WriteAllText(Path.Combine(common, SnapUpdateMarker.FileName), own); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DaemonLog.Write($"update: could not tell the Speech Dispatcher module to step aside: {ex.Message}");
        }

        DaemonLog.Write($"update: the user chose to update now; closing revision {own}");
        TriggerUpdateShutdown(TimeSpan.FromSeconds(1));
    }

    internal async Task WatchForGitHubUpdateAsync(CancellationToken token)
    {
        if (UpdateService is not { } svc) return;
        void OnAvailable(UpdateCheckResult res)
        {
            GitHubUpdateAvailable?.Invoke(res);
            if (!string.IsNullOrWhiteSpace(res.LatestVersion))
                _emitSessionEvent(new SessionEvent { Kind = SessionEventKind.UpdateAvailable, Message = res.LatestVersion });
        }

        svc.UpdateAvailable += OnAvailable;
        try { await svc.WatchLoopAsync(token).ConfigureAwait(false); }
        finally { svc.UpdateAvailable -= OnAvailable; }
    }

    internal async Task<Response> UpdateCheckAsync(Request request, CancellationToken token)
    {
        RefreshConfig(force: false);
        if (UpdateService is not { } svc)
            return Response.Fail("update service is not active on this daemon");

        if (string.Equals(request.Text, "cached", StringComparison.OrdinalIgnoreCase))
        {
            var cached = svc.CachedSnapshot() ?? new UpdateCheckResult(
                Ok: true, CurrentVersion: options.Version, InstallKind: svc.Kind,
                ManagedExternally: svc.Kind is InstallKind.LinuxSnap or InstallKind.LinuxFlatpak,
                CanSelfUpdate: svc.Kind == InstallKind.LinuxAppImage,
                UpdateAvailable: false, Skipped: false, FromCache: true, StatusMessage: "Not checked yet.");
            return new Response { Ok = true, Update = cached };
        }

        var result = await svc.CheckAsync(request.Force == true, token).ConfigureAwait(false);
        return new Response { Ok = result.Ok, Error = result.Ok ? null : result.Error, Update = result };
    }

    internal async Task UpdateApplyAsync(StreamWriter writer, Request request, CancellationToken token)
    {
        _advanceEpochAndClearLoading();
        RefreshConfig(force: false);
        if (UpdateService is not { } svc)
        {
            await IpcListener.WriteAsync(writer, Response.Fail("update service is not active on this daemon"));
            return;
        }

        var gate = new object();
        // InlineProgress<T> runs synchronously without capturing SynchronizationContext.
        var progress = new InlineProgress<UpdateProgress>(p =>
            IpcListener.WriteLocked(writer, gate, new Response { Ok = true, UpdateProgress = p }));

        var result = await svc.ApplyAppImageUpdateAsync(progress, request.Force == true, token).ConfigureAwait(false);
        IpcListener.WriteLocked(writer, gate, new Response
        {
            Ok = result.Ok, Error = result.Ok ? null : result.Error,
            Update = result, Notice = result.StatusMessage,
        });
    }

    public void ScheduleAppImageRestart(string appImagePath)
    {
        PendingRestartAppImage = appImagePath;
        TriggerUpdateShutdown(TimeSpan.FromMilliseconds(600));
    }

    private void TriggerUpdateShutdown(TimeSpan delay)
    {
        _advanceEpochAndClearLoading();
        session.Stop();
        _emitSessionEvent(new SessionEvent { Kind = SessionEventKind.UpdateStarting });
        _ = Task.Delay(delay).ContinueWith(_ => _requestShutdown(), TaskScheduler.Default);
    }

    public void ApplyGitHubUpdate()
    {
        if (UpdateService is not { } svc) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var res = await svc.ApplyAppImageUpdateAsync(progress: null, force: false, CancellationToken.None)
                    .ConfigureAwait(false);
                if (!res.Ok) DaemonLog.Write($"update: apply failed: {res.Error}");
            }
            catch (Exception ex) { DaemonLog.Write($"update: apply failed: {ex.GetType().Name}: {ex.Message}"); }
        });
    }

    private static void ClearStaleUpdateMarker(string own)
    {
        string? common = Environment.GetEnvironmentVariable("SNAP_USER_COMMON");
        if (string.IsNullOrEmpty(common)) return;
        string path = Path.Combine(common, SnapUpdateMarker.FileName);
        try { if (File.Exists(path) && File.ReadAllText(path).Trim() != own) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
