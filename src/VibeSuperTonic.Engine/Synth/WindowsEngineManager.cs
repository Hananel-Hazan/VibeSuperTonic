using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Engine.Settings;
using VibeSuperTonic.Onnx.Shared;

namespace VibeSuperTonic.Engine.Synth;

/// <summary>
/// Unified multi-engine host for the Windows SAPI 5 COM server.
///
/// <para>Hosts all 5 pure-MIT/Apache-2.0/OpenRAIL-M engines uniformly behind
/// <see cref="IWindowsEngineProvider"/>, <see cref="WindowsExecutionCoordinator"/>,
/// and <see cref="StampCachedVoiceStore"/>:</para>
/// <list type="bullet">
///   <item><b>Supertonic 3</b> (44.1 kHz, via <c>Onnx.Shared.Supertonic.SupertonicSynthesizer</c>)</item>
///   <item><b>Phonikud + Piper-VITS</b> (22.05 kHz Hebrew, pure C#, zero <c>espeak-ng</c>)</item>
///   <item><b>Kokoro 82M</b> (24 kHz, timestamped <see cref="WordTiming"/>s, pure-C# Misaki EN + CJK dicts)</item>
///   <item><b>Phonon 31M</b> (24 kHz streaming ~640 ms blocks, zero external G2P)</item>
///   <item><b>BlueTTS V3</b> (44.1 kHz multilingual EN/HE/ES/IT/DE/RU + inline HE/EN via <c>polyg2p.dll</c> + lazy <c>RenikudPlus</c>)</item>
/// </list>
/// </summary>
internal static class WindowsEngineManager
{
    public const int DefaultMaxResidentModelMb64 = 2560;
    public const int DefaultMaxResidentModelMb32 = 750;
    public const int DefaultIdleUnloadSeconds = 300;
    private const int DefaultMaxOptCacheMb = 1536;

    private sealed class EngineSlot
    {
        public required string SlotKey { get; init; }
        public required VoiceEngine Engine { get; init; }
        public required string Precision { get; init; }
        public required string RequestedProvider { get; init; }
        public required string Provider { get; init; }
        public required int IntraOpThreads { get; init; }
        public required int InterOpThreads { get; init; }
        public required int DeviceId { get; init; }
        public required bool ProfileApplied { get; init; }
        public required bool GpuSkippedForBattery { get; init; }
        public required int EstimatedRamMb { get; init; }
        public required ISynthesizer Synth { get; init; }
        public List<AuxLease>? AuxLeases { get; init; }
        public long LastUsedTicks;
        public int InFlight;
        public bool Retired;
        public bool Disposed;
    }

    private static readonly object _slotsLock = new();
    private static readonly Dictionary<string, EngineSlot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _loadGates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim _x86LoadGate = new(1, 1);
    private static readonly List<EngineSlot> _retiredInFlight = [];
    private static bool _x86DrainInProgress;
    private static int _resetGeneration;
    private static long _lastIdleSweepTicks;

    private static readonly IReadOnlyDictionary<VoiceEngine, IWindowsEngineProvider> _providers =
        WindowsEngineProviders.CreateRegistry();
    private static readonly WindowsEngineAuxPool _auxPool = new(_slotsLock, RetireEngineSlotsLocked);
    private static readonly ConcurrentDictionary<(string ModelsRoot, VoiceEngine Engine), StampCachedVoiceStore> _voiceStores = new();

    private static IWindowsEngineProvider ProviderFor(VoiceEngine engine) =>
        _providers.TryGetValue(engine, out var provider)
            ? provider
            : _providers[VoiceEngine.Supertonic];

    private static StampCachedVoiceStore VoiceStoreFor(string modelsRoot, VoiceEngine engine) =>
        _voiceStores.GetOrAdd(
            (modelsRoot, engine),
            static k => new StampCachedVoiceStore(k.ModelsRoot, EngineCapabilities.For(k.Engine)));

    internal static void NotifyResetRequested()
    {
        Interlocked.Increment(ref _resetGeneration);
        EvictAllSlots();
    }

    internal static void RequestReset() => WindowsExecutionCoordinator.RequestReset();
    internal static void RequestSessionRebuild() => WindowsExecutionCoordinator.RequestSessionRebuild();

