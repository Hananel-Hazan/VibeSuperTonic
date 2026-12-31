using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Windows.Common;

namespace VibeSuperTonic.Launcher.Bench;

internal sealed record MeasurementQueueSnapshot(
    IReadOnlyList<VoiceMeasurementRecord> Voices,
    IReadOnlyList<VoiceMeasurementRecord> Pending,
    IReadOnlyList<VoiceMeasurementRecord> Measured,
    bool IsBusy,
    bool IsCancelling,
    string? ActiveOperation,
    string? ActiveVoiceId,
    string? ActiveEngine,
    string? ActiveStep,
    int StepIndex,
    int StepTotal,
    int QueueIndex,
    int QueueTotal,
    string? LastRefusal,
    string? LastNotice);

internal sealed record MeasurementBatchResult(
    int Attempted,
    int MeasuredCount,
    int FailedCount,
    bool Cancelled,
    string? Refusal);

/// <summary>
/// Shared off-UI coordinator for Windows voice measurements and quality preset
/// benchmarks. Enforces downloaded-only voice scoping, persists per-voice state
/// immediately via <see cref="MeasurementStateStore"/> and <see cref="BenchmarkStore"/>,
/// and serializes <see cref="Benchmark.RunAsync"/> against <see cref="ThreadSweep.RunAsync"/>
/// so concurrent temporary <c>settings.json</c> mutations never collide.
/// </summary>
internal sealed class MeasurementCoordinator
{
    public static MeasurementCoordinator Shared { get; } = new();

    private readonly Func<string> _getMeasurementStatePath;
    private readonly Func<string> _getBenchmarkPath;
    private readonly Func<IReadOnlyList<Voice>> _getInstalledVoices;
    private readonly Func<string, BenchmarkMachine?> _getMachineFacts;
    private readonly Func<string, bool, bool, IProgress<string>?, IProgress<BenchmarkProgress>?, CancellationToken, Task<SweepOutcome>> _runSweepAsync;
    private readonly Func<IProgress<string>?, IDisposable?> _beginTemporaryChange;

    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly object _stateGate = new();
    private CancellationTokenSource? _activeCts;

    private bool _isBusy;
    private bool _isCancelling;
    private bool _isMeasuringVoice;
    private string? _activeOperation;
    private string? _activeVoiceId;
    private string? _activeEngine;
    private string? _activeStep;
    private int _stepIndex;
    private int _stepTotal;
    private int _queueIndex;
    private int _queueTotal;
    private string? _lastRefusal;
    private string? _lastNotice;
    private MeasurementQueueSnapshot _latestSnapshot;

    public event Action<MeasurementQueueSnapshot>? SnapshotChanged;
    public event Action<string>? LogMessage;
    public event Action<BenchmarkProgress>? RowMeasured;

    public MeasurementCoordinator()
        : this(
            () => DataPaths.MeasurementStateFilePath,
            () => DataPaths.BenchmarkFilePath,
            () => Voices.ForRegistration(DataPaths.BaseDir),
            BuildMachineFactsForVoice,
            ThreadSweep.RunAsync,
            log => EngineSettingsRegistry.BeginTemporaryChange(log))
    {
    }

    internal MeasurementCoordinator(
        string measurementStatePath,
        string benchmarkPath,
        Func<IReadOnlyList<Voice>> getInstalledVoices,
        Func<string, BenchmarkMachine?> getMachineFacts,
        Func<string, bool, bool, IProgress<string>?, IProgress<BenchmarkProgress>?, CancellationToken, Task<SweepOutcome>>? runSweepAsync = null,
        Func<IProgress<string>?, IDisposable?>? beginTemporaryChange = null)
        : this(
            () => measurementStatePath,
            () => benchmarkPath,
            getInstalledVoices,
            getMachineFacts,
            runSweepAsync ?? ThreadSweep.RunAsync,
            beginTemporaryChange ?? (static _ => null))
    {
    }

