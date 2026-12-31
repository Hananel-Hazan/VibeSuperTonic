using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Ui.Services;

/// <summary>
/// Live snapshot of a downloaded voice's measurement state.
/// </summary>
public sealed record VoiceMeasurementRow(
    string VoiceId,
    string Engine,
    string Name,
    MeasurementStatus Status,
    string? Summary,
    string? MeasuredUtc,
    string? LastError = null);

/// <summary>
/// Client-scoped coordinator managing live benchmark/measurement sweeps across
/// tabs so switching away from <c>TuneTab</c> or <c>VoicesTab</c> never drops an
/// active measurement, progress stream, or cancel handle.
///
/// <para>Enforces the downloaded-only contract strictly: queues derive solely from
/// <see cref="VoicesPayload.Installed"/>, never from <see cref="VoicesPayload.Available"/>.</para>
/// </summary>
public sealed class MeasurementCoordinator
{
    private static readonly ConditionalWeakTable<DaemonClient, MeasurementCoordinator> Registry = new();

    private readonly DaemonClient _client;
    private readonly DaemonStateStore _store;
    private readonly object _gate = new();
    private readonly Dictionary<string, VoiceMeasurementRow> _sessionOverrides = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _runCts;
    private bool _isRunning;
    private bool _isStopping;
    private bool _showForceOverride;
    private bool _lastForceTargetWasPending;
    private string? _lastForceSingleVoice;
    private string? _activeVoiceId;
    private string? _activeEngine;
    private string? _activeStage;
    private int _activeStepIndex;
    private int _activeStepTotal;
    private string _activeStepLabel = "";
    private string _activeProvider = "";
    private string _statusHeadline = "";
    private readonly List<BenchmarkRow> _activeRows = [];
    private List<VoiceMeasurementRow> _allInstalled = [];

    private MeasurementCoordinator(DaemonClient client)
    {
        _client = client;
        _store = DaemonStateStore.For(client);
        _store.VoicesChanged += OnVoicesChanged;
        if (_store.CachedVoices is { } cached)
            ApplyVoicesPayload(cached);
    }

    public static MeasurementCoordinator For(DaemonClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return Registry.GetValue(client, static c => new MeasurementCoordinator(c));
    }

    public event Action? StateChanged;

    public bool IsRunning { get { lock (_gate) return _isRunning; } }
    public bool IsStopping { get { lock (_gate) return _isStopping; } }
    public bool ShowForceOverride { get { lock (_gate) return _showForceOverride; } }
    public string? ActiveVoiceId { get { lock (_gate) return _activeVoiceId; } }
    public string? ActiveEngine { get { lock (_gate) return _activeEngine; } }
    public string? ActiveStage { get { lock (_gate) return _activeStage; } }
    public int ActiveStepIndex { get { lock (_gate) return _activeStepIndex; } }
    public int ActiveStepTotal { get { lock (_gate) return _activeStepTotal; } }
    public string ActiveStepLabel { get { lock (_gate) return _activeStepLabel; } }
    public string ActiveProvider { get { lock (_gate) return _activeProvider; } }
    public string StatusHeadline { get { lock (_gate) return _statusHeadline; } }

    public IReadOnlyList<BenchmarkRow> ActiveRows
    {
        get { lock (_gate) return [.. _activeRows]; }
    }

    public IReadOnlyList<VoiceMeasurementRow> AllInstalled
    {
        get { lock (_gate) return [.. _allInstalled]; }
    }

    public IReadOnlyList<VoiceMeasurementRow> MeasuredVoices
    {
        get { lock (_gate) return _allInstalled.Where(r => r.Status == MeasurementStatus.Measured).ToList(); }
    }

    public IReadOnlyList<VoiceMeasurementRow> PendingVoices
    {
        get
        {
            lock (_gate)
            {
                return _allInstalled
                    .Where(r => r.Status is MeasurementStatus.NeedsMeasurement
                        or MeasurementStatus.Cancelled
                        or MeasurementStatus.Failed)
                    .ToList();
            }
        }
    }

