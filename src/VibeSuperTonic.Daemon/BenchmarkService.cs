using System.Net.Sockets;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Telemetry;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Multi-voice CPU/GPU benchmark sweep orchestration, Piper calibration drain,
/// client disconnect monitoring, and measurement-state cancellation persistence.
/// </summary>
internal sealed class BenchmarkService
{
    private const double LoadGuardPercent = 15;

    private readonly DaemonOptions _options;
    private readonly HostConfig _config;
    private readonly SpeechSession _session;
    private readonly EngineRegistry? _engines;
    private readonly Func<VoiceEngine, IReadOnlyList<string>>? _sweepableGpuProviders;
    private readonly DaemonStatusService _status;
    private readonly object _utteranceGate;
    private readonly object _configGate;

    private int _benchmarking;
    private int _benchmarkSweepActive;
    private string? _activeBenchmarkVoice;

    public BenchmarkService(
        DaemonOptions options,
        HostConfig config,
        SpeechSession session,
        EngineRegistry? engines,
        Func<VoiceEngine, IReadOnlyList<string>>? sweepableGpuProviders,
        DaemonStatusService status,
        object utteranceGate,
        object configGate)
    {
        _options = options;
        _config = config;
        _session = session;
        _engines = engines;
        _sweepableGpuProviders = sweepableGpuProviders;
        _status = status;
        _utteranceGate = utteranceGate;
        _configGate = configGate;
    }

    internal bool IsBenchmarking => Volatile.Read(ref _benchmarking) != 0;
    internal bool IsSweepActive => Volatile.Read(ref _benchmarkSweepActive) != 0;
    internal string? ActiveBenchmarkVoice => Volatile.Read(ref _activeBenchmarkVoice);

