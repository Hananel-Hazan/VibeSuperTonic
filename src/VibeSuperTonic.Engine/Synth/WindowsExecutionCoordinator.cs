using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Engine.Settings;

namespace VibeSuperTonic.Engine.Synth;

/// <summary>
/// Unified Windows ONNX Runtime execution policy, DirectML device-loss recovery,
/// hang watchdog, deferred native disposal, and process telemetry coordinator shared
/// across all five engines managed by <see cref="WindowsEngineManager"/>.
/// </summary>
internal static class WindowsExecutionCoordinator
{
    internal const int SynthCallWatchdogMs = 30_000;
    internal const int CpuReloadBudgetMs = 20_000;
    private const int MaxPendingDisposes = 4;
    private const int LossLatchThreshold = 2;
    private const int LossLatchWindowMs = 60_000;

    private static readonly object _lossLogGate = new();
    private static readonly List<long> _lossTimestampsMs = new();
    private static int _deviceLossCount;

    private static int _pendingDisposeCount;
    private static readonly ConcurrentDictionary<int, long> _disposeStartTicksMs = new();
    private static int _disposeTaskSeq;

    private static volatile string _effectiveProvider = "";
    private static int _effectiveIntraOpThreads = -1;
    private static int _effectiveInterOpThreads;
    private static volatile string _effectiveEngine = "";
    private static volatile string _effectivePrecision = "";
    private static volatile bool _profileApplied;
    private static volatile bool _gpuSkippedForBattery;
    private static volatile string? _lastDeviceEvent;

    public static int DeviceLossCount => Volatile.Read(ref _deviceLossCount);
    public static bool DmlLatchedOff => SupertonicAdapter._useDmlLatchedOff;

    public static string EffectiveProvider => _effectiveProvider;
    public static int EffectiveIntraOpThreads => Volatile.Read(ref _effectiveIntraOpThreads);
    public static int EffectiveInterOpThreads => Volatile.Read(ref _effectiveInterOpThreads);
    public static string EffectiveEngine => _effectiveEngine;
    public static string EffectivePrecision => _effectivePrecision;
    public static bool ProfileApplied => _profileApplied;
    public static bool GpuSkippedForBattery => _gpuSkippedForBattery;

    public static string LastDeviceEvent
    {
        get
        {
            if (Volatile.Read(ref _pendingDisposeCount) > 0)
            {
                long now = Environment.TickCount64;
                foreach (var kv in _disposeStartTicksMs)
                {
                    if (now - kv.Value > 30_000)
                    {
                        return (_lastDeviceEvent ?? "")
                            + $" [warn: native dispose has been pending {(now - kv.Value) / 1000}s — DML driver may be stuck in cleanup]";
                    }
                }
            }
            return _lastDeviceEvent ?? "";
        }
    }

    public static void RequestReset()
    {
        Interlocked.Exchange(ref SupertonicAdapter._resetRequestedFlag, 1);
        SupertonicAdapter._useDmlLatchedOff = false;
        lock (_lossLogGate) _lossTimestampsMs.Clear();
        _lastDeviceEvent = "Reset requested — DirectML re-enabled. Next Speak will retry GPU.";
        WindowsEngineManager.NotifyResetRequested();
    }

    public static void RequestSessionRebuild()
    {
        Interlocked.Exchange(ref SupertonicAdapter._resetRequestedFlag, 1);
        _lastDeviceEvent = "Session rebuild requested after a synth hang; DirectML latch unchanged.";
        WindowsEngineManager.NotifyResetRequested();
    }

    public static bool ConsumeResetRequested() =>
        Interlocked.Exchange(ref SupertonicAdapter._resetRequestedFlag, 0) == 1;

    public static void UpdateActiveTelemetry(
        string engine,
        string precision,
        string provider,
        int intraOpThreads,
        int interOpThreads,
        bool profileApplied,
        bool gpuSkippedForBattery)
    {
        _effectiveEngine = engine;
        _effectivePrecision = precision;
        _effectiveProvider = provider;
        Volatile.Write(ref _effectiveIntraOpThreads, intraOpThreads);
        Volatile.Write(ref _effectiveInterOpThreads, interOpThreads);
        _profileApplied = profileApplied;
        _gpuSkippedForBattery = gpuSkippedForBattery;
    }