    internal static string GetBaseDirOrThrow()
    {
        var baseDir = DataPaths.RegisteredBaseDir() ?? DataPaths.BaseDir;
        if (string.IsNullOrEmpty(baseDir) || !Directory.Exists(baseDir))
            throw new InvalidOperationException(
                "VibeSuperTonic BaseDir not configured or missing (neither HKCU nor HKLM records an existing folder).");
        return baseDir;
    }

    internal static string ModelsRootFor(string baseDir) => Path.Combine(baseDir, "models");

    internal static string EngineArchDirFor(string baseDir) =>
        Path.Combine(baseDir, "engine", Environment.Is64BitProcess ? "x64" : "x86");

    internal static VoiceEngine ResolveVoiceEngine(string? voiceId, string? baseDir = null)
    {
        if (!VoiceId.TryParse(voiceId, out var parsed))
            return VoiceEngine.Supertonic;

        if (parsed.Engine != VoiceEngine.Unspecified)
            return parsed.Engine;

        string? root = baseDir ?? DataPaths.RegisteredBaseDir() ?? DataPaths.BaseDir;
        if (!string.IsNullOrWhiteSpace(root))
        {
            string modelsRoot = ModelsRootFor(root);
            var piperProvider = ProviderFor(VoiceEngine.Piper);
            if (piperProvider.IsVoiceInstalled(VoiceStoreFor(modelsRoot, VoiceEngine.Piper), modelsRoot, parsed))
                return VoiceEngine.Piper;
        }
        return VoiceEngine.Supertonic;
    }

    internal static bool IsVoiceInstalled(string? voiceId, string? baseDir = null)
    {
        if (!VoiceId.TryParse(voiceId, out var parsed)) return false;
        string? root = baseDir ?? DataPaths.RegisteredBaseDir() ?? DataPaths.BaseDir;
        if (string.IsNullOrWhiteSpace(root)) return false;

        string modelsRoot = ModelsRootFor(root);
        var engine = ResolveVoiceEngine(voiceId, root);
        var provider = ProviderFor(engine);
        return provider.IsVoiceInstalled(VoiceStoreFor(modelsRoot, engine), modelsRoot, parsed);
    }

    internal static int SampleRateHintFor(string? voiceId)
    {
        if (!VoiceId.TryParse(voiceId, out var parsed))
            return EngineCapabilities.Supertonic.DefaultSampleRate;

        string? root = DataPaths.RegisteredBaseDir() ?? DataPaths.BaseDir;
        var engine = ResolveVoiceEngine(voiceId, root);
        var provider = ProviderFor(engine);
        if (string.IsNullOrWhiteSpace(root))
            return provider.Descriptor.DefaultSampleRate;

        return provider.SampleRateHintFor(VoiceStoreFor(ModelsRootFor(root), engine), parsed);
    }

    internal static bool IsStreamingVoice(string? voiceId) =>
        EngineCapabilities.ForOrNull(ResolveVoiceEngine(voiceId))?.SupportsStreaming ?? false;

    internal static Task PreloadVoiceAsync(string voiceId) => Task.Run(() =>
    {
        try
        {
            string baseDir = GetBaseDirOrThrow();
            var parsed = VoiceId.Parse(voiceId);
            var engine = ResolveVoiceEngine(voiceId, baseDir);
            var provider = ProviderFor(engine);
            var globalSettings = EngineSettingsCache.Resolve();
            var resolved = globalSettings.ResolveFor(voiceId);

            var slot = AcquireSlot(provider, parsed, baseDir, resolved, forceCpu: false);
            try
            {
                slot.Synth.PreloadAsync().GetAwaiter().GetResult();
                provider.PostPreload(slot.Synth, parsed);
            }
            finally
            {
                ReleaseSlot(slot);
            }
        }
        catch { /* non-fatal — first Speak will surface any real error */ }
    });