    internal async Task BenchmarkAsync(StreamWriter writer, Request request, CancellationToken token)
    {
        if (_engines is null)
        {
            await IpcListener.WriteAsync(writer, Response.Fail("this daemon was built without a benchmark backend"));
            return;
        }

        if (Interlocked.CompareExchange(ref _benchmarking, 1, 0) != 0)
        {
            await IpcListener.WriteAsync(writer, Response.Fail("a benchmark is already running"));
            return;
        }

        bool streamSteps = request.StreamSteps == true;
        string? canonicalVoiceId = null;
        string? targetEngineKey = null;
        string? targetPrecision = null;
        string statePath = Path.Combine(_config.DataDir, MeasurementStateStore.FileName);
        bool startedSweep = false;
        bool completedSweep = false;
        var writeLock = new object();

        void WriteStep(BenchmarkStepEvent step)
        {
            if (!streamSteps) return;
            IpcListener.WriteLocked(writer, writeLock, new Response { Ok = true, BenchmarkStep = step });
        }

        try
        {
            _status.RefreshConfig(force: false);

            string? requestedVoice = DaemonStatusService.NonBlank(request.Voice)
                ?? DaemonStatusService.NonBlank(_options.VoiceOverride);
            string? requestedLang = DaemonStatusService.NonBlank(request.Language)
                ?? DaemonStatusService.NonBlank(_options.LanguageOverride);
            HostConfig.BenchmarkTarget? target;
            bool hasAnyEngine;
            lock (_configGate)
            {
                hasAnyEngine = _config.HasAnyInstalledEngine();
                target = _config.ResolveBenchmarkTarget(requestedVoice, requestedLang);
            }

            if (target is null)
            {
                string refusal = !hasAnyEngine
                    ? $"no models under {_config.ModelsRoot} — nothing to measure. Download a voice or model set first."
                    : !string.IsNullOrWhiteSpace(request.Voice)
                        ? $"voice '{request.Voice}' is not installed — install it first or omit --voice to measure the active engine."
                        : $"no installed voice found under {_config.ModelsRoot} to measure.";
                await IpcListener.WriteAsync(writer, Response.Fail(refusal));
                return;
            }

            if (!_engines.SupportsBenchmark(target.Engine))
            {
                string displayName = EngineCapabilities.ForOrNull(target.Engine)?.DisplayName ?? target.Engine.ToString();
                await IpcListener.WriteAsync(writer, Response.Fail(
                    $"this daemon was built without a benchmark backend for {displayName}"));
                return;
            }

            var parsedTargetVoice = VoiceId.Parse(target.VoiceId);
            Func<int, string, ISynthesizer> factory = (threads, prov) =>
                _engines.CreateForBenchmark(parsedTargetVoice, target.Precision, threads, prov);

            if (_session.State != SpeechState.Idle)
            {
                await IpcListener.WriteAsync(writer, Response.Fail(
                    "the daemon is speaking — stop it first, or the sweep measures the utterance"));
                return;
            }

            canonicalVoiceId = MeasurementStateStore.NormalizeVoiceId(target.VoiceId);
            targetEngineKey = EngineCapabilities.KeyFor(target.Engine);
            targetPrecision = target.Precision;
            Volatile.Write(ref _activeBenchmarkVoice, canonicalVoiceId);

            // Drain active Piper rate-curve calibration before Load Guard / sweep.
            if (_engines.TryGetProvider(VoiceEngine.Piper, out var piperProv)
                && piperProv is PiperEngineProvider piperEngine
                && piperEngine.Calibration.HasActiveCalibration())
            {
                WriteStep(new BenchmarkStepEvent(
                    canonicalVoiceId, targetEngineKey, "calibrating", 0, 0,
                    "Waiting for Piper rate calibration", ExecutionProviders.Cpu));
                await piperEngine.Calibration.WaitForActiveAsync(cancellationToken: token).ConfigureAwait(false);
            }

            var notes = new List<string>();
            bool force = request.Force ?? false;

            WriteStep(new BenchmarkStepEvent(
                canonicalVoiceId, targetEngineKey, "checking_load", 0, 0,
                "Checking machine CPU load", ExecutionProviders.Cpu));

            double load = await MachineFacts.IdleCpuPercentAsync(cancellationToken: token);
            if (load >= LoadGuardPercent && !force)
            {
                await IpcListener.WriteAsync(writer, Response.Fail(
                    $"this machine is {load:F0}% busy — a sweep run now measures whatever else is " +
                    "running, and would be recorded with a timestamp as if it were sound. " +
                    "Wait, or pass --force."));
                return;
            }

            if (load >= LoadGuardPercent)
                notes.Add($"measured with the machine {load:F0}% busy (--force): treat the table as indicative.");
            else if (load < 0)
                notes.Add("could not read /proc/stat, so the machine's load before the sweep is unknown.");

            startedSweep = true;
            Volatile.Write(ref _benchmarkSweepActive, 1);
            MeasurementStateStore.TryMarkInProgress(statePath, canonicalVoiceId, targetEngineKey, targetPrecision, out _);

            var machine = MachineFacts.Current(
                _config.ModelsRoot, target.TotalStep,
                target.VoiceId, target.Language, Math.Max(load, 0),
                engine: targetEngineKey, precision: target.Precision);
            IReadOnlyList<string> eligibleGpuProviders = (_sweepableGpuProviders?.Invoke(target.Engine) ?? [])
                .Where(p => EngineExecutionPolicy.IsGpuEligible(target.Engine, target.Precision, p))
                .ToList();

            DaemonLog.Write($"benchmark: sweeping {targetEngineKey} ({target.VoiceId}, {target.Precision}) — " +
                            $"{BenchmarkSweep.Candidates(machine.LogicalProcessors).Count} CPU + {eligibleGpuProviders.Count} GPU " +
                            $"configurations on {machine.LogicalProcessors} logical processors");

            var profile = await Task.Run(() => BenchmarkSweep.Run(
                machine,
                factory,
                target.Options,
                candidates: null,
                gpuProviders: eligibleGpuProviders,
                onProgress: p =>
                {
                    lock (writeLock)
                    {
                        writer.WriteLine(Protocol.Encode(new Response
                        {
                            Ok = true,
                            Progress = p,
                            BenchmarkStep = streamSteps
                                ? new BenchmarkStepEvent(
                                    canonicalVoiceId, targetEngineKey,
                                    p.Row.Failed ? "failed" : "measuring_row",
                                    p.Index, p.Total, p.Row.Label, p.Row.Provider,
                                    p.Row.Failed ? null : p.Row.MedianWallMs,
                                    p.Row.Failed ? null : p.Row.Rtf,
                                    p.Row.Error)
                                : null,
                        }));
                    }
                },
                cancellationToken: token,
                sampleText: target.SampleText,
                onStepStarted: streamSteps
                    ? step => WriteStep(new BenchmarkStepEvent(
                        canonicalVoiceId, targetEngineKey, step.Stage,
                        step.Index, step.Total, step.Label, step.Provider))
                    : null), token);

            if (!IsBenchmarkVoiceStillInstalled(target.VoiceId))
            {
                MeasurementStateStore.TryRemoveVoice(statePath, canonicalVoiceId, out _);
                WriteStep(new BenchmarkStepEvent(
                    canonicalVoiceId, targetEngineKey, "failed",
                    profile.Table.Count, profile.Table.Count, "Voice removed", profile.Provider,
                    Error: $"voice '{target.VoiceId}' was removed while benchmarking"));
                await IpcListener.WriteAsync(writer, Response.Fail(
                    $"voice '{target.VoiceId}' was removed while benchmarking — measurement discarded."));
                return;
            }

            string targetDisplayName = EngineCapabilities.ForOrNull(target.Engine)?.DisplayName ?? targetEngineKey;
            notes.Insert(0, $"measured {targetDisplayName} ({target.VoiceId}, {target.Precision}).");

            foreach (var failed in profile.Table.Where(r => r.Failed))
                notes.Add($"{failed.Label} threads could not be measured: {failed.Error}");

            string path = LinuxDataPaths.BenchmarkFile(_config.DataDir);
            bool saved = BenchmarkStore.TrySaveFor(path, profile, out string? saveError);
            if (!saved)
                notes.Add($"could not save the profile to {path}: {saveError}. " +
                          "The measurement above is still correct; it just will not survive a restart.");

            if (!MeasurementStateStore.TryMarkMeasured(statePath, canonicalVoiceId, profile, out string? stateSaveError))
                notes.Add($"could not save measurement state to {statePath}: {stateSaveError}.");
            else
                completedSweep = true;

            bool rebuilt = false;
            lock (_utteranceGate)
            {
                if (_engines.RetireStaleSlotsWhenIdle())
                    rebuilt = true;
            }

            var afterExec = _status.ExecutionFor(targetEngineKey, target.Precision) ?? _status.Execution;
            bool appliesNow =
                profile.Threads == afterExec.Threads &&
                string.Equals(profile.Provider, afterExec.Provider, StringComparison.Ordinal);

            if (appliesNow && rebuilt)
                notes.Add("applied now: the daemon rebuilt its session on this profile, so the next press uses it. No restart needed.");
            else if (!appliesNow)
                notes.Add(
                    $"the daemon is running {afterExec.Describe()} rather than what this sweep picked. " +
                    "That is the settings and the power lead having their say — see `vst-ctl config`.");

            DaemonLog.Write($"benchmark: {targetEngineKey} ({target.Precision}) picked {profile.Provider} {Describe(profile.Threads)}" +
                            $"{(saved ? $", saved to {path}" : ", not saved")}");

            WriteStep(new BenchmarkStepEvent(
                canonicalVoiceId, targetEngineKey, "completed",
                profile.Table.Count, profile.Table.Count, Describe(profile.Threads), profile.Provider,
                profile.Winner?.MedianWallMs, profile.Winner?.Rtf));

            await IpcListener.WriteAsync(writer, new Response
            {
                Ok = true,
                Benchmark = new BenchmarkPayload(profile, saved, saved ? path : null, appliesNow, notes),
            });
        }
        catch (OperationCanceledException)
        {
            if (startedSweep && !completedSweep && canonicalVoiceId is not null)
                PersistCancelledOrPrune(statePath, canonicalVoiceId, targetEngineKey, targetPrecision);
        }
        catch (IOException)
        {
            if (startedSweep && !completedSweep && canonicalVoiceId is not null)
                PersistCancelledOrPrune(statePath, canonicalVoiceId, targetEngineKey, targetPrecision);
        }
        catch (Exception ex)
        {
            if (startedSweep && !completedSweep && canonicalVoiceId is not null)
            {
                if (IsBenchmarkVoiceStillInstalled(canonicalVoiceId))
                    MeasurementStateStore.TryMarkFailed(statePath, canonicalVoiceId, targetEngineKey, targetPrecision, ex.Message, out _);
                else
                    MeasurementStateStore.TryRemoveVoice(statePath, canonicalVoiceId, out _);
            }
            WriteStep(new BenchmarkStepEvent(
                canonicalVoiceId ?? "", targetEngineKey ?? "", "failed", 0, 0,
                "Failed", ExecutionProviders.Cpu, Error: ex.Message));
            DaemonLog.Write($"benchmark failed: {ex.GetType().Name}: {ex.Message}");
            try { await IpcListener.WriteAsync(writer, Response.Fail($"benchmark failed: {ex.Message}")); }
            catch (IOException) { }
        }
        finally
        {
            Volatile.Write(ref _benchmarkSweepActive, 0);
            Volatile.Write(ref _activeBenchmarkVoice, null);
            Interlocked.Exchange(ref _benchmarking, 0);
        }
    }