    public static void ClearActiveTelemetry()
    {
        _effectiveEngine = "";
        _effectivePrecision = "";
        _effectiveProvider = "";
        Volatile.Write(ref _effectiveIntraOpThreads, -1);
        Volatile.Write(ref _effectiveInterOpThreads, 0);
        _profileApplied = false;
        _gpuSkippedForBattery = false;
    }

    internal readonly record struct ResolvedExecution(
        bool UseDml,
        string Provider,
        int IntraOpThreads,
        int InterOpThreads,
        int DeviceId,
        bool ProfileApplied,
        bool GpuSkippedForBattery);

    public static ResolvedExecution ResolveExecution(
        EngineDescriptor descriptor,
        string modelsRoot,
        string voiceId,
        string precision,
        bool forceCpu,
        EngineSettings resolved)
    {
        bool noProfile = BenchSwitches.IsAuthorised(
            Environment.GetEnvironmentVariable(BenchSwitches.NoProfileVariable),
            Environment.ProcessId);

        int requestedThreads = Math.Max(0, resolved.OnnxThreads);
        int interOp = Math.Max(1, resolved.OnnxInterOpThreads);
        int deviceId = Math.Max(0, resolved.DirectMLDeviceId);
        bool threadsSetByHand = requestedThreads > 0;

        BenchmarkProfile? applied = null;
        BenchmarkMachine? machineNow = null;
        if (!noProfile && !threadsSetByHand)
        {
            var resolvedBench = BenchmarkProfileCache.ResolveFor(
                descriptor, modelsRoot, voiceId, resolved.TotalStep, precision);
            applied = resolvedBench.Profile;
            machineNow = resolvedBench.MachineNow;
        }

        string preference = !resolved.UseDirectML
            ? ProviderPreference.Cpu
            : (applied is not null && !noProfile && !threadsSetByHand)
                ? ProviderPreference.Auto
                : ProviderPreference.Gpu;

        string? fallbackReason = SupertonicAdapter._useDmlLatchedOff
            ? "DirectML latched off after repeated device losses"
            : (forceCpu ? "CPU recovery retry" : null);

        string powerState = noProfile ? PowerStates.Unknown : PowerSource.Read();
        int maxCpuPercent = descriptor.UsesCpuPercentBaseline ? 100 : CpuBudget.DefaultMaxCpuPercent;

        var decision = EngineExecutionPolicy.DecideForEngine(
            descriptor: descriptor,
            precision: precision,
            engineProfile: applied,
            engineMachineNow: machineNow,
            maxCpuPercent: maxCpuPercent,
            processorCount: Environment.ProcessorCount,
            preference: preference,
            gpuUnavailable: null,
            powerState: powerState,
            gpuOnBattery: resolved.GpuOnBattery,
            gpuProvider: ExecutionProviders.DirectMl,
            engineGpuFallbackReason: fallbackReason,
            threadsSetByHand: threadsSetByHand,
            explicitThreads: requestedThreads);

        string provider = string.Equals(decision.Provider, ExecutionProviders.DirectMl, StringComparison.OrdinalIgnoreCase)
            ? ExecutionProviders.DirectMl
            : ExecutionProviders.Cpu;

        return new ResolvedExecution(
            UseDml: string.Equals(provider, ExecutionProviders.DirectMl, StringComparison.OrdinalIgnoreCase),
            Provider: provider,
            IntraOpThreads: decision.Threads,
            InterOpThreads: interOp,
            DeviceId: deviceId,
            ProfileApplied: decision.FromProfile,
            GpuSkippedForBattery: decision.SkippedForBattery);
    }

    public static void RecordDeviceLoss(Exception ex)
    {
        bool latchNow = RecordLossAndShouldLatch();
        bool wasAlreadyLatched = SupertonicAdapter._useDmlLatchedOff;
        if (latchNow) SupertonicAdapter._useDmlLatchedOff = true;

        string shortMsg = ex.Message ?? "";
        if (shortMsg.Length > 160) shortMsg = shortMsg.Substring(0, 157) + "…";
        _lastDeviceEvent = latchNow
            ? (wasAlreadyLatched
                ? $"DirectML device-loss while latched off (#{_deviceLossCount}). Retrying on CPU. [{shortMsg}]"
                : $"DirectML device-loss (×{_deviceLossCount} in {LossLatchWindowMs / 1000}s). GPU disabled for this process — falling back to CPU. Click \"Reset selected\" to re-enable GPU. [{shortMsg}]")
            : $"DirectML device-loss caught (#{_deviceLossCount}). Rebuilding on CPU for this retry — next utterance may retry GPU. [{shortMsg}]";
    }

