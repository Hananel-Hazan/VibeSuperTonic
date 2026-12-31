using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using SharedPiperSynthesizer = VibeSuperTonic.Onnx.Shared.Piper.PiperSynthesizer;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Manages background rate-curve calibration (<c>piper-calibration.json</c>) for
/// installed Piper voices, cleanly separated from <see cref="EngineRegistry"/>.
///
/// <para>Ensures one-shot kickoff per voice per process, TOCTOU-safe saving under
/// concurrent <c>VoiceRemove</c>, optional external Phonikud/slot pinning via caller
/// leases, and deterministic cancellation/draining on <see cref="Dispose"/>.</para>
/// </summary>
public sealed class PiperCalibrationManager : IDisposable
{
    private readonly PiperVoiceStore _store;
    private readonly Func<string, ISynthesizer> _buildPiper;
    private readonly Action<string> _log;

    private readonly object _gate = new();
    private readonly BackgroundWorkTracker _backgroundWork = new();
    private readonly HashSet<string> _attempted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _tokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _activeTasks = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal TimeSpan DrainTimeout { get; set; } = BackgroundWorkTracker.DefaultDrainTimeout;

    /// <summary>Deterministic test hook invoked right after <see cref="MaySave"/> and before <c>TrySave</c>.</summary>
    internal Action<string>? BeforeSaveForTest { get; set; }

    /// <summary>Deterministic test hook invoked inside calibration kickoff after path resolution and before mutating state.</summary>
    internal Action<string>? BeforeKickoffForTest { get; set; }

    public PiperCalibrationManager(
        PiperVoiceStore store,
        Func<string, ISynthesizer> buildPiper,
        Action<string> log)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _buildPiper = buildPiper ?? throw new ArgumentNullException(nameof(buildPiper));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public bool StartCalibration(
        string voiceId,
        Action<string>? progress = null,
        Func<bool, IDisposable?>? pinExternal = null)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        if (!StorePath.IsSafeVoiceId(voiceId)) return false;
        if (_store.ModelPath(voiceId) is not { } modelPath) return false;
        if (_store.Calibration(voiceId) is not null) return false;

        string path;
        try
        {
            path = _store.CalibrationPath(voiceId);
            BeforeKickoffForTest?.Invoke(voiceId);
        }
        catch (Exception ex)
        {
            _log($"calibrate: skipping '{voiceId}' ({ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()})");
            return false;
        }

        bool usesExternal = _store.Config(voiceId)?.IsPhonikud == true;