    internal static BenchmarkSummary? BenchmarkSnapshot(
        BenchmarkProfile? stored, ExecutionDecision exec, BenchmarkMachine now)
    {
        if (stored is null) return null;

        var staleness = stored.StalenessAgainst(now);
        bool inForce = staleness.Count == 0
                       && stored.Threads == exec.Threads
                       && string.Equals(stored.Provider, exec.Provider, StringComparison.Ordinal);

        var reasons = staleness.Count > 0
            ? staleness
            : inForce
                ? Array.Empty<string>()
                : new[] { "valid, but overridden by current settings/power state or pending the next utterance" };

        return new BenchmarkSummary(stored.MeasuredUtc, stored.Threads, stored.Provider, inForce, reasons);
    }

    private bool IsBenchmarkVoiceStillInstalled(string voiceId)
    {
        _engines?.InvalidateStores();
        lock (_configGate)
        {
            _config.PiperVoices.Invalidate();
            _config.KokoroVoices.Invalidate();
            _config.PhononVoices.Invalidate();
            _config.BlueTtsVoices.Invalidate();
            return _config.IsVoiceInstalled(voiceId);
        }
    }

    private void PersistCancelledOrPrune(
        string statePath, string canonicalVoiceId, string? engineKey, string? precision)
    {
        if (IsBenchmarkVoiceStillInstalled(canonicalVoiceId))
            MeasurementStateStore.TryMarkCancelled(statePath, canonicalVoiceId, engineKey, precision, out _);
        else
            MeasurementStateStore.TryRemoveVoice(statePath, canonicalVoiceId, out _);
    }

    internal static bool IsSocketDisconnected(Socket client)
    {
        try
        {
            return client.Poll(0, SelectMode.SelectRead) && client.Available == 0;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
            return true;
        }
    }

    internal static async Task MonitorClientDisconnectAsync(
        Socket client,
        CancellationTokenSource disconnectCts,
        CancellationToken stopMonitorToken)
    {
        try
        {
            while (!stopMonitorToken.IsCancellationRequested)
            {
                if (IsSocketDisconnected(client))
                {
                    try { disconnectCts.Cancel(); } catch (ObjectDisposedException) { }
                    return;
                }
                await Task.Delay(50, stopMonitorToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private static string Describe(int threads) =>
        threads == CpuBudget.Auto ? "auto threads" : $"{threads} threads";
}