    private static bool RecordLossAndShouldLatch()
    {
        Interlocked.Increment(ref _deviceLossCount);
        long now = Environment.TickCount64;
        lock (_lossLogGate)
        {
            _lossTimestampsMs.Add(now);
            _lossTimestampsMs.RemoveAll(t => now - t > LossLatchWindowMs);
            return _lossTimestampsMs.Count >= LossLatchThreshold;
        }
    }

    public static void DeferDispose(
        IDisposable? primary,
        IDisposable? secondary = null,
        Task? waitBeforeDispose = null,
        bool synchronous = false)
    {
        if (primary is null && secondary is null) return;

        if (Volatile.Read(ref _pendingDisposeCount) > MaxPendingDisposes)
        {
            _lastDeviceEvent = (_lastDeviceEvent ?? "")
                + " [warn: skipping native dispose — too many already pending]";
            return;
        }

        int id = Interlocked.Increment(ref _disposeTaskSeq);
        Interlocked.Increment(ref _pendingDisposeCount);
        _disposeStartTicksMs[id] = Environment.TickCount64;

        void PerformDispose()
        {
            try { secondary?.Dispose(); } catch { }
            try { primary?.Dispose(); } catch { }
            finally
            {
                _disposeStartTicksMs.TryRemove(id, out _);
                Interlocked.Decrement(ref _pendingDisposeCount);
            }
        }

        if (synchronous && (waitBeforeDispose is null || waitBeforeDispose.IsCompleted))
        {
            PerformDispose();
            return;
        }

        if (waitBeforeDispose is not null && !waitBeforeDispose.IsCompleted)
            _ = waitBeforeDispose.ContinueWith(_ => PerformDispose(), TaskScheduler.Default);
        else
            Task.Run(PerformDispose);
    }

    public static TResult ExecuteWithRecovery<TSlot, TResult>(
        CancellationToken ct,
        Action onResetRequested,
        Func<bool, TSlot> acquireSlot,
        Action<TSlot> releaseSlot,
        Action<TSlot> retireSlot,
        Func<TSlot, string> getSlotProvider,
        Func<TSlot, CancellationToken, TResult> invoke) where TSlot : class
    {
        if (ConsumeResetRequested())
            onResetRequested();

        Exception? firstLoss = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            bool forceCpu = attempt > 0;
            TSlot slot;
            try
            {
                slot = acquireSlot(forceCpu);
            }
            catch (Exception ex) when (IsNativeLoadError(ex))
            {
                throw new InvalidOperationException(FormatNativeLoadDiagnostic(), ex);
            }

            bool isGpu = string.Equals(getSlotProvider(slot), ExecutionProviders.DirectMl, StringComparison.OrdinalIgnoreCase);
            bool slotReleased = false;
            CancellationTokenSource? watchdogCts = null;
            bool watchdogDeferred = false;
            try
            {
                if (Interlocked.Exchange(ref SupertonicAdapter._testInjectDeviceLossOnNextCall, 0) > 0)
                {
                    throw new InvalidOperationException(
                        "[ErrorCode:Fail] VIBESUPERTONIC_TEST_DEVICE_LOSS — synthetic device removed (887A0005) for harness coverage");
                }

                bool injectHang = Interlocked.Exchange(ref SupertonicAdapter._testInjectHangOnNextCall, 0) > 0;

                watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var callToken = watchdogCts.Token;
                var slotLocal = slot;
                var ctsLocal = watchdogCts;

                Task<TResult> callTask = Task.Run(() =>
                {
                    if (injectHang)
                        SupertonicAdapter._testHangRelease.Wait(TimeSpan.FromMinutes(5), callToken);
                    return invoke(slotLocal, callToken);
                }, callToken);

                if (!callTask.Wait(SynthCallWatchdogMs))
                {
                    try { watchdogCts.Cancel(); } catch { }
                    retireSlot(slot);
                    slotReleased = true;
                    watchdogDeferred = true;
                    _ = callTask.ContinueWith(_ =>
                    {
                        try { ctsLocal.Dispose(); } catch { }
                        releaseSlot(slotLocal);
                    }, TaskScheduler.Default);

                    if ((isGpu || injectHang) && attempt == 0)
                    {
                        var synthetic = new InvalidOperationException(
                            $"[ErrorCode:Fail] VIBESUPERTONIC_TEST_DEVICE_LOSS — synth watchdog timeout after {SynthCallWatchdogMs} ms (treating as device-loss for recovery)");
                        firstLoss ??= synthetic;
                        RecordDeviceLoss(synthetic);
                        continue;
                    }

                    throw new TimeoutException($"Synthesis watchdog timeout after {SynthCallWatchdogMs} ms.");
                }

                return callTask.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ct.IsCancellationRequested && IsOrWrapsTermination(ex))
            {
                throw new OperationCanceledException("Synthesis cancelled.", ex, ct);
            }
            catch (Exception ex) when (IsDeviceLossException(ex)
                                       || (isGpu && attempt == 0 && IsOrWrapsOnnxRuntimeException(ex)))
            {
                firstLoss ??= ex;
                RecordDeviceLoss(ex);
                retireSlot(slot);
                if (attempt == 0) continue;
                throw new InvalidOperationException(
                    "DirectML device-loss recovery failed after one CPU retry.", firstLoss);
            }
            catch (AggregateException agg) when (agg.InnerExceptions.Count == 1)
            {
                ExceptionDispatchInfo.Capture(agg.InnerExceptions[0]).Throw();
                throw;
            }
            finally
            {
                if (!watchdogDeferred && watchdogCts is not null)
                {
                    try { watchdogCts.Dispose(); } catch { }
                }
                if (!slotReleased)
                    releaseSlot(slot);
            }
        }

