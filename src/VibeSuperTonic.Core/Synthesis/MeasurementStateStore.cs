using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using VibeSuperTonic.Core.IO;

namespace VibeSuperTonic.Core.Synthesis;

/// <summary>
/// Thread-safe, crash-safe, per-voice measurement lifecycle store backed atomically by
/// <c>data/measurement-state.json</c>.
///
/// <para>Every read-modify-write operation serializes on a process-wide per-normalized-path
/// <see cref="SemaphoreSlim"/>, reloads the latest disk state inside the gate, and writes
/// atomically via <see cref="AtomicFile"/> using <see cref="MeasurementStateJsonContext"/>.</para>
/// </summary>
public static class MeasurementStateStore
{
    public const string FileName = "measurement-state.json";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static string NormalizeStorePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Directory.Exists(path))
            throw new ArgumentException($"{path} is a directory. Expected file path ending in {FileName}.", nameof(path));

        try { return Path.GetFullPath(path.Trim()); }
        catch { return path.Trim(); }
    }

    private static SemaphoreSlim GateFor(string normalizedPath) =>
        PathLocks.GetOrAdd(normalizedPath, static _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Normalize any bare or qualified voice ID to its canonical engine-qualified key
    /// (e.g. <c>"M1"</c> -> <c>"supertonic:M1"</c>, <c>"piper:en_GB-vctk-medium#12"</c> -> <c>"piper:en_GB-vctk-medium"</c>).
    /// </summary>
    public static string NormalizeVoiceId(string voiceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceId);
        var parsed = VoiceId.Parse(voiceId);
        var engine = parsed.Engine == VoiceEngine.Unspecified ? VoiceEngine.Supertonic : parsed.Engine;
        return VoiceId.For(engine, parsed.Bare).ToString();
    }

    public static MeasurementStateDocument Load(
        string path,
        IReadOnlySet<string>? activeInProgressVoices = null)
    {
        string normalized = NormalizeStorePath(path);
        var gate = GateFor(normalized);
        gate.Wait();
        try
        {
            return LoadUnlocked(normalized, activeInProgressVoices);
        }
        finally
        {
            gate.Release();
        }
    }

    public static async Task<MeasurementStateDocument> LoadAsync(
        string path,
        IReadOnlySet<string>? activeInProgressVoices = null,
        CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeStorePath(path);
        var gate = GateFor(normalized);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return LoadUnlocked(normalized, activeInProgressVoices);
        }
        finally
        {
            gate.Release();
        }
    }

    public static MeasurementStateDocument Reconcile(
        string path,
        IReadOnlyCollection<string> installedVoices,
        string? benchmarkPath,
        Func<string, BenchmarkMachine?> machineFactsForVoice,
        IReadOnlySet<string>? activeInProgressVoices = null)
    {
        ArgumentNullException.ThrowIfNull(installedVoices);
        ArgumentNullException.ThrowIfNull(machineFactsForVoice);

        string normalized = NormalizeStorePath(path);
        var gate = GateFor(normalized);
        gate.Wait();
        try
        {
            return ReconcileUnlocked(
                normalized, installedVoices, benchmarkPath, machineFactsForVoice, activeInProgressVoices);
        }
        finally
        {
            gate.Release();
        }
    }

    public static async Task<MeasurementStateDocument> ReconcileAsync(
        string path,
        IReadOnlyCollection<string> installedVoices,
        string? benchmarkPath,
        Func<string, BenchmarkMachine?> machineFactsForVoice,
        IReadOnlySet<string>? activeInProgressVoices = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(installedVoices);
        ArgumentNullException.ThrowIfNull(machineFactsForVoice);

        string normalized = NormalizeStorePath(path);
        var gate = GateFor(normalized);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return ReconcileUnlocked(
                normalized, installedVoices, benchmarkPath, machineFactsForVoice, activeInProgressVoices);
        }
        finally
        {
            gate.Release();
        }
    }

    public static MeasurementStateDocument MarkNeedsMeasurement(
        string path,
        string voiceId,
        string? reason = null)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return Mutate(path, doc => ApplyNeedsMeasurement(doc, canonical, reason));
    }

    public static bool TryMarkNeedsMeasurement(
        string path,
        string voiceId,
        string? reason,
        out string? error)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return TryMutate(path, doc => ApplyNeedsMeasurement(doc, canonical, reason), out error);
    }

    public static Task<MeasurementStateDocument> MarkNeedsMeasurementAsync(
        string path,
        string voiceId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return MutateAsync(path, doc => ApplyNeedsMeasurement(doc, canonical, reason), cancellationToken);
    }

    public static MeasurementStateDocument MarkInProgress(
        string path,
        string voiceId,
        string? engine = null,
        string? precision = null)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return Mutate(path, doc => ApplyInProgress(doc, canonical, engine, precision));
    }

    public static bool TryMarkInProgress(
        string path,
        string voiceId,
        string? engine,
        string? precision,
        out string? error)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return TryMutate(path, doc => ApplyInProgress(doc, canonical, engine, precision), out error);
    }

    public static Task<MeasurementStateDocument> MarkInProgressAsync(
        string path,
        string voiceId,
        string? engine = null,
        string? precision = null,
        CancellationToken cancellationToken = default)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return MutateAsync(path, doc => ApplyInProgress(doc, canonical, engine, precision), cancellationToken);
    }

    public static MeasurementStateDocument MarkMeasured(
        string path,
        string voiceId,
        BenchmarkProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string canonical = NormalizeVoiceId(voiceId);
        return Mutate(path, doc => ApplyMeasured(doc, canonical, profile));
    }

    public static bool TryMarkMeasured(
        string path,
        string voiceId,
        BenchmarkProfile profile,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string canonical = NormalizeVoiceId(voiceId);
        return TryMutate(path, doc => ApplyMeasured(doc, canonical, profile), out error);
    }

    public static Task<MeasurementStateDocument> MarkMeasuredAsync(
        string path,
        string voiceId,
        BenchmarkProfile profile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string canonical = NormalizeVoiceId(voiceId);
        return MutateAsync(path, doc => ApplyMeasured(doc, canonical, profile), cancellationToken);
    }

    public static MeasurementStateDocument MarkCancelled(
        string path,
        string voiceId,
        string? engine = null,
        string? precision = null)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return Mutate(path, doc => ApplyCancelled(doc, canonical, engine, precision));
    }

    public static bool TryMarkCancelled(
        string path,
        string voiceId,
        string? engine,
        string? precision,
        out string? error)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return TryMutate(path, doc => ApplyCancelled(doc, canonical, engine, precision), out error);
    }

    public static Task<MeasurementStateDocument> MarkCancelledAsync(
        string path,
        string voiceId,
        string? engine = null,
        string? precision = null,
        CancellationToken cancellationToken = default)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return MutateAsync(path, doc => ApplyCancelled(doc, canonical, engine, precision), cancellationToken);
    }

    public static MeasurementStateDocument MarkFailed(
        string path,
        string voiceId,
        string? engine,
        string? precision,
        string? errorMessage)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return Mutate(path, doc => ApplyFailed(doc, canonical, engine, precision, errorMessage));
    }

    public static bool TryMarkFailed(
        string path,
        string voiceId,
        string? engine,
        string? precision,
        string? errorMessage,
        out string? error)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return TryMutate(path, doc => ApplyFailed(doc, canonical, engine, precision, errorMessage), out error);
    }

    public static Task<MeasurementStateDocument> MarkFailedAsync(
        string path,
        string voiceId,
        string? engine,
        string? precision,
        string? errorMessage,
        CancellationToken cancellationToken = default)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return MutateAsync(path, doc => ApplyFailed(doc, canonical, engine, precision, errorMessage), cancellationToken);
    }

    public static MeasurementStateDocument RemoveVoice(string path, string voiceId)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return Mutate(path, doc => doc.Voices.Remove(canonical));
    }

    public static bool TryRemoveVoice(string path, string voiceId, out string? error)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return TryMutate(path, doc => doc.Voices.Remove(canonical), out error);
    }

    public static Task<MeasurementStateDocument> RemoveVoiceAsync(
        string path,
        string voiceId,
        CancellationToken cancellationToken = default)
    {
        string canonical = NormalizeVoiceId(voiceId);
        return MutateAsync(path, doc => doc.Voices.Remove(canonical), cancellationToken);
    }

    private static MeasurementStateDocument Mutate(string path, Func<MeasurementStateDocument, bool> apply)
    {
        string normalized = NormalizeStorePath(path);
        var gate = GateFor(normalized);
        gate.Wait();
        try
        {
            var doc = ReadUnlocked(normalized);
            if (apply(doc))
                WriteUnlocked(normalized, doc);
            return doc;
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool TryMutate(string path, Func<MeasurementStateDocument, bool> apply, out string? error)
    {
        try
        {
            _ = Mutate(path, apply);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static async Task<MeasurementStateDocument> MutateAsync(
        string path,
        Func<MeasurementStateDocument, bool> apply,
        CancellationToken cancellationToken)
    {
        string normalized = NormalizeStorePath(path);
        var gate = GateFor(normalized);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var doc = ReadUnlocked(normalized);
            if (apply(doc))
                WriteUnlocked(normalized, doc);
            return doc;
        }
        finally
        {
            gate.Release();
        }
    }

    private static MeasurementStateDocument LoadUnlocked(
        string normalizedPath,
        IReadOnlySet<string>? activeInProgressVoices)
    {
        var doc = ReadUnlocked(normalizedPath);
        if (ResetInterruptedInProgress(doc, activeInProgressVoices) && File.Exists(normalizedPath))
        {
            try { WriteUnlocked(normalizedPath, doc); }
            catch { /* best effort on read-only stores */ }
        }
        return doc;
    }

    private static MeasurementStateDocument ReconcileUnlocked(
        string normalizedPath,
        IReadOnlyCollection<string> installedVoices,
        string? benchmarkPath,
        Func<string, BenchmarkMachine?> machineFactsForVoice,
        IReadOnlySet<string>? activeInProgressVoices)
    {
        var doc = ReadUnlocked(normalizedPath);
        bool changed = false;

        var activeSet = NormalizeSet(activeInProgressVoices);
        var installedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string v in installedVoices)
        {
            if (string.IsNullOrWhiteSpace(v)) continue;
            installedSet.Add(NormalizeVoiceId(v));
        }

        // 1. Strict downloaded-only pruning: remove any entry not in installedVoices.
        var toRemove = new List<string>();
        foreach (string existingKey in doc.Voices.Keys)
        {
            if (!installedSet.Contains(existingKey))
                toRemove.Add(existingKey);
        }
        foreach (string key in toRemove)
        {
            doc.Voices.Remove(key);
            changed = true;
        }

        // Load benchmark.json once if a path was provided.
        bool checkBenchmarkFile = !string.IsNullOrWhiteSpace(benchmarkPath);
        BenchmarkProfile? benchRoot = null;
        if (checkBenchmarkFile)
        {
            try { benchRoot = BenchmarkStore.Load(benchmarkPath!); }
            catch { benchRoot = null; }
        }

        string nowUtc = NowUtc();

        // 2. Reconcile every currently installed voice.
        foreach (string canonical in installedSet)
        {
            BenchmarkMachine? now = machineFactsForVoice(canonical);
            bool hasExisting = doc.Voices.TryGetValue(canonical, out var existing);

            if (activeSet is not null && activeSet.Contains(canonical))
            {
                if (!hasExisting || existing!.Status != MeasurementStatus.InProgress)
                {
                    ApplyInProgress(doc, canonical, now?.Engine, ResolvePrecisionForVoice(canonical, now?.Precision));
                    changed = true;
                }
                continue;
            }

            if (hasExisting)
            {
                var rec = existing!;
                if (rec.Status == MeasurementStatus.InProgress)
                {
                    doc.Voices[canonical] = ResetToNeedsMeasurement(canonical, rec, "interrupted_in_progress", nowUtc);
                    changed = true;
                }
                else if (rec.Status == MeasurementStatus.Measured)
                {
                    string? staleReason = CheckMeasuredStaleness(rec, now, checkBenchmarkFile, benchRoot);
                    if (staleReason is not null)
                    {
                        doc.Voices[canonical] = ResetToNeedsMeasurement(canonical, rec, staleReason, nowUtc);
                        changed = true;
                    }
                }
                // NeedsMeasurement, Cancelled, and Failed remain eligible and untouched.
                continue;
            }

            // No entry in measurement-state.json yet: check legacy benchmark.json promotion ONLY when
            // Machine.Voice matches this exact canonical voice and StalenessAgainst(now) is empty.
            if (checkBenchmarkFile && benchRoot is not null && now is not null)
            {
                var candidate = BenchmarkStore.SelectFor(benchRoot, now);
                if (candidate is not null
                    && candidate.Machine is not null
                    && !string.IsNullOrWhiteSpace(candidate.Machine.Voice)
                    && string.Equals(NormalizeVoiceId(candidate.Machine.Voice), canonical, StringComparison.OrdinalIgnoreCase)
                    && candidate.StalenessAgainst(now).Count == 0)
                {
                    doc.Voices[canonical] = CreateMeasuredRecord(canonical, candidate, nowUtc);
                    changed = true;
                    continue;
                }
            }

            doc.Voices[canonical] = new VoiceMeasurementRecord(
                VoiceId: canonical,
                Status: MeasurementStatus.NeedsMeasurement,
                Engine: ResolveEngineKey(canonical, now?.Engine),
                Precision: ResolvePrecisionForVoice(canonical, now?.Precision),
                LastReason: "installed_on_disk",
                UpdatedUtc: nowUtc);
            changed = true;
        }

        if (changed)
        {
            try { WriteUnlocked(normalizedPath, doc); }
            catch { /* best effort on read-only stores */ }
        }

        return doc;
    }

    private static string? CheckMeasuredStaleness(
        VoiceMeasurementRecord rec,
        BenchmarkMachine? now,
        bool checkBenchmarkFile,
        BenchmarkProfile? benchRoot)
    {
        if (now is null) return null;

        if (!string.Equals(rec.MachineId, now.MachineId, StringComparison.Ordinal))
            return "measured on a different machine";

        if (rec.LogicalProcessors != now.LogicalProcessors)
            return $"measured on {rec.LogicalProcessors?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} logical processors, current is {now.LogicalProcessors}";

        if (!string.Equals(rec.ModelFingerprint, now.ModelSet, StringComparison.Ordinal))
            return "model fingerprint changed";

        string nowEngine = ResolveEngineKey(rec.VoiceId, now.Engine);
        if (!string.IsNullOrEmpty(rec.Engine)
            && !string.IsNullOrEmpty(nowEngine)
            && !string.Equals(rec.Engine, nowEngine, StringComparison.OrdinalIgnoreCase))
        {
            return $"measured on {rec.Engine}, current is {nowEngine}";
        }

        string? nowPrecision = ResolvePrecisionForVoice(rec.VoiceId, now.Precision);
        if (!string.IsNullOrEmpty(nowPrecision)
            && !string.Equals(rec.Precision, nowPrecision, StringComparison.OrdinalIgnoreCase))
        {
            return $"measured at precision {rec.Precision ?? "unknown"}, current is {nowPrecision}";
        }

        bool checkSteps = string.IsNullOrEmpty(nowEngine)
            || (EngineCapabilities.TryParseEngine(nowEngine, out var parsedEngine)
                && (EngineCapabilities.ForOrNull(parsedEngine)?.SupportsDiffusionSteps ?? false));
        if (checkSteps && rec.TotalStep != now.TotalStep)
            return $"measured at TotalStep {rec.TotalStep?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, current is {now.TotalStep}";

        if (checkBenchmarkFile)
        {
            var benchProfile = BenchmarkStore.SelectFor(benchRoot, now);
            if (benchProfile is null)
                return "missing matching benchmark.json profile";

            var reasons = benchProfile.StalenessAgainst(now);
            if (reasons.Count > 0)
                return reasons[0];
        }

        return null;
    }

    private static bool ResetInterruptedInProgress(
        MeasurementStateDocument doc,
        IReadOnlySet<string>? activeInProgressVoices)
    {
        var activeSet = NormalizeSet(activeInProgressVoices);
        bool changed = false;
        string nowUtc = NowUtc();

        foreach (var (key, rec) in doc.Voices.ToArray())
        {
            if (rec.Status == MeasurementStatus.InProgress
                && (activeSet is null || !activeSet.Contains(key)))
            {
                doc.Voices[key] = ResetToNeedsMeasurement(key, rec, "interrupted_in_progress", nowUtc);
                changed = true;
            }
        }

        return changed;
    }

    private static VoiceMeasurementRecord ResetToNeedsMeasurement(
        string canonical,
        VoiceMeasurementRecord previous,
        string reason,
        string nowUtc) =>
        new(
            VoiceId: canonical,
            Status: MeasurementStatus.NeedsMeasurement,
            Engine: previous.Engine ?? ResolveEngineKey(canonical, null),
            Precision: previous.Precision,
            LastReason: reason,
            UpdatedUtc: nowUtc);

    private static bool ApplyNeedsMeasurement(MeasurementStateDocument doc, string canonical, string? reason)
    {
        doc.Voices.TryGetValue(canonical, out var existing);
        doc.Voices[canonical] = new VoiceMeasurementRecord(
            VoiceId: canonical,
            Status: MeasurementStatus.NeedsMeasurement,
            Engine: existing?.Engine ?? ResolveEngineKey(canonical, null),
            Precision: existing?.Precision,
            LastReason: reason,
            UpdatedUtc: NowUtc());
        return true;
    }

    private static bool ApplyInProgress(
        MeasurementStateDocument doc,
        string canonical,
        string? engine,
        string? precision)
    {
        doc.Voices.TryGetValue(canonical, out var existing);
        string resolvedEngine = ResolveEngineKey(canonical, engine ?? existing?.Engine);
        string? resolvedPrecision = ResolvePrecisionForVoice(canonical, precision ?? existing?.Precision);
        doc.Voices[canonical] = new VoiceMeasurementRecord(
            VoiceId: canonical,
            Status: MeasurementStatus.InProgress,
            Engine: resolvedEngine,
            Precision: resolvedPrecision,
            LastReason: existing?.LastReason,
            UpdatedUtc: NowUtc());
        return true;
    }

    private static bool ApplyMeasured(
        MeasurementStateDocument doc,
        string canonical,
        BenchmarkProfile profile)
    {
        doc.Voices[canonical] = CreateMeasuredRecord(canonical, profile, NowUtc());
        return true;
    }

    private static bool ApplyCancelled(
        MeasurementStateDocument doc,
        string canonical,
        string? engine,
        string? precision)
    {
        doc.Voices.TryGetValue(canonical, out var existing);
        string resolvedEngine = ResolveEngineKey(canonical, engine ?? existing?.Engine);
        string? resolvedPrecision = ResolvePrecisionForVoice(canonical, precision ?? existing?.Precision);
        doc.Voices[canonical] = new VoiceMeasurementRecord(
            VoiceId: canonical,
            Status: MeasurementStatus.Cancelled,
            Engine: resolvedEngine,
            Precision: resolvedPrecision,
            LastReason: "cancelled",
            UpdatedUtc: NowUtc());
        return true;
    }

    private static bool ApplyFailed(
        MeasurementStateDocument doc,
        string canonical,
        string? engine,
        string? precision,
        string? errorMessage)
    {
        doc.Voices.TryGetValue(canonical, out var existing);
        string resolvedEngine = ResolveEngineKey(canonical, engine ?? existing?.Engine);
        string? resolvedPrecision = ResolvePrecisionForVoice(canonical, precision ?? existing?.Precision);
        doc.Voices[canonical] = new VoiceMeasurementRecord(
            VoiceId: canonical,
            Status: MeasurementStatus.Failed,
            Engine: resolvedEngine,
            Precision: resolvedPrecision,
            LastReason: "failed",
            LastError: string.IsNullOrWhiteSpace(errorMessage) ? "benchmark failed" : errorMessage.Trim(),
            UpdatedUtc: NowUtc());
        return true;
    }

    private static VoiceMeasurementRecord CreateMeasuredRecord(
        string canonical,
        BenchmarkProfile profile,
        string nowUtc)
    {
        var machine = profile.Machine;
        string engineKey = ResolveEngineKey(canonical, machine?.Engine);
        string? resolvedPrecision = ResolvePrecisionForVoice(canonical, machine?.Precision);
        var winner = profile.Winner;

        return new VoiceMeasurementRecord(
            VoiceId: canonical,
            Status: MeasurementStatus.Measured,
            MeasuredUtc: profile.MeasuredUtc,
            MachineId: machine?.MachineId,
            Engine: engineKey,
            Precision: resolvedPrecision,
            ModelFingerprint: machine?.ModelSet,
            TotalStep: machine?.TotalStep,
            LogicalProcessors: machine?.LogicalProcessors,
            Provider: profile.Provider,
            Threads: profile.Threads,
            WinnerRtf: winner?.Rtf,
            WinnerWallMs: winner?.MedianWallMs,
            Summary: FormatSummary(profile),
            LastReason: null,
            LastError: null,
            UpdatedUtc: nowUtc);
    }

    internal static string FormatSummary(BenchmarkProfile profile)
    {
        string threads = profile.Threads == CpuBudget.Auto
            ? "auto"
            : profile.Threads.ToString(CultureInfo.InvariantCulture);
        string head = $"{profile.Provider}, {threads} threads";
        if (profile.Winner is { } w && w.MedianWallMs > 0)
            return string.Create(CultureInfo.InvariantCulture, $"{head}, {w.MedianWallMs:F0} ms, {w.Rtf:F2}x RTF");
        return head;
    }

    private static string ResolveEngineKey(string canonicalVoiceId, string? explicitEngine)
    {
        if (!string.IsNullOrWhiteSpace(explicitEngine))
        {
            if (EngineCapabilities.TryGet(explicitEngine, out var desc))
                return desc.Key;
            return explicitEngine.Trim().ToLowerInvariant();
        }

        if (VoiceId.TryParse(canonicalVoiceId, out var parsed) && parsed.Engine != VoiceEngine.Unspecified)
            return EngineCapabilities.KeyFor(parsed.Engine);

        return EngineCapabilities.Supertonic.Key;
    }

    private static string? ResolvePrecisionForVoice(string canonicalVoiceId, string? precision)
    {
        var parsed = VoiceId.TryParse(canonicalVoiceId, out var vid) ? vid : default;
        var engine = parsed.Engine == VoiceEngine.Unspecified ? VoiceEngine.Supertonic : parsed.Engine;
        var desc = EngineCapabilities.ForOrNull(engine);
        if (desc is not null)
            return desc.ResolvePrecision(precision);

        return string.IsNullOrWhiteSpace(precision)
            ? EngineCapabilities.PrecisionFp32
            : precision.Trim().ToLowerInvariant();
    }

    private static HashSet<string>? NormalizeSet(IReadOnlySet<string>? raw)
    {
        if (raw is null || raw.Count == 0) return null;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string v in raw)
        {
            if (!string.IsNullOrWhiteSpace(v))
                set.Add(NormalizeVoiceId(v));
        }
        return set.Count == 0 ? null : set;
    }

    private static MeasurementStateDocument ReadUnlocked(string normalizedPath)
    {
        try
        {
            if (!File.Exists(normalizedPath))
                return new MeasurementStateDocument();

            using var fs = new FileStream(normalizedPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var raw = JsonSerializer.Deserialize(fs, MeasurementStateJsonContext.Default.MeasurementStateDocument);
            if (raw is null)
                return new MeasurementStateDocument();

            var normalized = new Dictionary<string, VoiceMeasurementRecord>(StringComparer.OrdinalIgnoreCase);
            if (raw.Voices is not null)
            {
                foreach (var (key, rec) in raw.Voices)
                {
                    if (rec is null) continue;
                    string candidateId = !string.IsNullOrWhiteSpace(rec.VoiceId) ? rec.VoiceId : key;
                    if (string.IsNullOrWhiteSpace(candidateId)) continue;
                    string canonical = NormalizeVoiceId(candidateId);
                    normalized[canonical] = rec with { VoiceId = canonical };
                }
            }

            return new MeasurementStateDocument
            {
                SchemaVersion = raw.SchemaVersion <= 0 ? 1 : raw.SchemaVersion,
                Voices = normalized,
            };
        }
        catch
        {
            return new MeasurementStateDocument();
        }
    }

    private static void WriteUnlocked(string normalizedPath, MeasurementStateDocument doc)
    {
        var ordered = new Dictionary<string, VoiceMeasurementRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in doc.Voices.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
            ordered[key] = doc.Voices[key];

        var normalizedDoc = new MeasurementStateDocument
        {
            SchemaVersion = doc.SchemaVersion <= 0 ? 1 : doc.SchemaVersion,
            Voices = ordered,
        };

        AtomicFile.Write(
            normalizedPath,
            fs => JsonSerializer.Serialize(fs, normalizedDoc, MeasurementStateJsonContext.Default.MeasurementStateDocument));
    }

    private static string NowUtc() =>
        DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
}