    internal static SynthesisResult SynthesizeDetailed(
        string voiceId,
        string text,
        string lang,
        float synthSpeed,
        EngineSettings resolved,
        bool allowInlineCodeSwitch,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string baseDir = GetBaseDirOrThrow();
        var parsed = VoiceId.Parse(voiceId);
        var engine = ResolveVoiceEngine(voiceId, baseDir);
        var provider = ProviderFor(engine);

        return WindowsExecutionCoordinator.ExecuteWithRecovery(
            ct: ct,
            onResetRequested: EvictAllSlots,
            acquireSlot: forceCpu => AcquireSlot(provider, parsed, baseDir, resolved, forceCpu),
            releaseSlot: ReleaseSlot,
            retireSlot: RetireSlot,
            getSlotProvider: static slot => slot.Provider,
            invoke: (slot, callCt) =>
            {
                var options = provider.BuildOptions(
                    parsed, lang, synthSpeed, resolved, allowInlineCodeSwitch, slot.Synth);
                return slot.Synth.SynthesizeDetailed(text, options, callCt);
            });
    }

    internal static async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
        string voiceId,
        string text,
        EngineSettings resolved,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (WindowsExecutionCoordinator.ConsumeResetRequested())
            EvictAllSlots();

        string baseDir = GetBaseDirOrThrow();
        var parsed = VoiceId.Parse(voiceId);
        var engine = ResolveVoiceEngine(voiceId, baseDir);
        var provider = ProviderFor(engine);

        Exception? firstLoss = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            bool forceCpu = attempt > 0;
            EngineSlot slot;
            try
            {
                slot = AcquireSlot(provider, parsed, baseDir, resolved, forceCpu);
            }
            catch (Exception ex) when (WindowsExecutionCoordinator.IsNativeLoadError(ex))
            {
                throw new InvalidOperationException(WindowsExecutionCoordinator.FormatNativeLoadDiagnostic(), ex);
            }