    public VoiceMeasurementRow? FindInstalled(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return null;
        string canonical = NormalizeVoiceIdSafe(voiceId);
        lock (_gate)
        {
            return _allInstalled.FirstOrDefault(r =>
                string.Equals(r.VoiceId, canonical, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.VoiceId, voiceId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public async Task RefreshVoicesAsync(CancellationToken cancellationToken = default)
    {
        var payload = await _store.GetVoicesAsync(force: true, cancellationToken).ConfigureAwait(false);
        if (payload is not null)
            ApplyVoicesPayload(payload);
    }

    /// <summary>
    /// Run a single-voice benchmark (or default active voice when <paramref name="voiceId"/> is null),
    /// preserving exact <see cref="TuneTab.RunBenchmarkAsync"/> semantics while streaming live steps.
    /// </summary>
    public async Task<(Response? Reply, bool Cancelled, bool AlreadyRunning)> RunSingleAsync(
        string? voiceId = null,
        bool force = false)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_isRunning || _isStopping)
                return (null, false, true);

            _isRunning = true;
            _isStopping = false;
            _showForceOverride = false;
            _lastForceTargetWasPending = false;
            _lastForceSingleVoice = voiceId;
            _activeVoiceId = string.IsNullOrWhiteSpace(voiceId) ? null : NormalizeVoiceIdSafe(voiceId);
            _activeEngine = ResolveEngineFromVoiceId(_activeVoiceId);
            _activeStage = "checking_load";
            _activeStepIndex = 0;
            _activeStepTotal = 0;
            _activeStepLabel = force ? "Measuring anyway…" : "Starting measurement…";
            _activeProvider = "";
            _activeRows.Clear();
            _statusHeadline = force
                ? "measuring anyway…"
                : "measuring… this takes about a minute, and the daemon cannot speak while it runs.";
            cts = new CancellationTokenSource();
            _runCts = cts;
        }
        NotifyChanged();

        Response? final = null;
        bool cancelled = false;
        try
        {
            final = await ExecuteVoiceBenchmarkAsync(voiceId, force, cts.Token).ConfigureAwait(false);

            if (cts.IsCancellationRequested)
            {
                cancelled = true;
                RecordCancelledState(voiceId);
            }
            else if (final is not null && !final.Ok)
            {
                if (!force && IsBusyError(final.Error))
                {
                    lock (_gate)
                    {
                        _showForceOverride = true;
                        _lastForceTargetWasPending = false;
                        _lastForceSingleVoice = voiceId;
                        _statusHeadline = $"{final.Error} A result measured now is worth less; measure anyway?";
                    }
                }
                else
                {
                    lock (_gate)
                    {
                        _statusHeadline = final.Error ?? "the benchmark failed without saying why.";
                    }
                }
            }
            else if (final?.Benchmark is { } result)
            {
                RecordMeasuredResult(voiceId ?? result.Profile.Machine?.Voice, result);
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            RecordCancelledState(voiceId);
        }
        finally
        {
            await FinishRunAsync(cts).ConfigureAwait(false);
        }

        return (final, cancelled, false);
    }

    /// <summary>
    /// Measure all downloaded voices currently marked as pending
    /// (<see cref="MeasurementStatus.NeedsMeasurement"/>, <see cref="MeasurementStatus.Cancelled"/>,
    /// or <see cref="MeasurementStatus.Failed"/>).
    /// </summary>
    public Task MeasurePendingAsync(bool force = false) =>
        RunQueueAsync(onlyPending: true, force: force);

    /// <summary>
    /// Re-measure all downloaded voices regardless of current status.
    /// </summary>
    public Task RemeasureAllDownloadedAsync(bool force = false) =>
        RunQueueAsync(onlyPending: false, force: force);

    /// <summary>
    /// Re-measure a single downloaded voice (rejected if not installed).
    /// </summary>
    public async Task<(Response? Reply, bool Cancelled, bool AlreadyRunning)> RemeasureSelectedAsync(
        string voiceId,
        bool force = false)
    {
        if (string.IsNullOrWhiteSpace(voiceId))
            return (Response.Fail("Select a downloaded voice first."), false, false);

        var installed = FindInstalled(voiceId);
        if (installed is null)
        {
            if (_allInstalled.Count == 0)
                await RefreshVoicesAsync().ConfigureAwait(false);
            installed = FindInstalled(voiceId);
        }

        if (installed is null)
        {
            lock (_gate)
                _statusHeadline = $"'{voiceId}' is not downloaded — only downloaded voices can be measured.";
            NotifyChanged();
            return (Response.Fail($"'{voiceId}' is not downloaded — only downloaded voices can be measured."), false, false);
        }

        return await RunSingleAsync(installed.VoiceId, force).ConfigureAwait(false);
    }

    public Task MeasureAnywayForceAsync()
    {
        bool pending;
        string? singleVoice;
        lock (_gate)
        {
            pending = _lastForceTargetWasPending;
            singleVoice = _lastForceSingleVoice;
        }
        return pending ? MeasurePendingAsync(force: true) : RunSingleAsync(singleVoice, force: true);
    }

    /// <summary>
    /// Cancel any active benchmark sweep immediately by cancelling the streaming CTS
    /// (which closes the streaming socket) and keeping triggers disabled until teardown completes.
    /// </summary>
    public void Cancel()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (!_isRunning) return;
            _isStopping = true;
            _activeStage = "cancelling";
            _activeStepLabel = "Stopping benchmark…";
            _statusHeadline = "Stopping benchmark…";
            cts = _runCts;
        }
        NotifyChanged();

        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task RunQueueAsync(bool onlyPending, bool force)
    {
        if (_allInstalled.Count == 0)
            await RefreshVoicesAsync().ConfigureAwait(false);

        List<VoiceMeasurementRow> targets;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_isRunning || _isStopping) return;

            targets = (onlyPending
                ? _allInstalled.Where(r => r.Status is MeasurementStatus.NeedsMeasurement
                    or MeasurementStatus.Cancelled
                    or MeasurementStatus.Failed)
                : _allInstalled).ToList();

            if (targets.Count == 0)
            {
                _statusHeadline = onlyPending
                    ? "All downloaded voices are already measured."
                    : "No downloaded voices found to measure.";
                NotifyChanged();
                return;
            }

            _isRunning = true;
            _isStopping = false;
            _showForceOverride = false;
            _lastForceTargetWasPending = onlyPending;
            _lastForceSingleVoice = null;
            _statusHeadline = $"Measuring {targets.Count} downloaded voice{(targets.Count == 1 ? "" : "s")}…";
            cts = new CancellationTokenSource();
            _runCts = cts;
        }
        NotifyChanged();