    private MeasurementCoordinator(
        Func<string> getMeasurementStatePath,
        Func<string> getBenchmarkPath,
        Func<IReadOnlyList<Voice>> getInstalledVoices,
        Func<string, BenchmarkMachine?> getMachineFacts,
        Func<string, bool, bool, IProgress<string>?, IProgress<BenchmarkProgress>?, CancellationToken, Task<SweepOutcome>> runSweepAsync,
        Func<IProgress<string>?, IDisposable?> beginTemporaryChange)
    {
        _getMeasurementStatePath = getMeasurementStatePath;
        _getBenchmarkPath = getBenchmarkPath;
        _getInstalledVoices = getInstalledVoices;
        _getMachineFacts = getMachineFacts;
        _runSweepAsync = runSweepAsync;
        _beginTemporaryChange = beginTemporaryChange;
        _latestSnapshot = EmptySnapshot();
    }

    public bool IsBusy
    {
        get { lock (_stateGate) { return _isBusy; } }
    }

    public MeasurementQueueSnapshot CurrentSnapshot
    {
        get { lock (_stateGate) { return _latestSnapshot; } }
    }

    public static BenchmarkMachine? BuildMachineFactsForVoice(string voiceId)
    {
        try
        {
            var settings = EngineSettingsRegistry.Load();
            var effective = settings.ResolveFor(voiceId);
            var activeEngine = WindowsSapiVoices.ResolveVoiceEngine(voiceId, DataPaths.BaseDir);
            var desc = EngineCapabilities.For(activeEngine);
            string activePrecision = WindowsSapiVoices.ResolveInstalledPrecision(
                activeEngine, MachineFacts.ModelsRoot, effective.Precision);
            return MachineFacts.Current(
                MachineFacts.ModelsRoot, settings.TotalStep, voiceId, effective.Language,
                desc.Key, activePrecision);
        }
        catch
        {
            return null;
        }
    }

    public void RequestCancel()
    {
        CancellationTokenSource? cts;
        lock (_stateGate)
        {
            cts = _activeCts;
            if (_isBusy)
            {
                _isCancelling = true;
                _activeStep = "Cancelling...";
            }
        }
        try { cts?.Cancel(); } catch { }
        PublishSnapshotFromCurrentDoc();
    }

    public MeasurementQueueSnapshot RefreshSync()
    {
        var doc = ReconcileCurrentDoc();
        return UpdateSnapshot(doc);
    }

    public async Task<MeasurementQueueSnapshot> RefreshAsync(CancellationToken ct = default)
    {
        var doc = await Task.Run(() => ReconcileCurrentDoc(), ct).ConfigureAwait(false);
        return UpdateSnapshot(doc);
    }