        CancellationTokenSource cts;
        CancellationTokenSource? prev = null;
        IDisposable? initialExtPin = null;
        lock (_gate)
        {
            if (_disposed) return false;
            if (!_attempted.Add(voiceId)) return false;
            _tokens.Remove(voiceId, out prev);
            cts = new CancellationTokenSource();
            _tokens[voiceId] = cts;
            if (usesExternal && pinExternal is not null)
                initialExtPin = pinExternal(true);

            Task? tracked = null;
            tracked = _backgroundWork.Track(() =>
            {
                ISynthesizer? built = null;
                IDisposable? extPin = initialExtPin;
                try
                {
                    cts.Token.ThrowIfCancellationRequested();
                    progress?.Invoke($"calibrating {voiceId} — measuring its rate curve");
                    built = _buildPiper(modelPath);
                    var innerBuilt = built is IExecutionDecisionSource execSrc ? execSrc.InnerSynthesizer : built;
                    var voice = (innerBuilt as SharedPiperSynthesizer)?.Voice ?? _store.Config(voiceId);
                    if (voice is null)
                    {
                        _log($"calibrate: '{voiceId}' has no readable voice config");
                        return;
                    }

                    // Cover hand-built fake synthesizers whose config wasn't readable until _buildPiper ran.
                    if (extPin is null && voice.IsPhonikud && pinExternal is not null)
                        extPin = pinExternal(true);

                    string probeText = PiperCalibrator.ProbeTextFor(voice, voiceId);
                    var curve = PiperCalibrator.Measure(
                        scale => AverageSeconds(built, voiceId, voice, scale, probeText, cts.Token),
                        DateTimeOffset.UtcNow,
                        voice.LengthScale,
                        probeText: probeText,
                        cancellationToken: cts.Token);

                    if (!MaySave(voiceId, modelPath, path, cts))
                    {
                        _log($"calibrate: '{voiceId}' cancelled before save — voice was removed");
                        return;
                    }

                    BeforeSaveForTest?.Invoke(voiceId);

                    if (curve.TrySave(path, out string? error))
                    {
                        if (!MaySave(voiceId, modelPath, path, cts))
                        {
                            try { if (File.Exists(path)) File.Delete(path); } catch { }
                            _log($"calibrate: '{voiceId}' cancelled during save — cleaned up {path}");
                            return;
                        }
                        _log($"calibrate: '{voiceId}' delivers up to {curve.MaxRate:F2}x, " +
                             $"{curve.Points.Count} points, saved to {path}");
                        progress?.Invoke($"calibrated {voiceId} — up to {curve.MaxRate:F2}x");
                    }
                    else
                    {
                        _log($"calibrate: measured '{voiceId}' but could not save it to {path}: {error}");
                        progress?.Invoke($"measured {voiceId} but could not save the curve: {error}");
                    }
                }
                catch (OperationCanceledException)
                {
                    _log($"calibrate: '{voiceId}' cancelled");
                }
                catch (Exception ex)
                {
                    _log($"calibrate: could not measure '{voiceId}': {ex.GetType().Name}: " +
                         $"{ex.Message.Split('\n')[0].Trim()}");
                }
                finally
                {
                    (built as IDisposable)?.Dispose();
                    extPin?.Dispose();
                    ReleaseCalibration(voiceId, cts, tracked);
                }
            });
            _activeTasks[voiceId] = tracked;
        }
        CancelOffGate(prev);
        return true;
    }

    internal void TryStartForSlot(
        string voiceId,
        ISynthesizer residentSynth,
        Func<bool, IDisposable?>? pinSlotAndExternal = null)
    {
        CancellationTokenSource? prevToCancel = null;
        try
        {
            if (string.IsNullOrWhiteSpace(voiceId)) return;
            if (!StorePath.IsSafeVoiceId(voiceId)) return;
            if (_store.Calibration(voiceId) is not null) return;
            if (_store.ModelPath(voiceId) is not { } modelPath) return;

            var innerSynth = residentSynth is IExecutionDecisionSource execSrc ? execSrc.InnerSynthesizer : residentSynth;
            var voice = (innerSynth as SharedPiperSynthesizer)?.Voice ?? _store.Config(voiceId);
            if (voice is null) return;

            string path = _store.CalibrationPath(voiceId);
            BeforeKickoffForTest?.Invoke(voiceId);

            bool usesExternal = voice.IsPhonikud;
            IDisposable? slotPin = null;
            CancellationTokenSource? cts = null;
            lock (_gate)
            {
                if (_disposed) return;
                if (!_attempted.Add(voiceId)) return;
                _tokens.Remove(voiceId, out prevToCancel);
                cts = new CancellationTokenSource();
                _tokens[voiceId] = cts;
                slotPin = pinSlotAndExternal?.Invoke(usesExternal);

                Task? tracked = null;
                tracked = _backgroundWork.Track(() =>
                {
                    try
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        _log($"calibrate: measuring '{voiceId}' — until it finishes, a requested rate " +
                             "is served by the uncalibrated reciprocal and can be up to 20% out");

                        string probeText = PiperCalibrator.ProbeTextFor(voice, voiceId);
                        var curve = PiperCalibrator.Measure(
                            scale => AverageSeconds(residentSynth, voiceId, voice, scale, probeText, cts.Token),
                            DateTimeOffset.UtcNow,
                            voice.LengthScale,
                            probeText: probeText,
                            cancellationToken: cts.Token);

                        if (!MaySave(voiceId, modelPath, path, cts))
                        {
                            _log($"calibrate: '{voiceId}' cancelled before save — voice was removed");
                            return;
                        }

                        BeforeSaveForTest?.Invoke(voiceId);

                        if (curve.TrySave(path, out string? error))
                        {
                            if (!MaySave(voiceId, modelPath, path, cts))
                            {
                                try { if (File.Exists(path)) File.Delete(path); } catch { }
                                _log($"calibrate: '{voiceId}' cancelled during save — cleaned up {path}");
                                return;
                            }
                            _log($"calibrate: '{voiceId}' delivers up to {curve.MaxRate:F2}x, " +
                                 $"{curve.Points.Count} points, saved to {path}");
                        }
                        else
                        {
                            _log($"calibrate: measured '{voiceId}' but could not save it to {path}: {error}. " +
                                 "It will be measured again on the next daemon start.");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        _log($"calibrate: '{voiceId}' cancelled");
                    }
                    catch (ObjectDisposedException)
                    {
                        _log($"calibrate: '{voiceId}' abandoned — the voice is no longer loaded");
                    }
                    catch (Exception ex)
                    {
                        _log($"calibrate: could not measure '{voiceId}': {ex.GetType().Name}: " +
                             $"{ex.Message.Split('\n')[0].Trim()}");
                    }
                    finally
                    {
                        slotPin?.Dispose();
                        ReleaseCalibration(voiceId, cts, tracked);
                    }
                });
                _activeTasks[voiceId] = tracked;
            }
        }
        catch (Exception ex)
        {
            _log($"calibrate: skipping '{voiceId}' ({ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()})");
        }
        finally
        {
            CancelOffGate(prevToCancel);
        }
    }

    public bool HasActiveCalibration(string? voiceId = null)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (!string.IsNullOrWhiteSpace(voiceId))
                return _activeTasks.ContainsKey(voiceId.Trim());
            return _activeTasks.Count > 0;
        }
    }

    public async Task WaitForActiveAsync(string? voiceId = null, CancellationToken cancellationToken = default)
    {
        string? target = string.IsNullOrWhiteSpace(voiceId) ? null : voiceId.Trim();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task[] pending;
            lock (_gate)
            {
                if (_disposed) return;
                if (target is not null)
                {
                    if (!_activeTasks.TryGetValue(target, out var task))
                        return;
                    pending = [task];
                }
                else
                {
                    if (_activeTasks.Count == 0)
                        return;
                    pending = _activeTasks.Values.ToArray();
                }
            }

            try
            {
                await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Calibration tasks catch and log their own exceptions; loop re-checks active state.
            }
        }
    }

    public void ForgetCalibration(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _attempted.Remove(voiceId);
            _tokens.Remove(voiceId, out cts);
            _activeTasks.Remove(voiceId);
        }
        CancelOffGate(cts);
    }

    private bool MaySave(string voiceId, string modelPath, string calibrationPath, CancellationTokenSource cts)
    {
        string? dir = Path.GetDirectoryName(calibrationPath);
        if (cts.IsCancellationRequested || !File.Exists(modelPath)
            || (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)))
            return false;
        lock (_gate)
        {
            return !_disposed
                   && _tokens.TryGetValue(voiceId, out var active)
                   && ReferenceEquals(active, cts)
                   && File.Exists(modelPath)
                   && (string.IsNullOrEmpty(dir) || Directory.Exists(dir));
        }
    }

    private void ReleaseCalibration(string voiceId, CancellationTokenSource cts, Task? tracked)
    {
        lock (_gate)
        {
            if (_tokens.TryGetValue(voiceId, out var active) && ReferenceEquals(active, cts))
                _tokens.Remove(voiceId);
            if (tracked is not null
                && _activeTasks.TryGetValue(voiceId, out var activeTask)
                && ReferenceEquals(activeTask, tracked))
            {
                _activeTasks.Remove(voiceId);
            }
        }
        try { cts.Dispose(); } catch { }
    }

    private static void CancelOffGate(CancellationTokenSource? cts)
    {
        if (cts is not null)
            try { cts.Cancel(); } catch { }
    }

    private static double AverageSeconds(
        ISynthesizer piper, string voiceId, PiperVoiceConfig voice, float lengthScale,
        string probeText, CancellationToken cancellationToken)
    {
        double total = 0;
        for (int i = 0; i < PiperCalibrator.Repeats; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var options = new PiperOptions(voiceId,
                LengthScale: lengthScale,
                NoiseScale: voice.NoiseScale,
                NoiseW: voice.NoiseW,
                SilenceSeconds: 0f);
            total += piper.Synthesize(probeText, options, cancellationToken).Length / (double)piper.SampleRate;
        }
        return total / PiperCalibrator.Repeats;
    }

    public void Dispose()
    {
        CancellationTokenSource[] active;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            active = _tokens.Values.ToArray();
            _tokens.Clear();
            _activeTasks.Clear();
        }

        foreach (var cts in active)
            CancelOffGate(cts);

        _backgroundWork.Drain(DrainTimeout);
    }
}