        int completedCount = 0;
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                if (cts.IsCancellationRequested) break;
                var target = targets[i];

                lock (_gate)
                {
                    _activeVoiceId = target.VoiceId;
                    _activeEngine = target.Engine;
                    _activeStage = "checking_load";
                    _activeStepIndex = 0;
                    _activeStepTotal = 0;
                    _activeStepLabel = $"Preparing ({i + 1}/{targets.Count})";
                    _activeProvider = "";
                    _activeRows.Clear();
                    _statusHeadline = $"Measuring {target.VoiceId} ({i + 1} of {targets.Count})…";
                    UpdateRowInMemoryLocked(target.VoiceId, MeasurementStatus.InProgress, null, null, null);
                }
                NotifyChanged();

                Response? reply;
                try
                {
                    reply = await ExecuteVoiceBenchmarkAsync(target.VoiceId, force, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    RecordCancelledState(target.VoiceId);
                    break;
                }

                if (cts.IsCancellationRequested)
                {
                    RecordCancelledState(target.VoiceId);
                    break;
                }

                if (reply is null)
                {
                    RecordFailedState(target.VoiceId, "No daemon answered.");
                    break;
                }

                if (!reply.Ok)
                {
                    if (!force && IsBusyError(reply.Error))
                    {
                        // Reset active voice back to NeedsMeasurement (not Failed) and stop remaining un-forced queue cleanly.
                        lock (_gate)
                        {
                            UpdateRowInMemoryLocked(target.VoiceId, MeasurementStatus.NeedsMeasurement, null, null, null);
                            _showForceOverride = true;
                            _lastForceTargetWasPending = onlyPending;
                            _statusHeadline = $"{reply.Error} Stopped remaining queue ({completedCount} completed). Measure anyway (force)?";
                        }
                        NotifyChanged();
                        break;
                    }

                    RecordFailedState(target.VoiceId, reply.Error ?? "benchmark failed");
                    continue;
                }

                if (reply.Benchmark is { } result)
                {
                    completedCount++;
                    RecordMeasuredResult(target.VoiceId, result);
                }
            }
        }
        finally
        {
            await FinishRunAsync(cts).ConfigureAwait(false);
        }
    }

    private async Task<Response?> ExecuteVoiceBenchmarkAsync(
        string? voiceId,
        bool force,
        CancellationToken ct)
    {
        var req = new Request
        {
            Verb = RequestVerb.Benchmark,
            Voice = string.IsNullOrWhiteSpace(voiceId) ? null : voiceId,
            Force = force ? true : null,
            StreamSteps = true,
        };

        const int maxBusyRetries = 3;
        for (int attempt = 0; attempt <= maxBusyRetries; attempt++)
        {
            var reply = await _client.SendStreamingAsync(
                req,
                streamReply => HandleStreamReply(streamReply, voiceId),
                ct).ConfigureAwait(false);

            if (reply is { Ok: false, Error: { } err }
                && err.Contains("already running", StringComparison.OrdinalIgnoreCase)
                && attempt < maxBusyRetries
                && !ct.IsCancellationRequested)
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
                continue;
            }

            return reply;
        }

        return null;
    }

    private void HandleStreamReply(Response reply, string? requestedVoiceId)
    {
        if (reply.BenchmarkStep is { } step)
        {
            lock (_gate)
            {
                if (!string.IsNullOrWhiteSpace(step.VoiceId))
                    _activeVoiceId = NormalizeVoiceIdSafe(step.VoiceId);
                else if (!string.IsNullOrWhiteSpace(requestedVoiceId))
                    _activeVoiceId = NormalizeVoiceIdSafe(requestedVoiceId);

                if (!string.IsNullOrWhiteSpace(step.Engine))
                    _activeEngine = step.Engine;
                _activeStage = step.Stage;
                _activeStepIndex = step.StepIndex;
                _activeStepTotal = step.StepTotal;
                _activeStepLabel = step.StepLabel;
                _activeProvider = step.Provider;

                if (step.Stage == "calibrating")
                    _statusHeadline = $"{_activeVoiceId ?? _activeEngine}: calibrating rate curve…";
                else if (step.Stage == "checking_load")
                    _statusHeadline = $"{_activeVoiceId ?? _activeEngine}: checking machine load…";
                else if (step.Stage == "warming_up")
                    _statusHeadline = $"{_activeVoiceId ?? _activeEngine}: warming up {step.StepLabel}…";
                else if (step.Stage == "measuring_row" && step.MedianWallMs is { } ms && step.Rtf is { } rtf)
                    _statusHeadline = $"{step.StepIndex} of {step.StepTotal}: {step.StepLabel} — {ms:F0} ms, RTF {rtf:F3}";
            }
        }

        if (reply.Progress is { } p)
        {
            lock (_gate)
            {
                int existingIdx = _activeRows.FindIndex(r =>
                    string.Equals(r.Label, p.Row.Label, StringComparison.Ordinal)
                    && r.Threads == p.Row.Threads
                    && string.Equals(r.Provider, p.Row.Provider, StringComparison.Ordinal));
                if (existingIdx >= 0) _activeRows[existingIdx] = p.Row;
                else _activeRows.Add(p.Row);

                _activeStepIndex = p.Index;
                _activeStepTotal = p.Total;
                _activeStepLabel = p.Row.Label;
                _activeProvider = p.Row.Provider;
                if (reply.BenchmarkStep is null)
                    _activeStage = p.Row.Failed ? "failed" : "measuring_row";

                _statusHeadline = p.Row.Failed
                    ? $"{p.Index} of {p.Total}: {p.Row.Label} could not be measured ({p.Row.Error})"
                    : $"{p.Index} of {p.Total}: {p.Row.Label} — {p.Row.MedianWallMs:F0} ms, RTF {p.Row.Rtf:F3}, {p.Row.AvgCores:F1} cores busy";
            }
        }

        NotifyChanged();
    }

    private void RecordMeasuredResult(string? voiceId, BenchmarkPayload result)
    {
        string? canonical = !string.IsNullOrWhiteSpace(voiceId) ? NormalizeVoiceIdSafe(voiceId) : null;
        string summary = FormatSummary(result.Profile);
        string picked = result.Profile.Threads == CpuBudget.Auto
            ? "auto"
            : $"{result.Profile.Threads} threads";
        string headline = $"measured: {result.Profile.Provider}, {picked}"
            + (result.Profile.Winner is { } w ? $" — RTF {w.Rtf:F3}, {w.AvgCores:F1} cores busy" : "")
            + (result.Saved ? $". Saved to {result.Path}." : ". NOT saved — this install is read-only.")
            + (result.Notes.Count > 0 ? " " + string.Join(" ", result.Notes) : "");

        lock (_gate)
        {
            _statusHeadline = headline;
            if (canonical is not null)
            {
                UpdateRowInMemoryLocked(
                    canonical,
                    MeasurementStatus.Measured,
                    summary,
                    result.Profile.MeasuredUtc,
                    null);
            }
        }
        NotifyChanged();
    }

    private void RecordCancelledState(string? voiceId)
    {
        string? canonical = !string.IsNullOrWhiteSpace(voiceId) ? NormalizeVoiceIdSafe(voiceId) : _activeVoiceId;
        lock (_gate)
        {
            _statusHeadline = "benchmark cancelled";
            if (!string.IsNullOrWhiteSpace(canonical))
                UpdateRowInMemoryLocked(canonical, MeasurementStatus.Cancelled, null, null, null);
        }
        NotifyChanged();
    }

    private void RecordFailedState(string? voiceId, string error)
    {
        string? canonical = !string.IsNullOrWhiteSpace(voiceId) ? NormalizeVoiceIdSafe(voiceId) : _activeVoiceId;
        lock (_gate)
        {
            _statusHeadline = error;
            if (!string.IsNullOrWhiteSpace(canonical))
                UpdateRowInMemoryLocked(canonical, MeasurementStatus.Failed, null, null, error);
        }
        NotifyChanged();
    }

    private async Task FinishRunAsync(CancellationTokenSource cts)
    {
        bool wasCancelled = cts.IsCancellationRequested;
        lock (_gate)
        {
            _activeVoiceId = null;
            _activeEngine = null;
            _activeStage = null;
            _activeStepIndex = 0;
            _activeStepTotal = 0;
            _activeStepLabel = "";
            _activeProvider = "";
        }

        try
        {
            if (wasCancelled)
            {
                // Brief settle window so daemon PersistCancelledOrPrune + _benchmarking = 0
                // finishes cleanly before re-enabling triggers.
                await Task.Delay(50).ConfigureAwait(false);
            }

            try
            {
                var voices = await _store.GetVoicesAsync(force: true).ConfigureAwait(false);
                if (voices is not null)
                    ApplyVoicesPayload(voices, clearSessionOverridesWhenAuthoritative: true);
            }
            catch
            {
                // Best effort when daemon is offline or fake client returns null.
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_runCts, cts))
                    _runCts = null;
                _isRunning = false;
                _isStopping = false;
                for (int i = 0; i < _allInstalled.Count; i++)
                {
                    if (_allInstalled[i].Status == MeasurementStatus.InProgress)
                        _allInstalled[i] = _allInstalled[i] with { Status = MeasurementStatus.NeedsMeasurement };
                }
            }
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
            NotifyChanged();
        }
    }

    private void OnVoicesChanged(VoicesPayload? payload)
    {
        if (payload is null)
        {
            lock (_gate)
            {
                _allInstalled.Clear();
                _sessionOverrides.Clear();
            }
            NotifyChanged();
            return;
        }
        ApplyVoicesPayload(payload);
    }

    private void ApplyVoicesPayload(VoicesPayload payload, bool clearSessionOverridesWhenAuthoritative = false)
    {
        lock (_gate)
        {
            var installedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<VoiceMeasurementRow>(payload.Installed.Count);

            foreach (var v in payload.Installed)
            {
                string canonical = NormalizeVoiceIdSafe(v.Id);
                installedIds.Add(canonical);

                bool hasWireStatus = MeasurementStatusExtensions.TryParse(v.MeasurementStatus, out var wireStatus);
                MeasurementStatus status = hasWireStatus ? wireStatus : MeasurementStatus.NeedsMeasurement;
                string? summary = v.MeasurementSummary;
                string? measuredUtc = v.MeasuredUtc;
                string? lastError = null;

                if (clearSessionOverridesWhenAuthoritative && hasWireStatus)
                {
                    // Keep session override only if daemon did not report status yet;
                    // if daemon reports an authoritative status, prefer daemon state.
                    _sessionOverrides.Remove(canonical);
                }

                if (_sessionOverrides.TryGetValue(canonical, out var ov) && !hasWireStatus)
                {
                    status = ov.Status;
                    summary = ov.Summary ?? summary;
                    measuredUtc = ov.MeasuredUtc ?? measuredUtc;
                    lastError = ov.LastError;
                }

                if (_isRunning && _activeVoiceId is not null
                    && string.Equals(_activeVoiceId, canonical, StringComparison.OrdinalIgnoreCase))
                {
                    status = MeasurementStatus.InProgress;
                }

                rows.Add(new VoiceMeasurementRow(
                    canonical,
                    v.Engine ?? ResolveEngineFromVoiceId(canonical) ?? "supertonic",
                    v.Name ?? v.Id,
                    status,
                    summary,
                    measuredUtc,
                    lastError));
            }

            // Prune any uninstalled voices from session overrides (downloaded-only contract).
            foreach (string key in _sessionOverrides.Keys.ToArray())
            {
                if (!installedIds.Contains(key))
                    _sessionOverrides.Remove(key);
            }

            _allInstalled = rows;
        }
        NotifyChanged();
    }

    private void UpdateRowInMemoryLocked(
        string canonicalVoiceId,
        MeasurementStatus status,
        string? summary,
        string? measuredUtc,
        string? lastError)
    {
        int idx = _allInstalled.FindIndex(r =>
            string.Equals(r.VoiceId, canonicalVoiceId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            var cur = _allInstalled[idx];
            var updated = cur with
            {
                Status = status,
                Summary = summary ?? (status == MeasurementStatus.Measured ? cur.Summary : null),
                MeasuredUtc = measuredUtc ?? (status == MeasurementStatus.Measured ? cur.MeasuredUtc : null),
                LastError = lastError,
            };
            _allInstalled[idx] = updated;
            _sessionOverrides[canonicalVoiceId] = updated;
        }
        else
        {
            var created = new VoiceMeasurementRow(
                canonicalVoiceId,
                ResolveEngineFromVoiceId(canonicalVoiceId) ?? "supertonic",
                canonicalVoiceId,
                status,
                summary,
                measuredUtc,
                lastError);
            _sessionOverrides[canonicalVoiceId] = created;
        }
    }

    private void NotifyChanged()
    {
        var handler = StateChanged;
        if (handler is null) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            handler();
        }
        else
        {
            Dispatcher.UIThread.Post(handler);
        }
    }

    private static bool IsBusyError(string? error) =>
        !string.IsNullOrWhiteSpace(error) && error.Contains("busy", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeVoiceIdSafe(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return "";
        try { return MeasurementStateStore.NormalizeVoiceId(voiceId); }
        catch { return voiceId.Trim(); }
    }

    private static string? ResolveEngineFromVoiceId(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return null;
        if (VoiceId.TryParse(voiceId, out var parsed) && parsed.Engine != VoiceEngine.Unspecified)
            return EngineCapabilities.KeyFor(parsed.Engine);
        return null;
    }

    private static string FormatSummary(BenchmarkProfile profile)
    {
        string threads = profile.Threads == CpuBudget.Auto
            ? "auto"
            : profile.Threads.ToString(CultureInfo.InvariantCulture);
        string head = $"{profile.Provider}, {threads} threads";
        if (profile.Winner is { } w && w.MedianWallMs > 0)
            return string.Create(CultureInfo.InvariantCulture, $"{head}, {w.MedianWallMs:F0} ms, {w.Rtf:F2}x RTF");
        return head;
    }
}