    public async Task<MeasurementQueueSnapshot> MarkNeedsMeasurementAsync(
        string voiceId,
        string? reason = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceId);
        var doc = await Task.Run(() =>
        {
            string statePath = _getMeasurementStatePath();
            MeasurementStateStore.MarkNeedsMeasurement(statePath, voiceId, reason);
            return ReconcileCurrentDoc();
        }, ct).ConfigureAwait(false);
        return UpdateSnapshot(doc);
    }

    public async Task<MeasurementQueueSnapshot> RemoveVoiceAsync(
        string voiceId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceId);
        var doc = await Task.Run(() =>
        {
            string statePath = _getMeasurementStatePath();
            MeasurementStateStore.RemoveVoice(statePath, voiceId);
            return ReconcileCurrentDoc();
        }, ct).ConfigureAwait(false);
        return UpdateSnapshot(doc);
    }

    public async Task<T> RunExclusiveAsync<T>(
        string operationLabel,
        string? voiceId,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        await _runGate.WaitAsync(ct).ConfigureAwait(false);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string? canonicalVoice = string.IsNullOrWhiteSpace(voiceId) ? null : MeasurementStateStore.NormalizeVoiceId(voiceId);
        string? engine = canonicalVoice is null ? null : ResolveEngineKey(canonicalVoice);

        lock (_stateGate)
        {
            _activeCts = linked;
            _isBusy = true;
            _isCancelling = false;
            _isMeasuringVoice = false;
            _activeOperation = operationLabel;
            _activeVoiceId = canonicalVoice;
            _activeEngine = engine;
            _activeStep = operationLabel;
            _stepIndex = 0;
            _stepTotal = 0;
            _queueIndex = 0;
            _queueTotal = 0;
            _lastRefusal = null;
        }
        PublishSnapshotFromCurrentDoc();

        try
        {
            return await action(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_stateGate)
            {
                _activeCts = null;
                _isBusy = false;
                _isCancelling = false;
                _activeOperation = null;
                ClearActiveVoiceLocked();
                _queueIndex = 0;
                _queueTotal = 0;
            }
            linked.Dispose();
            _runGate.Release();
            var doc = await Task.Run(() => ReconcileCurrentDoc(), CancellationToken.None).ConfigureAwait(false);
            UpdateSnapshot(doc);
        }
    }

    public Task<MeasurementBatchResult> MeasurePendingAsync(
        bool includeGpu = true,
        bool force = false,
        IProgress<string>? log = null,
        IProgress<BenchmarkProgress>? onRow = null,
        CancellationToken ct = default) =>
        MeasureVoicesInternalAsync(explicitVoices: null, remeasureAll: false, includeGpu, force, log, onRow, ct);

    public Task<MeasurementBatchResult> MeasureAllDownloadedAsync(
        bool includeGpu = true,
        bool force = false,
        IProgress<string>? log = null,
        IProgress<BenchmarkProgress>? onRow = null,
        CancellationToken ct = default) =>
        MeasureVoicesInternalAsync(explicitVoices: null, remeasureAll: true, includeGpu, force, log, onRow, ct);

    public Task<MeasurementBatchResult> MeasureSingleVoiceAsync(
        string voiceId,
        bool includeGpu = true,
        bool force = false,
        IProgress<string>? log = null,
        IProgress<BenchmarkProgress>? onRow = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceId);
        return MeasureVoicesInternalAsync(new[] { voiceId }, remeasureAll: true, includeGpu, force, log, onRow, ct);
    }

    private async Task<MeasurementBatchResult> MeasureVoicesInternalAsync(
        IReadOnlyList<string>? explicitVoices,
        bool remeasureAll,
        bool includeGpu,
        bool force,
        IProgress<string>? log,
        IProgress<BenchmarkProgress>? onRow,
        CancellationToken ct)
    {
        await _runGate.WaitAsync(ct).ConfigureAwait(false);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var runCt = linked.Token;

        lock (_stateGate)
        {
            _activeCts = linked;
            _isBusy = true;
            _isCancelling = false;
            _isMeasuringVoice = false;
            _activeOperation = remeasureAll ? "Measuring downloaded voices" : "Measuring pending voices";
            _activeVoiceId = null;
            _activeEngine = null;
            _activeStep = "Preparing queue...";
            _stepIndex = 0;
            _stepTotal = 0;
            _queueIndex = 0;
            _queueTotal = 0;
            _lastRefusal = null;
        }

        int attempted = 0;
        int measuredCount = 0;
        int failedCount = 0;
        bool cancelled = false;
        string? refusal = null;

        try
        {
            var initialDoc = await Task.Run(() => ReconcileCurrentDoc(), runCt).ConfigureAwait(false);
            UpdateSnapshot(initialDoc);

            var installedList = GetCanonicalInstalledVoices();
            var installedSet = new HashSet<string>(installedList, StringComparer.OrdinalIgnoreCase);

            var queue = new List<string>();
            if (explicitVoices is not null)
            {
                foreach (string raw in explicitVoices)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string canonical = MeasurementStateStore.NormalizeVoiceId(raw);
                    if (installedSet.Contains(canonical) && !queue.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                        queue.Add(canonical);
                }
            }
            else if (remeasureAll)
            {
                queue.AddRange(installedList);
            }
            else
            {
                foreach (string canonical in installedList)
                {
                    if (!initialDoc.Voices.TryGetValue(canonical, out var rec)
                        || rec.Status != MeasurementStatus.Measured)
                    {
                        queue.Add(canonical);
                    }
                }
            }

            if (queue.Count == 0)
            {
                lock (_stateGate)
                {
                    _lastNotice = installedList.Count == 0
                        ? "No downloaded voices to measure."
                        : "All downloaded voices are already measured.";
                }
                return new MeasurementBatchResult(0, 0, 0, false, null);
            }

            string statePath = _getMeasurementStatePath();
            string benchPath = _getBenchmarkPath();

            var relayLog = new InlineProgress(msg =>
            {
                log?.Report(msg);
                LogMessage?.Invoke(msg);
            });

            for (int i = 0; i < queue.Count; i++)
            {
                if (runCt.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                string canonicalVoice = queue[i];
                if (!IsVoiceInstalled(canonicalVoice))
                {
                    MeasurementStateStore.RemoveVoice(statePath, canonicalVoice);
                    UpdateSnapshot(ReconcileCurrentDoc());
                    continue;
                }

                attempted++;
                var facts = _getMachineFacts(canonicalVoice);
                string engineKey = facts?.Engine is { Length: > 0 } e ? e : ResolveEngineKey(canonicalVoice);
                string? precision = facts?.Precision;

                lock (_stateGate)
                {
                    _isMeasuringVoice = true;
                    _activeVoiceId = canonicalVoice;
                    _activeEngine = engineKey;
                    _activeStep = "Checking machine load...";
                    _stepIndex = 0;
                    _stepTotal = 0;
                    _queueIndex = i + 1;
                    _queueTotal = queue.Count;
                }
                MeasurementStateStore.MarkInProgress(statePath, canonicalVoice, engineKey, precision);
                UpdateSnapshot(ReconcileCurrentDoc(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { canonicalVoice }));

                var stepRowProgress = new InlineProgress<BenchmarkProgress>(p =>
                {
                    lock (_stateGate)
                    {
                        if (_activeVoiceId is not null)
                        {
                            _activeStep = p.Row.Failed
                                ? $"Row {p.Index}/{p.Total}: {p.Row.Label} failed"
                                : $"Row {p.Index}/{p.Total}: {p.Row.Label} ({p.Row.Provider})";
                            _stepIndex = p.Index;
                            _stepTotal = p.Total;
                        }
                    }
                    onRow?.Report(p);
                    RowMeasured?.Invoke(p);
                    PublishSnapshotFromCurrentDoc();
                });

                try
                {
                    using var restore = _beginTemporaryChange(relayLog);
                    var outcome = await _runSweepAsync(
                        canonicalVoice, includeGpu, force, relayLog, stepRowProgress, runCt).ConfigureAwait(false);

                    if (!IsVoiceInstalled(canonicalVoice))
                    {
                        lock (_stateGate) { ClearActiveVoiceLocked(); }
                        MeasurementStateStore.RemoveVoice(statePath, canonicalVoice);
                        UpdateSnapshot(ReconcileCurrentDoc());
                        continue;
                    }

                    if (outcome.Refusal is not null)
                    {
                        lock (_stateGate)
                        {
                            ClearActiveVoiceLocked();
                            _lastRefusal = outcome.Refusal;
                            _lastNotice = outcome.Refusal;
                        }
                        MeasurementStateStore.MarkNeedsMeasurement(statePath, canonicalVoice, "load_guard_refused");
                        relayLog.Report(outcome.Refusal);
                        if (!force)
                        {
                            refusal = outcome.Refusal;
                            break;
                        }
                    }
                    else if (outcome.Profile is { } profile)
                    {
                        lock (_stateGate) { ClearActiveVoiceLocked(); }
                        BenchmarkStore.TrySaveFor(benchPath, profile, out _);
                        var updatedDoc = MeasurementStateStore.MarkMeasured(statePath, canonicalVoice, profile);
                        measuredCount++;
                        string summary = updatedDoc.Voices.TryGetValue(canonicalVoice, out var updatedRec)
                            && !string.IsNullOrWhiteSpace(updatedRec.Summary)
                            ? updatedRec.Summary
                            : $"{profile.Provider}, {(profile.Threads == CpuBudget.Auto ? "auto" : profile.Threads)} threads";
                        lock (_stateGate)
                        {
                            _lastNotice = $"Measured {canonicalVoice}: {summary}";
                        }
                        foreach (string note in outcome.Notes)
                            relayLog.Report(note);
                    }
                    else
                    {
                        lock (_stateGate) { ClearActiveVoiceLocked(); }
                        string reason = outcome.Notes.Count > 0 ? outcome.Notes[0] : "Nothing could be measured.";
                        MeasurementStateStore.MarkFailed(statePath, canonicalVoice, engineKey, precision, reason);
                        failedCount++;
                        foreach (string note in outcome.Notes)
                            relayLog.Report(note);
                    }
                }
                catch (OperationCanceledException)
                {
                    lock (_stateGate)
                    {
                        ClearActiveVoiceLocked();
                        _lastNotice = $"Measurement cancelled during {canonicalVoice}.";
                    }
                    if (IsVoiceInstalled(canonicalVoice))
                        MeasurementStateStore.MarkCancelled(statePath, canonicalVoice, engineKey, precision);
                    else
                        MeasurementStateStore.RemoveVoice(statePath, canonicalVoice);

                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    lock (_stateGate)
                    {
                        ClearActiveVoiceLocked();
                        _lastNotice = $"Failed {canonicalVoice}: {ex.Message}";
                    }
                    if (IsVoiceInstalled(canonicalVoice))
                        MeasurementStateStore.MarkFailed(statePath, canonicalVoice, engineKey, precision, ex.Message);
                    else
                        MeasurementStateStore.RemoveVoice(statePath, canonicalVoice);

                    failedCount++;
                    relayLog.Report($"Measurement failed for {canonicalVoice}: {ex.Message}");
                }

                UpdateSnapshot(ReconcileCurrentDoc());
            }

            return new MeasurementBatchResult(attempted, measuredCount, failedCount, cancelled, refusal);
        }
        finally
        {
            lock (_stateGate)
            {
                _activeCts = null;
                _isBusy = false;
                _isCancelling = false;
                _activeOperation = null;
                ClearActiveVoiceLocked();
                _queueIndex = 0;
                _queueTotal = 0;
            }
            linked.Dispose();
            _runGate.Release();
            var finalDoc = await Task.Run(() => ReconcileCurrentDoc(), CancellationToken.None).ConfigureAwait(false);
            UpdateSnapshot(finalDoc);
        }
    }

    private List<string> GetCanonicalInstalledVoices()
    {
        var installed = _getInstalledVoices();
        var result = new List<string>(installed.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in installed)
        {
            if (string.IsNullOrWhiteSpace(v.QualifiedId)) continue;
            string canonical = MeasurementStateStore.NormalizeVoiceId(v.QualifiedId);
            if (seen.Add(canonical))
                result.Add(canonical);
        }
        return result;
    }

    private bool IsVoiceInstalled(string canonicalVoiceId)
    {
        foreach (string v in GetCanonicalInstalledVoices())
        {
            if (string.Equals(v, canonicalVoiceId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void ClearActiveVoiceLocked()
    {
        _isMeasuringVoice = false;
        _activeVoiceId = null;
        _activeEngine = null;
        _activeStep = null;
        _stepIndex = 0;
        _stepTotal = 0;
    }

    private MeasurementStateDocument ReconcileCurrentDoc(IReadOnlySet<string>? activeInProgress = null)
    {
        var installed = GetCanonicalInstalledVoices();
        if (activeInProgress is null)
        {
            string? activeVoice;
            bool measuringActive;
            lock (_stateGate)
            {
                measuringActive = _isBusy && _isMeasuringVoice;
                activeVoice = _activeVoiceId;
            }
            if (measuringActive && !string.IsNullOrWhiteSpace(activeVoice))
            {
                activeInProgress = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { activeVoice };
            }
        }

        return MeasurementStateStore.Reconcile(
            _getMeasurementStatePath(),
            installed,
            _getBenchmarkPath(),
            _getMachineFacts,
            activeInProgress);
    }

    private void PublishSnapshotFromCurrentDoc()
    {
        MeasurementQueueSnapshot snap;
        lock (_stateGate)
        {
            snap = BuildSnapshot(_latestSnapshot.Voices, _isBusy, _isCancelling,
                _activeOperation, _activeVoiceId, _activeEngine, _activeStep,
                _stepIndex, _stepTotal, _queueIndex, _queueTotal, _lastRefusal, _lastNotice);
            _latestSnapshot = snap;
        }
        SnapshotChanged?.Invoke(snap);
    }

    private MeasurementQueueSnapshot UpdateSnapshot(MeasurementStateDocument doc)
    {
        var records = doc.Voices.Values
            .OrderBy(r => r.VoiceId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        MeasurementQueueSnapshot snap;
        lock (_stateGate)
        {
            snap = BuildSnapshot(records, _isBusy, _isCancelling,
                _activeOperation, _activeVoiceId, _activeEngine, _activeStep,
                _stepIndex, _stepTotal, _queueIndex, _queueTotal, _lastRefusal, _lastNotice);
            _latestSnapshot = snap;
        }
        SnapshotChanged?.Invoke(snap);
        return snap;
    }

    private static MeasurementQueueSnapshot BuildSnapshot(
        IReadOnlyList<VoiceMeasurementRecord> all,
        bool isBusy,
        bool isCancelling,
        string? activeOperation,
        string? activeVoiceId,
        string? activeEngine,
        string? activeStep,
        int stepIndex,
        int stepTotal,
        int queueIndex,
        int queueTotal,
        string? lastRefusal,
        string? lastNotice)
    {
        var pending = new List<VoiceMeasurementRecord>();
        var measured = new List<VoiceMeasurementRecord>();
        foreach (var r in all)
        {
            if (r.Status == MeasurementStatus.Measured) measured.Add(r);
            else pending.Add(r);
        }
        return new MeasurementQueueSnapshot(
            Voices: all,
            Pending: pending,
            Measured: measured,
            IsBusy: isBusy,
            IsCancelling: isCancelling,
            ActiveOperation: activeOperation,
            ActiveVoiceId: activeVoiceId,
            ActiveEngine: activeEngine,
            ActiveStep: activeStep,
            StepIndex: stepIndex,
            StepTotal: stepTotal,
            QueueIndex: queueIndex,
            QueueTotal: queueTotal,
            LastRefusal: lastRefusal,
            LastNotice: lastNotice);
    }

    private static MeasurementQueueSnapshot EmptySnapshot() =>
        new(
            Array.Empty<VoiceMeasurementRecord>(),
            Array.Empty<VoiceMeasurementRecord>(),
            Array.Empty<VoiceMeasurementRecord>(),
            false, false, null, null, null, null, 0, 0, 0, 0, null, null);

    private static string ResolveEngineKey(string canonicalVoiceId)
    {
        if (VoiceId.TryParse(canonicalVoiceId, out var parsed) && parsed.Engine != VoiceEngine.Unspecified)
            return EngineCapabilities.KeyFor(parsed.Engine);
        return EngineCapabilities.Supertonic.Key;
    }

    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