            bool isGpu = string.Equals(slot.Provider, ExecutionProviders.DirectMl, StringComparison.OrdinalIgnoreCase);
            bool yieldedAny = false;
            bool retryOnCpu = false;
            bool slotReleased = false;
            CancellationTokenSource? watchdogCts = null;
            IAsyncEnumerator<StreamingAudioBlock>? enumerator = null;
            bool enumeratorDeferred = false;
            bool injectHang = false;
            try
            {
                if (Interlocked.Exchange(ref SupertonicAdapter._testInjectDeviceLossOnNextCall, 0) > 0)
                {
                    var syntheticLoss = new InvalidOperationException(
                        "[ErrorCode:Fail] VIBESUPERTONIC_TEST_DEVICE_LOSS — synthetic device removed (887A0005) for harness coverage");
                    firstLoss ??= syntheticLoss;
                    WindowsExecutionCoordinator.RecordDeviceLoss(syntheticLoss);
                    RetireSlot(slot);
                    if (attempt == 0)
                    {
                        retryOnCpu = true;
                        continue;
                    }
                    throw new InvalidOperationException(
                        "DirectML device-loss recovery failed for streaming synthesis after one CPU retry.", firstLoss);
                }

                injectHang = Interlocked.Exchange(ref SupertonicAdapter._testInjectHangOnNextCall, 0) > 0;

                if (slot.Synth is not IStreamingSynthesizer streaming)
                {
                    var fallbackOpts = provider.BuildOptions(parsed, "en", 1.0f, resolved, false, slot.Synth);
                    var fallback = slot.Synth.SynthesizeDetailed(text, fallbackOpts, ct);
                    yield return new StreamingAudioBlock(fallback.Pcm, fallback.SampleRate, IsFinal: true, fallback.WordTimings);
                    yield break;
                }

                var options = provider.BuildOptions(parsed, "en", 1.0f, resolved, false, slot.Synth);
                watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                enumerator = streaming.SynthesizeStreamAsync(text, options, watchdogCts.Token)
                    .GetAsyncEnumerator(watchdogCts.Token);

                while (true)
                {
                    Task<bool> moveTask = injectHang
                        ? Task.Run(async () =>
                        {
                            SupertonicAdapter._testHangRelease.Wait(TimeSpan.FromMinutes(5), watchdogCts.Token);
                            return await enumerator.MoveNextAsync().ConfigureAwait(false);
                        }, watchdogCts.Token)
                        : enumerator.MoveNextAsync().AsTask();

                    Task winner;
                    using (var stepDelayCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        Task delayTask = Task.Delay(WindowsExecutionCoordinator.SynthCallWatchdogMs, stepDelayCts.Token);
                        winner = await Task.WhenAny(moveTask, delayTask).ConfigureAwait(false);
                        try { stepDelayCts.Cancel(); } catch { }
                    }

                    if (!ReferenceEquals(winner, moveTask))
                    {
                        try { watchdogCts.Cancel(); } catch { }
                        if (ct.IsCancellationRequested)
                        {
                            DeferStreamingCleanup(moveTask, enumerator, watchdogCts, slot);
                            enumeratorDeferred = true;
                            slotReleased = true;
                            throw new OperationCanceledException("Synthesis cancelled.", ct);
                        }

                        RetireSlot(slot);
                        DeferStreamingCleanup(moveTask, enumerator, watchdogCts, slot);
                        enumeratorDeferred = true;
                        slotReleased = true;

                        if ((isGpu || injectHang) && !yieldedAny && attempt == 0)
                        {
                            var synthetic = new InvalidOperationException(
                                $"[ErrorCode:Fail] VIBESUPERTONIC_TEST_DEVICE_LOSS — streaming watchdog timeout after {WindowsExecutionCoordinator.SynthCallWatchdogMs} ms");
                            firstLoss ??= synthetic;
                            WindowsExecutionCoordinator.RecordDeviceLoss(synthetic);
                            retryOnCpu = true;
                            break;
                        }
                        throw new TimeoutException(
                            $"Streaming synthesis watchdog timeout after {WindowsExecutionCoordinator.SynthCallWatchdogMs} ms.");
                    }

                    injectHang = false;

                    bool hasNext;
                    try
                    {
                        hasNext = await moveTask.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("Synthesis cancelled.", ex, ct);
                    }
                    catch (Exception ex) when (WindowsExecutionCoordinator.IsDeviceLossException(ex)
                                               || (isGpu && !yieldedAny && attempt == 0
                                                   && WindowsExecutionCoordinator.IsOrWrapsOnnxRuntimeException(ex)))
                    {
                        firstLoss ??= ex;
                        WindowsExecutionCoordinator.RecordDeviceLoss(ex);
                        RetireSlot(slot);
                        if (!yieldedAny && attempt == 0)
                        {
                            retryOnCpu = true;
                            break;
                        }
                        throw;
                    }

                    if (!hasNext) break;
                    yieldedAny = true;
                    yield return enumerator.Current;
                }

                if (!retryOnCpu)
                    yield break;
            }
            finally
            {
                if (!enumeratorDeferred)
                {
                    if (enumerator is not null)
                    {
                        try { await enumerator.DisposeAsync().ConfigureAwait(false); } catch { }
                    }
                    if (watchdogCts is not null)
                    {
                        try { watchdogCts.Dispose(); } catch { }
                    }
                }
                if (!slotReleased)
                    ReleaseSlot(slot);
            }
        }

        throw new InvalidOperationException(
            "DirectML device-loss recovery failed for streaming synthesis after one CPU retry.", firstLoss);
    }

    private static EngineSlot AcquireSlot(
        IWindowsEngineProvider provider,
        VoiceId parsed,
        string baseDir,
        EngineSettings resolved,
        bool forceCpu)
    {
        string modelsRoot = ModelsRootFor(baseDir);
        string precision = provider.ResolvePrecision(modelsRoot, resolved.Precision);
        string slotKey = provider.SlotKeyFor(parsed, precision);
        var execution = WindowsExecutionCoordinator.ResolveExecution(
            provider.Descriptor, modelsRoot, parsed.Bare, precision, forceCpu, resolved);

        int intraOp = execution.IntraOpThreads;
        int interOp = execution.InterOpThreads;
        int deviceId = execution.DeviceId;
        bool profileApplied = execution.ProfileApplied;
        bool gpuSkippedForBattery = execution.GpuSkippedForBattery;
        string requestedProvider = execution.Provider;
        int resetGenAtStart = Volatile.Read(ref _resetGeneration);

        lock (_slotsLock)
        {
            if (_slots.TryGetValue(slotKey, out var existing)
                && !existing.Retired
                && ProviderMatches(existing, requestedProvider)
                && existing.IntraOpThreads == intraOp
                && existing.InterOpThreads == interOp
                && existing.DeviceId == deviceId)
            {
                existing.InFlight++;
                existing.LastUsedTicks = Environment.TickCount64;
                WindowsExecutionCoordinator.UpdateActiveTelemetry(
                    provider.Descriptor.Key,
                    existing.Precision,
                    existing.Provider,
                    existing.IntraOpThreads,
                    existing.InterOpThreads,
                    existing.ProfileApplied,
                    existing.GpuSkippedForBattery);
                return existing;
            }
        }

        var gate = Environment.Is64BitProcess
            ? _loadGates.GetOrAdd(slotKey, _ => new SemaphoreSlim(1, 1))
            : _x86LoadGate;
        gate.Wait();
        try
        {
            lock (_slotsLock)
            {
                if (_slots.TryGetValue(slotKey, out var raced)
                    && !raced.Retired
                    && ProviderMatches(raced, requestedProvider)
                    && raced.IntraOpThreads == intraOp
                    && raced.InterOpThreads == interOp
                    && raced.DeviceId == deviceId)
                {
                    raced.InFlight++;
                    raced.LastUsedTicks = Environment.TickCount64;
                    WindowsExecutionCoordinator.UpdateActiveTelemetry(
                        provider.Descriptor.Key,
                        raced.Precision,
                        raced.Provider,
                        raced.IntraOpThreads,
                        raced.InterOpThreads,
                        raced.ProfileApplied,
                        raced.GpuSkippedForBattery);
                    return raced;
                }
            }

            int incomingRamMb = provider.Descriptor.EstimatedRamMb(precision);
            EvictForIncoming(slotKey, provider.Engine, incomingRamMb, resolved);

            List<AuxLease>? auxLeases = null;
            ISynthesizer? built = null;
            string actualProvider;
            var store = VoiceStoreFor(modelsRoot, provider.Engine);
            long maxOptCacheBytes = EffectiveMaxOptCacheBytes(resolved);
            try
            {
                built = provider.CreateSynthesizer(
                    store,
                    parsed,
                    baseDir,
                    modelsRoot,
                    precision,
                    requestedProvider,
                    deviceId,
                    intraOp,
                    interOp,
                    maxOptCacheBytes,
                    _auxPool,
                    out actualProvider,
                    out auxLeases);

                if (!Environment.Is64BitProcess
                    && !string.Equals(actualProvider, ExecutionProviders.DirectMl, StringComparison.OrdinalIgnoreCase))
                {
                    built.PreloadAsync().GetAwaiter().GetResult();
                }
            }
            catch
            {
                try { built?.Dispose(); } catch { }
                ReleaseAuxLeasesOffLock(auxLeases);
                throw;
            }

            var created = new EngineSlot
            {
                SlotKey = slotKey,
                Engine = provider.Engine,
                Precision = precision,
                RequestedProvider = requestedProvider,
                Provider = actualProvider,
                IntraOpThreads = intraOp,
                InterOpThreads = interOp,
                DeviceId = deviceId,
                ProfileApplied = profileApplied,
                GpuSkippedForBattery = gpuSkippedForBattery,
                EstimatedRamMb = incomingRamMb,
                Synth = built,
                AuxLeases = auxLeases,
                LastUsedTicks = Environment.TickCount64,
                InFlight = 1,
                Retired = false,
            };

            List<IDisposable>? toDispose = null;
            lock (_slotsLock)
            {
                if (Volatile.Read(ref _resetGeneration) != resetGenAtStart)
                {
                    created.Retired = true;
                    _retiredInFlight.Add(created);
                }
                else
                {
                    if (_slots.TryGetValue(slotKey, out var superseded))
                    {
                        superseded.Retired = true;
                        if (superseded.InFlight == 0)
                        {
                            toDispose ??= [];
                            CollectSlotDisposalLocked(superseded, toDispose);
                        }
                        else if (!_retiredInFlight.Contains(superseded))
                        {
                            _retiredInFlight.Add(superseded);
                        }
                    }
                    _slots[slotKey] = created;
                }
            }

            DisposeBatch(toDispose, synchronous: false);
            WindowsExecutionCoordinator.UpdateActiveTelemetry(
                provider.Descriptor.Key,
                created.Precision,
                created.Provider,
                created.IntraOpThreads,
                created.InterOpThreads,
                created.ProfileApplied,
                created.GpuSkippedForBattery);
            return created;
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool ProviderMatches(EngineSlot slot, string requestedProvider) =>
        string.Equals(slot.Provider, requestedProvider, StringComparison.OrdinalIgnoreCase)
        || string.Equals(slot.RequestedProvider, requestedProvider, StringComparison.OrdinalIgnoreCase);

    private static void ReleaseSlot(EngineSlot slot)
    {
        List<IDisposable>? toDispose = null;
        bool deferDisposalToEvictor = false;
        lock (_slotsLock)
        {
            if (slot.InFlight > 0) slot.InFlight--;
            slot.LastUsedTicks = Environment.TickCount64;
            if (slot.InFlight == 0)
            {
                if (slot.Retired)
                {
                    if (_slots.TryGetValue(slot.SlotKey, out var current) && ReferenceEquals(current, slot))
                        _slots.Remove(slot.SlotKey);
                    if (_x86DrainInProgress)
                    {
                        deferDisposalToEvictor = true;
                    }
                    else
                    {
                        _retiredInFlight.Remove(slot);
                        toDispose = [];
                        CollectSlotDisposalLocked(slot, toDispose);
                    }
                }
                Monitor.PulseAll(_slotsLock);
            }
        }
        if (!deferDisposalToEvictor)
            DisposeBatch(toDispose, synchronous: !Environment.Is64BitProcess);
    }

    private static void RetireSlot(EngineSlot slot)
    {
        List<IDisposable>? toDispose = null;
        lock (_slotsLock)
        {
            slot.Retired = true;
            if (_slots.TryGetValue(slot.SlotKey, out var current) && ReferenceEquals(current, slot))
                _slots.Remove(slot.SlotKey);
            if (slot.InFlight == 0)
            {
                _retiredInFlight.Remove(slot);
                toDispose = [];
                CollectSlotDisposalLocked(slot, toDispose);
            }
            else if (!_retiredInFlight.Contains(slot))
            {
                _retiredInFlight.Add(slot);
            }
        }
        DisposeBatch(toDispose, synchronous: !Environment.Is64BitProcess);
    }

    private static void EvictForIncoming(string incomingSlotKey, VoiceEngine incomingEngine, int incomingRamMb, EngineSettings resolved)
    {
        bool is32Bit = !Environment.Is64BitProcess;
        int budgetMb = EffectiveMemoryBudgetMb(resolved);
        var toDispose = new List<IDisposable>();
        Onnx.Shared.Piper.PhonikudPhonemizer? pk = null;
        Onnx.Shared.BlueTts.RenikudPlusPhonemizer? rk = null;
        Core.Synthesis.Kokoro.KokoroCompositePhonemizer? kp = null;
        Onnx.Shared.BlueTts.LazyPolyg2pPhonemizer? pg = null;

        lock (_slotsLock)
        {
            if (is32Bit)
            {
                foreach (var kv in _slots.ToArray())
                {
                    var slot = kv.Value;
                    slot.Retired = true;
                    _slots.Remove(kv.Key);
                    if (slot.InFlight == 0)
                        CollectSlotDisposalLocked(slot, toDispose);
                    else if (!_retiredInFlight.Contains(slot))
                        _retiredInFlight.Add(slot);
                }

                // Unified 32-bit x86 InFlight == 0 drain gate across ALL engines (including Supertonic).
                _x86DrainInProgress = true;
                try
                {
                    while (true)
                    {
                        bool anyPending = false;
                        for (int i = _retiredInFlight.Count - 1; i >= 0; i--)
                        {
                            var retired = _retiredInFlight[i];
                            if (retired.InFlight == 0)
                            {
                                _retiredInFlight.RemoveAt(i);
                                CollectSlotDisposalLocked(retired, toDispose);
                            }
                            else
                            {
                                anyPending = true;
                            }
                        }

                        if (!anyPending)
                            break;

                        Monitor.Wait(_slotsLock);
                    }
                }
                finally
                {
                    _x86DrainInProgress = false;
                }

                _auxPool.UnloadFor32BitEviction(incomingEngine, out pk, out rk, out kp, out pg);
            }
            else
            {
                int residentMb = ComputeResidentRamMbLocked(incomingSlotKey);
                if (residentMb + incomingRamMb > budgetMb)
                {
                    var victims = _slots.Values
                        .Where(s => !string.Equals(s.SlotKey, incomingSlotKey, StringComparison.OrdinalIgnoreCase)
                                    && s.InFlight == 0)
                        .OrderBy(s => s.LastUsedTicks)
                        .ToList();

                    foreach (var v in victims)
                    {
                        if (residentMb + incomingRamMb <= budgetMb) break;
                        v.Retired = true;
                        _slots.Remove(v.SlotKey);
                        CollectSlotDisposalLocked(v, toDispose);
                        residentMb -= v.EstimatedRamMb;
                    }

                    _auxPool.UnloadForBudget(incomingEngine, ref residentMb, incomingRamMb, budgetMb, out pk, out rk);
                }
            }
        }

        DisposeBatch(toDispose, synchronous: is32Bit);
        if (pk is not null) { try { pk.TryUnloadWhenIdle(); } catch { } }
        if (rk is not null) { try { rk.TryUnloadWhenIdle(); } catch { } }
        if (kp is not null) { try { kp.Invalidate(); } catch { } }
        if (pg is not null) { try { pg.Invalidate(); } catch { } }
    }

    private static void EvictAllSlots()
    {
        var toDispose = new List<IDisposable>();
        Onnx.Shared.Piper.PhonikudPhonemizer? pk;
        Onnx.Shared.BlueTts.RenikudPlusPhonemizer? rk;
        lock (_slotsLock)
        {
            foreach (var kv in _slots.ToArray())
            {
                var slot = kv.Value;
                slot.Retired = true;
                _slots.Remove(kv.Key);
                if (slot.InFlight == 0)
                    CollectSlotDisposalLocked(slot, toDispose);
                else if (!_retiredInFlight.Contains(slot))
                    _retiredInFlight.Add(slot);
            }
            _auxPool.SnapshotAllForResetLocked(out pk, out rk);
        }
        WindowsExecutionCoordinator.ClearActiveTelemetry();
        DisposeBatch(toDispose, synchronous: false);
        try { pk?.TryUnloadWhenIdle(); } catch { }
        try { rk?.TryUnloadWhenIdle(); } catch { }
        _auxPool.InvalidateStatelessCaches();
    }

    internal static void EvictIdleIfExpired()
    {
        long now = Environment.TickCount64;
        long lastSweep = Volatile.Read(ref _lastIdleSweepTicks);
        if (lastSweep > 0 && (now - lastSweep) < 15_000)
            return;
        Volatile.Write(ref _lastIdleSweepTicks, now);

        int idleSec = DefaultIdleUnloadSeconds;
        try { idleSec = EngineSettingsCache.Resolve().IdleUnloadSeconds ?? DefaultIdleUnloadSeconds; }
        catch { /* use default */ }
        if (idleSec <= 0) return;

        long idleMs = (long)Math.Clamp(idleSec, 15, 86400) * 1000L;
        List<IDisposable>? toDispose = null;
        bool hasPiperRemaining = false;
        bool hasBlueTtsRemaining = false;
        Onnx.Shared.Piper.PhonikudPhonemizer? pk = null;
        Onnx.Shared.BlueTts.RenikudPlusPhonemizer? rk = null;

        lock (_slotsLock)
        {
            foreach (var kv in _slots.ToArray())
            {
                var slot = kv.Value;
                if (slot.InFlight > 0) continue;
                long lastUsed = Volatile.Read(ref slot.LastUsedTicks);
                if (lastUsed > 0 && (now - lastUsed) >= idleMs)
                {
                    slot.Retired = true;
                    _slots.Remove(kv.Key);
                    toDispose ??= [];
                    CollectSlotDisposalLocked(slot, toDispose);
                }
            }

            foreach (var s in _slots.Values)
            {
                if (s.Engine == VoiceEngine.Piper) hasPiperRemaining = true;
                else if (s.Engine == VoiceEngine.BlueTts) hasBlueTtsRemaining = true;
            }
            _auxPool.SnapshotUnusedLocked(hasPiperRemaining, hasBlueTtsRemaining, out pk, out rk);
            if (_slots.Count == 0 && _retiredInFlight.Count == 0)
                WindowsExecutionCoordinator.ClearActiveTelemetry();
        }

        DisposeBatch(toDispose, synchronous: false);
        if (pk is not null) { try { pk.TryUnloadWhenIdle(); } catch { } }
        if (rk is not null) { try { rk.TryUnloadWhenIdle(); } catch { } }
    }

    private static int ComputeResidentRamMbLocked(string? excludeSlotKey)
    {
        int total = 0;
        foreach (var s in _slots.Values)
        {
            if (excludeSlotKey is not null && string.Equals(s.SlotKey, excludeSlotKey, StringComparison.OrdinalIgnoreCase))
                continue;
            total += s.EstimatedRamMb;
        }
        return total + _auxPool.LoadedRamMbLocked();
    }

    private static int EffectiveMemoryBudgetMb(EngineSettings resolved)
    {
        if (!Environment.Is64BitProcess)
        {
            int want32 = resolved.MaxResidentModelMb ?? DefaultMaxResidentModelMb32;
            return Math.Clamp(want32, 256, DefaultMaxResidentModelMb32);
        }
        int want64 = resolved.MaxResidentModelMb ?? DefaultMaxResidentModelMb64;
        return Math.Clamp(want64, 256, 16384);
    }

    private static long EffectiveMaxOptCacheBytes(EngineSettings resolved)
    {
        int mb = resolved.MaxOptCacheMb ?? DefaultMaxOptCacheMb;
        if (mb <= 0) return 0;
        return (long)Math.Clamp(mb, 32, 4096) * 1024L * 1024L;
    }

    private static void CollectSlotDisposalLocked(EngineSlot slot, List<IDisposable> toDispose)
    {
        if (slot.Disposed) return;
        slot.Disposed = true;
        toDispose.Add(slot.Synth);
        if (slot.AuxLeases is null) return;
        foreach (var lease in slot.AuxLeases)
        {
            lease.RefCount--;
            if (lease.RefCount <= 0)
                toDispose.Add(lease.Resource);
        }
    }

    private static void RetireEngineSlotsLocked(VoiceEngine engine, List<IDisposable> toDispose)
    {
        foreach (var kv in _slots.ToArray())
        {
            if (kv.Value.Engine != engine) continue;
            var slot = kv.Value;
            slot.Retired = true;
            _slots.Remove(kv.Key);
            if (slot.InFlight == 0)
                CollectSlotDisposalLocked(slot, toDispose);
            else if (!_retiredInFlight.Contains(slot))
                _retiredInFlight.Add(slot);
        }
    }

    private static void ReleaseAuxLeasesOffLock(List<AuxLease>? leases)
    {
        if (leases is null || leases.Count == 0) return;
        List<IDisposable>? toDispose = null;
        lock (_slotsLock)
        {
            foreach (var lease in leases)
            {
                lease.RefCount--;
                if (lease.RefCount <= 0)
                {
                    toDispose ??= [];
                    toDispose.Add(lease.Resource);
                }
            }
        }
        DisposeBatch(toDispose, synchronous: false);
    }

    private static void DeferStreamingCleanup(
        Task inFlightMove,
        IAsyncDisposable enumerator,
        CancellationTokenSource watchdogCts,
        EngineSlot slot)
    {
        _ = inFlightMove.ContinueWith(async _ =>
        {
            try { await enumerator.DisposeAsync().ConfigureAwait(false); } catch { }
            try { watchdogCts.Dispose(); } catch { }
            ReleaseSlot(slot);
        }, TaskScheduler.Default).Unwrap();
    }

    private static void DisposeBatch(List<IDisposable>? items, bool synchronous)
    {
        if (items is null || items.Count == 0) return;
        var batch = items;
        if (synchronous)
        {
            foreach (var item in batch)
            {
                try { item.Dispose(); } catch { }
            }
            return;
        }

        WindowsExecutionCoordinator.DeferDispose(new CompositeDisposable(batch), synchronous: false);
    }

    private sealed class CompositeDisposable(List<IDisposable> items) : IDisposable
    {
        public void Dispose()
        {
            foreach (var item in items)
            {
                try { item.Dispose(); } catch { }
            }
        }
    }
}