        throw new InvalidOperationException(
            "DirectML device-loss recovery failed after one CPU retry.", firstLoss);
    }

    public static bool IsDeviceLossException(Exception ex) => IsDeviceLossInternal(ex, depth: 0);

    private static bool IsDeviceLossInternal(Exception? ex, int depth)
    {
        if (ex is null || depth > 16) return false;
        string msg = ex.Message ?? "";
        if (msg.Contains("887A0005", StringComparison.Ordinal)) return true;
        if (msg.Contains("887A0020", StringComparison.Ordinal)) return true;
        if (msg.Contains("device has been suspended", StringComparison.OrdinalIgnoreCase)) return true;
        if (msg.Contains("device removed", StringComparison.OrdinalIgnoreCase)) return true;
        if (msg.Contains("GetDeviceRemovedReason", StringComparison.Ordinal)) return true;
        if (msg.Contains("DXGI_ERROR", StringComparison.OrdinalIgnoreCase)) return true;
        if (msg.Contains("VIBESUPERTONIC_TEST_DEVICE_LOSS", StringComparison.Ordinal)) return true;

        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.InnerExceptions)
                if (IsDeviceLossInternal(inner, depth + 1)) return true;
        }
        return IsDeviceLossInternal(ex.InnerException, depth + 1);
    }

    public static bool IsOrWrapsTermination(Exception? ex, int depth = 0)
    {
        if (ex is null || depth > 16) return false;
        if (ex is OnnxRuntimeException or OperationCanceledException) return true;
        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.InnerExceptions)
                if (IsOrWrapsTermination(inner, depth + 1)) return true;
        }
        return IsOrWrapsTermination(ex.InnerException, depth + 1);
    }

    public static bool IsOrWrapsOnnxRuntimeException(Exception? ex, int depth = 0)
    {
        if (ex is null || depth > 16) return false;
        if (ex is OnnxRuntimeException) return true;
        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.InnerExceptions)
                if (IsOrWrapsOnnxRuntimeException(inner, depth + 1)) return true;
        }
        return IsOrWrapsOnnxRuntimeException(ex.InnerException, depth + 1);
    }

    public static bool IsNativeLoadError(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is DllNotFoundException or BadImageFormatException) return true;
        return false;
    }

    public static string FormatNativeLoadDiagnostic()
    {
        string bitness = RuntimeInformation.ProcessArchitecture == Architecture.X86 || IntPtr.Size == 4 ? "x86" : "x64";
        string redist = bitness == "x86" ? "Microsoft.VCRedist.2015+.x86" : "Microsoft.VCRedist.2015+.x64";
        return
            $"ONNX Runtime's native library could not be loaded in this {bitness} host. " +
            "The file itself ships with the engine, so the missing piece is one of its " +
            $"dependencies — almost always the {bitness} Visual C++ runtime, which ONNX " +
            "Runtime links against and which Windows does not name in its error. " +
            $"Fix: winget install {redist}   " +
            "(The Control Panel's Status tab checks this and can install it for you.)";
    }
}
