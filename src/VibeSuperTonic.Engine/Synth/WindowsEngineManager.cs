using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Engine.Settings;
using VibeSuperTonic.Onnx.Ort;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.BlueTts;
using VibeSuperTonic.Onnx.Shared.Kokoro;
using VibeSuperTonic.Onnx.Shared.Phonon;
using VibeSuperTonic.Onnx.Shared.Piper;

namespace VibeSuperTonic.Engine.Synth;

/// <summary>
/// Unified multi-engine host for the Windows SAPI 5 COM server.
///
/// <para>Hosts all 5 pure-MIT/Apache-2.0/OpenRAIL-M engines directly inside
/// <c>VibeSuperTonic.Engine</c> (<c>#if ORT_DIRECTML</c>):</para>
/// <list type="bullet">
///   <item><b>Supertonic 3</b> (44.1 kHz, via <see cref="SupertonicAdapter"/>)</item>
///   <item><b>Phonikud + Piper-VITS</b> (22.05 kHz Hebrew, pure C#, zero <c>espeak-ng</c>)</item>
///   <item><b>Kokoro 82M</b> (24 kHz, timestamped <see cref="WordTiming"/>s, pure-C# Misaki EN + CJK dicts)</item>
///   <item><b>Phonon 31M</b> (24 kHz streaming ~640 ms blocks, zero external G2P)</item>
///   <item><b>BlueTTS V3</b> (44.1 kHz multilingual EN/HE/ES/IT/DE/RU + inline HE/EN via <c>polyg2p.dll</c> + lazy <c>RenikudPlus</c>)</item>
/// </list>
///
/// <para><b>Shared DirectML &amp; memory discipline:</b></para>
/// <list type="bullet">
///   <item>Zero eager static preload — only the voice chosen in <c>SetObjectToken</c> preloads.</item>
///   <item>Every engine shares DirectML policy, battery veto, TDR device-loss catch + single CPU retry,
///   2-in-60s latch-off, hang watchdog, deferred disposal, and bounded <c>models/.optcache/</c>.</item>
///   <item><b>32-bit <c>win-x86</c> safety:</b> enforces strict single-active-engine eviction
///   (at most one engine resident at a time, &lt; 750 MB budget) and INT8 defaults to stay safely
///   below the 1.5 GB 32-bit virtual-address ceiling.</item>
///   <item><b>64-bit LRU eviction:</b> honors <c>MaxResidentModelMb</c> (default 2560 MB) and
///   never disposes an engine while an in-flight <c>Speak</c> holds a lease on it.</item>
/// </list>
/// </summary>
internal static class WindowsEngineManager
{
    public const int DefaultMaxResidentModelMb64 = 2560;
    public const int DefaultMaxResidentModelMb32 = 750;
    private const int DefaultMaxOptCacheMb = 1536;

    private sealed class AuxLease(IDisposable resource)
    {
        public IDisposable Resource { get; } = resource;
        public int RefCount = 1;
    }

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
    // 32-bit x86 serializes all cold loads (including Supertonic) through one gate
    // so an incoming engine never maps weights concurrently with an evicted engine.
    private static readonly SemaphoreSlim _x86LoadGate = new(1, 1);
    private static readonly Dictionary<string, SupertonicAdapter> _supertonicAdapters = new(StringComparer.OrdinalIgnoreCase);

    // Shared auxiliary phonemizers — lazy-loaded on first utterance of their engine,
    // zero startup cost, ref-counted so swaps never dispose a phonemizer held by a
    // cached or retired-in-flight synthesizer slot.
    private static PhonikudPhonemizer? _phonikud;
    private static AuxLease? _phonikudLease;
    private static string? _phonikudKey;
    private static KokoroCompositePhonemizer? _kokoroPhonemizer;
    private static string? _kokoroLexDir;
    private static LazyPolyg2pPhonemizer? _polyg2p;
    private static AuxLease? _polyg2pLease;
    private static string? _polyg2pKey;
    private static RenikudPlusPhonemizer? _renikud;
    private static AuxLease? _renikudLease;
    private static string? _renikudKey;

    private static int _resetGeneration;
    private static int _supertonicInFlight;
    private static long _lastSupertonicUsedTicks;
    private static long _lastIdleSweepTicks;
    private static readonly List<EngineSlot> _retiredInFlight = [];
    private static bool _x86DrainInProgress;

    public const int DefaultIdleUnloadSeconds = 300;

    /// <summary>Called by <see cref="SupertonicAdapter.RequestReset"/> / <see cref="SupertonicAdapter.RequestSessionRebuild"/>.</summary>
    internal static void NotifyResetRequested()
    {
        Interlocked.Increment(ref _resetGeneration);
        EvictAllNonSupertonic();
    }

    internal static void RequestReset() => SupertonicAdapter.RequestReset();
    internal static void RequestSessionRebuild() => SupertonicAdapter.RequestSessionRebuild();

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

    /// <summary>
    /// Resolve which <see cref="VoiceEngine"/> owns <paramref name="voiceId"/> on Windows.
    /// Qualified ids (<c>kokoro:</c>, <c>phonon:</c>, <c>bluetts:</c>, <c>piper:</c>, <c>supertonic:</c>)
    /// route directly; unqualified ids check installed Phonikud-Piper voices first, then Supertonic.
    /// </summary>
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
            if (FindPhonikudPiperModel(modelsRoot, parsed.Bare) is not null)
                return VoiceEngine.Piper;
        }
        return VoiceEngine.Supertonic;
    }

    /// <summary>True when all required model + voice files for <paramref name="voiceId"/> exist on disk.</summary>
    internal static bool IsVoiceInstalled(string? voiceId, string? baseDir = null)
    {
        if (!VoiceId.TryParse(voiceId, out var parsed)) return false;
        string? root = baseDir ?? DataPaths.RegisteredBaseDir() ?? DataPaths.BaseDir;
        if (string.IsNullOrWhiteSpace(root)) return false;

        string modelsRoot = ModelsRootFor(root);
        var engine = ResolveVoiceEngine(voiceId, root);
        return engine switch
        {
            VoiceEngine.Supertonic => IsSupertonicVoiceInstalled(modelsRoot, parsed.Bare),
            VoiceEngine.Piper => FindPhonikudPiperModel(modelsRoot, parsed.Bare) is not null
                                 && PhonikudAssets.IsInstalled(modelsRoot),
            VoiceEngine.Kokoro => KokoroAssets.HasModelOnDisk(modelsRoot)
                                  && KokoroAssets.VoicePathFor(modelsRoot, parsed.Bare) is { } kp
                                  && File.Exists(kp),
            VoiceEngine.Phonon => PhononAssets.HasAnyModelAssets(modelsRoot)
                                  && PhononAssets.VoicePathFor(modelsRoot, parsed.Bare) is { } pp
                                  && File.Exists(pp),
            VoiceEngine.BlueTts => BlueTtsAssets.IsCoreInstalled(modelsRoot)
                                   && TryGetBlueTtsVoicePath(modelsRoot, parsed.Bare) is { } bp
                                   && File.Exists(bp),
            _ => false,
        };
    }

    /// <summary>
    /// Native output sample rate in Hz for <paramref name="voiceId"/> answered WITHOUT
    /// loading any ONNX weights (22050 Phonikud-Piper, 24000 Kokoro/Phonon, 44100 Supertonic/BlueTTS).
    /// </summary>
    internal static int SampleRateHintFor(string? voiceId)
    {
        if (!VoiceId.TryParse(voiceId, out var parsed))
            return EngineCapabilities.Supertonic.DefaultSampleRate;

        string? root = DataPaths.RegisteredBaseDir() ?? DataPaths.BaseDir;
        var engine = ResolveVoiceEngine(voiceId, root);
        if (engine == VoiceEngine.Piper && !string.IsNullOrWhiteSpace(root))
        {
            string? modelPath = FindPhonikudPiperModel(ModelsRootFor(root), parsed.Bare);
            if (modelPath is not null)
            {
                try { return PiperVoiceConfig.Load(modelPath + ".json").SampleRate; }
                catch { /* fall back to descriptor default */ }
            }
        }
        return EngineCapabilities.For(engine).DefaultSampleRate;
    }

    /// <summary>Whether <paramref name="voiceId"/> routes to a streaming-capable engine (Phonon 31M).</summary>
    internal static bool IsStreamingVoice(string? voiceId) =>
        EngineCapabilities.For(ResolveVoiceEngine(voiceId)).SupportsStreaming;

    /// <summary>
    /// Preload ONLY the engine required by <paramref name="voiceId"/> on a background thread.
    /// Invoked from <c>SapiEngine.SetObjectToken</c> (never from <c>static SapiEngine()</c>).
    /// </summary>
    internal static Task PreloadVoiceAsync(string voiceId) => Task.Run(() =>
    {
        try
        {
            string baseDir = GetBaseDirOrThrow();
            var parsed = VoiceId.Parse(voiceId);
            var engine = ResolveVoiceEngine(voiceId, baseDir);
            var globalSettings = EngineSettingsCache.Resolve();
            var resolved = globalSettings.ResolveFor(voiceId);

            if (engine == VoiceEngine.Supertonic)
            {
                var adapter = GetSupertonicAdapter(parsed.Bare);
                PrepareSupertonicLoad(adapter, resolved, CancellationToken.None);
                try
                {
                    adapter.PreloadAsync().GetAwaiter().GetResult();
                    Volatile.Write(ref _lastSupertonicUsedTicks, Environment.TickCount64);
                }
                finally
                {
                    ReleaseSupertonicInFlight();
                }
                return;
            }

            var slot = AcquireSlot(engine, parsed, baseDir, resolved, forceCpu: false);
            try
            {
                slot.Synth.PreloadAsync().GetAwaiter().GetResult();
                if (slot.Synth is PhononSynthesizer phonon && !string.IsNullOrWhiteSpace(parsed.Bare))
                {
                    try { phonon.WarmVoicePrefix(parsed.Bare); } catch { /* best-effort */ }
                }
            }
            finally
            {
                ReleaseSlot(slot);
            }
        }
        catch { /* non-fatal — first Speak will surface any real error */ }
    });

    /// <summary>
    /// Synthesize one batch chunk on the engine owning <paramref name="voiceId"/>, returning
    /// raw native-rate PCM + native sample rate + optional exact <see cref="WordTiming"/>s.
    /// Applies shared DirectML TDR device-loss recovery, single CPU retry, and hang watchdog.
    /// </summary>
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

        if (engine == VoiceEngine.Supertonic)
        {
            var adapter = GetSupertonicAdapter(parsed.Bare);
            int totalStep = Math.Max(1, resolved.TotalStep);
            float silenceSec = Math.Clamp(resolved.SynthesisSilenceSec, 0f, 2f);
            // On 32-bit x86, PrepareSupertonicLoad acquires _x86LoadGate FIRST and only
            // increments _supertonicInFlight under _slotsLock after eviction/load finishes,
            // preventing AB-BA deadlock with EvictForIncoming (_x86LoadGate -> _slotsLock).
            PrepareSupertonicLoad(adapter, resolved, ct);
            try
            {
                short[] pcm = adapter.Synthesize(text, totalStep, synthSpeed, ct, lang, silenceSec);
                Volatile.Write(ref _lastSupertonicUsedTicks, Environment.TickCount64);
                // Read cached sample rate instead of adapter.SampleRate so a concurrent
                // eviction cannot trigger a 641 MB cold reload after Synthesize returns.
                return new SynthesisResult(pcm, SupertonicAdapter.LastKnownSampleRate, WordTimings: null);
            }
            finally
            {
                ReleaseSupertonicInFlight();
            }
        }

        return ExecuteWithDirectMlRecovery(
            engine, parsed, baseDir, resolved, ct,
            (slot, callCt) =>
            {
                var options = BuildSynthesisOptions(engine, parsed, lang, synthSpeed, resolved, allowInlineCodeSwitch, slot.Synth);
                return slot.Synth.SynthesizeDetailed(text, options, callCt);
            });
    }

    /// <summary>
    /// Stream incremental 24 kHz audio blocks from Phonon 31M with shared DirectML
    /// device-loss recovery (falling back to CPU before the first emitted block) and
    /// hang watchdog per block.
    /// </summary>
    internal static async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
        string voiceId,
        string text,
        EngineSettings resolved,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string baseDir = GetBaseDirOrThrow();
        var parsed = VoiceId.Parse(voiceId);
        var engine = ResolveVoiceEngine(voiceId, baseDir);

        Exception? firstLoss = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            bool forceCpu = attempt > 0;
            EngineSlot slot;
            try
            {
                slot = AcquireSlot(engine, parsed, baseDir, resolved, forceCpu);
            }
            catch (Exception ex) when (SupertonicAdapter.IsNativeLoadError(ex))
            {
                throw new InvalidOperationException(SupertonicAdapter.FormatNativeLoadDiagnostic(), ex);
            }

            bool yieldedAny = false;
            bool retryOnCpu = false;
            bool slotReleased = false;
            CancellationTokenSource? watchdogCts = null;
            IAsyncEnumerator<StreamingAudioBlock>? enumerator = null;
            bool enumeratorDeferred = false;
            try
            {
                if (slot.Synth is not IStreamingSynthesizer streaming)
                {
                    var fallback = slot.Synth.SynthesizeDetailed(
                        text,
                        BuildSynthesisOptions(engine, parsed, "en", 1.0f, resolved, false, slot.Synth),
                        ct);
                    yield return new StreamingAudioBlock(fallback.Pcm, fallback.SampleRate, IsFinal: true, fallback.WordTimings);
                    yield break;
                }

                var options = BuildSynthesisOptions(engine, parsed, "en", 1.0f, resolved, false, slot.Synth);
                watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                enumerator = streaming.SynthesizeStreamAsync(text, options, watchdogCts.Token)
                    .GetAsyncEnumerator(watchdogCts.Token);

                while (true)
                {
                    Task<bool> moveTask = enumerator.MoveNextAsync().AsTask();
                    Task winner;
                    using (var stepDelayCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        Task delayTask = Task.Delay(SupertonicAdapter.SynthCallWatchdogMs, stepDelayCts.Token);
                        winner = await Task.WhenAny(moveTask, delayTask).ConfigureAwait(false);
                        try { stepDelayCts.Cancel(); } catch { }
                    }
                    if (!ReferenceEquals(winner, moveTask))
                    {
                        try { watchdogCts.Cancel(); } catch { }
                        if (ct.IsCancellationRequested)
                        {
                            // Caller cancelled while a block step is still in flight: defer
                            // enumerator/CTS/slot cleanup until moveTask unwinds so DisposeAsync
                            // never races a running native ORT call.
                            DeferStreamingCleanup(moveTask, enumerator, watchdogCts, slot);
                            enumeratorDeferred = true;
                            slotReleased = true;
                            throw new OperationCanceledException("Synthesis cancelled.", ct);
                        }

                        // True watchdog timeout (wedged DirectML/ORT Run): retire slot,
                        // defer cleanup until moveTask unwinds, and retry once on CPU.
                        bool isGpu = string.Equals(slot.Provider, ExecutionProviders.DirectMl, StringComparison.OrdinalIgnoreCase);
                        RetireSlot(slot);
                        DeferStreamingCleanup(moveTask, enumerator, watchdogCts, slot);
                        enumeratorDeferred = true;
                        slotReleased = true;

                        if (isGpu && !yieldedAny && attempt == 0)
                        {
                            var synthetic = new InvalidOperationException(
                                $"[ErrorCode:Fail] VIBESUPERTONIC_TEST_DEVICE_LOSS — streaming watchdog timeout after {SupertonicAdapter.SynthCallWatchdogMs} ms");
                            firstLoss ??= synthetic;
                            SupertonicAdapter.RecordExternalDeviceLoss(synthetic);
                            retryOnCpu = true;
                            break;
                        }
                        throw new TimeoutException($"Streaming synthesis watchdog timeout after {SupertonicAdapter.SynthCallWatchdogMs} ms.");
                    }

                    bool hasNext;
                    try
                    {
                        hasNext = await moveTask.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException("Synthesis cancelled.", ex, ct);
                    }
                    catch (Exception ex) when (SupertonicAdapter.IsDeviceLossException(ex)
                                               || (string.Equals(slot.Provider, ExecutionProviders.DirectMl, StringComparison.OrdinalIgnoreCase)
                                                   && !yieldedAny && attempt == 0
                                                   && IsOrWrapsOnnxRuntimeException(ex)))
                    {
                        firstLoss ??= ex;
                        SupertonicAdapter.RecordExternalDeviceLoss(ex);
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

    // --------------------------------------------------------- DirectML recovery + watchdog

    private static SynthesisResult ExecuteWithDirectMlRecovery(
        VoiceEngine engine,
        VoiceId parsed,
        string baseDir,
        EngineSettings resolved,
        CancellationToken ct,
        Func<EngineSlot, CancellationToken, SynthesisResult> invoke)
    {
        Exception? firstLoss = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            bool forceCpu = attempt > 0;
            EngineSlot slot;
            try
            {
                slot = AcquireSlot(engine, parsed, baseDir, resolved, forceCpu);
            }
            catch (Exception ex) when (SupertonicAdapter.IsNativeLoadError(ex))
            {
                throw new InvalidOperationException(SupertonicAdapter.FormatNativeLoadDiagnostic(), ex);
            }

            bool isGpu = string.Equals(slot.Provider, ExecutionProviders.DirectMl, StringComparison.OrdinalIgnoreCase);
            bool slotReleased = false;
            CancellationTokenSource? watchdogCts = null;
            bool watchdogDeferred = false;
            try
            {
                watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var callToken = watchdogCts.Token;
                var slotLocal = slot;
                var ctsLocal = watchdogCts;
                Task<SynthesisResult> callTask = Task.Run(() => invoke(slotLocal, callToken), callToken);

                if (!callTask.Wait(SupertonicAdapter.SynthCallWatchdogMs))
                {
                    try { watchdogCts.Cancel(); } catch { }
                    RetireSlot(slot);
                    // Defer ReleaseSlot and watchdogCts.Dispose until the wedged native call
                    // finishes so OrtDrainGate never frees an InferenceSession underneath a stuck
                    // Run() and callToken.Register() never hits ObjectDisposedException.
                    slotReleased = true;
                    watchdogDeferred = true;
                    _ = callTask.ContinueWith(_ =>
                    {
                        try { ctsLocal.Dispose(); } catch { }
                        ReleaseSlot(slotLocal);
                    }, TaskScheduler.Default);

                    if (isGpu && attempt == 0)
                    {
                        var synthetic = new InvalidOperationException(
                            $"[ErrorCode:Fail] VIBESUPERTONIC_TEST_DEVICE_LOSS — synth watchdog timeout after {SupertonicAdapter.SynthCallWatchdogMs} ms");
                        firstLoss ??= synthetic;
                        SupertonicAdapter.RecordExternalDeviceLoss(synthetic);
                        continue;
                    }
                    throw new TimeoutException($"Synthesis watchdog timeout after {SupertonicAdapter.SynthCallWatchdogMs} ms.");
                }

                return callTask.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ct.IsCancellationRequested && SupertonicAdapter.IsOrWrapsTermination(ex))
            {
                throw new OperationCanceledException("Synthesis cancelled.", ex, ct);
            }
            catch (Exception ex) when (SupertonicAdapter.IsDeviceLossException(ex)
                                       || (isGpu && attempt == 0 && IsOrWrapsOnnxRuntimeException(ex)))
            {
                firstLoss ??= ex;
                SupertonicAdapter.RecordExternalDeviceLoss(ex);
                RetireSlot(slot);
                if (attempt == 0) continue;
                throw new InvalidOperationException(
                    "DirectML device-loss recovery failed after one CPU retry.", firstLoss);
            }
            catch (AggregateException agg) when (agg.InnerExceptions.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(agg.InnerExceptions[0]).Throw();
                throw; // unreachable
            }
            finally
            {
                if (!watchdogDeferred && watchdogCts is not null)
                {
                    try { watchdogCts.Dispose(); } catch { }
                }
                if (!slotReleased)
                    ReleaseSlot(slot);
            }
        }

        throw new InvalidOperationException(
            "DirectML device-loss recovery failed after one CPU retry.", firstLoss);
    }

    // --------------------------------------------------------- Slot acquisition, 32-bit & LRU eviction

    private static EngineSlot AcquireSlot(
        VoiceEngine engine,
        VoiceId parsed,
        string baseDir,
        EngineSettings resolved,
        bool forceCpu)
    {
        string modelsRoot = ModelsRootFor(baseDir);
        string precision = ResolveInstalledPrecision(engine, modelsRoot, resolved.Precision);
        string slotKey = SlotKeyFor(engine, parsed, precision);
        var basePolicy = SupertonicAdapter.ResolveExecutionPolicy(baseDir, modelsRoot, forceCpu, resolved);
        bool gpuEligible = EngineExecutionPolicy.IsGpuEligible(engine, precision, ExecutionProviders.DirectMl);
        bool useDml = basePolicy.UseDml && gpuEligible;
        bool gpuSkippedForBattery = gpuEligible && basePolicy.GpuSkippedForBattery;
        // Non-Supertonic engines never inherit Supertonic's benchmark thread count (which
        // may be 0/auto or 2 for DirectML); honor explicit user OnnxThreads, else use the
        // empirically validated CPU thread default (4 on 8+ logical threads).
        int intraOp = resolved.OnnxThreads > 0
            ? resolved.OnnxThreads
            : CpuBudget.RecommendedDefaultThreads(Environment.ProcessorCount);
        int interOp = basePolicy.InterOp;
        int deviceId = basePolicy.DeviceId;
        const bool profileApplied = false;
        string provider = useDml ? ExecutionProviders.DirectMl : ExecutionProviders.Cpu;
        int resetGenAtStart = Volatile.Read(ref _resetGeneration);

        // Fast path: slot already warm and matching provider/threads.
        // Match either actual Provider OR RequestedProvider so a GPU-less VM/RDP
        // fallback (RequestedProvider=directml -> Provider=cpu) caches cleanly
        // instead of reloading on every chunk.
        lock (_slotsLock)
        {
            if (_slots.TryGetValue(slotKey, out var existing)
                && !existing.Retired
                && ProviderMatches(existing, provider)
                && existing.IntraOpThreads == intraOp
                && existing.InterOpThreads == interOp
                && existing.DeviceId == deviceId)
            {
                existing.InFlight++;
                existing.LastUsedTicks = Environment.TickCount64;
                SupertonicAdapter.UpdateExternalTelemetryState(
                    existing.Provider, existing.IntraOpThreads, existing.ProfileApplied, existing.GpuSkippedForBattery);
                return existing;
            }
        }

        // Slow path: serialize cold loads outside _slotsLock.
        // On 32-bit x86, share a single global load gate across all engines so
        // eviction completes synchronously before any new model maps into the 2 GB VA space.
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
                    && ProviderMatches(raced, provider)
                    && raced.IntraOpThreads == intraOp
                    && raced.InterOpThreads == interOp
                    && raced.DeviceId == deviceId)
                {
                    raced.InFlight++;
                    raced.LastUsedTicks = Environment.TickCount64;
                    SupertonicAdapter.UpdateExternalTelemetryState(
                        raced.Provider, raced.IntraOpThreads, raced.ProfileApplied, raced.GpuSkippedForBattery);
                    return raced;
                }
            }

            int incomingRamMb = EstimateRamMb(engine, precision);
            EvictForIncoming(slotKey, engine, incomingRamMb, resolved);

            List<AuxLease>? auxLeases = null;
            ISynthesizer? built = null;
            string actualProvider;
            try
            {
                built = CreateSynthesizer(
                    engine, parsed, baseDir, modelsRoot, precision,
                    provider, deviceId, intraOp, interOp, resolved,
                    out actualProvider, out auxLeases);
                // On 32-bit win-x86, materialize lazy ONNX weights WHILE still holding
                // _x86LoadGate so two engines can never overlap in the 2 GB VA space.
                // (DirectML path already materialized inside CreateWithDirectMlFallback.)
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
                Engine = engine,
                Precision = precision,
                RequestedProvider = provider,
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
                // Check reset generation FIRST before touching _slots[slotKey]: if a reset
                // raced while we were building, leave any newer post-reset slot intact and
                // only retire our own created slot so we never double-collect a live slot.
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

            DisposeOffLock(toDispose);
            SupertonicAdapter.UpdateExternalTelemetryState(
                created.Provider, created.IntraOpThreads, created.ProfileApplied, created.GpuSkippedForBattery);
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

    private static void PrepareSupertonicLoad(SupertonicAdapter adapter, EngineSettings resolved, CancellationToken ct)
    {
        if (Environment.Is64BitProcess)
        {
            lock (_slotsLock)
            {
                Volatile.Write(ref _supertonicInFlight, _supertonicInFlight + 1);
                Volatile.Write(ref _lastSupertonicUsedTicks, Environment.TickCount64);
            }
            try
            {
                if (!SupertonicAdapter.IsSessionLoaded)
                    EvictBeforeLoadingSupertonicIfNeeded(resolved);
            }
            catch
            {
                ReleaseSupertonicInFlight();
                throw;
            }
            return;
        }

        // 32-bit x86: serialize with _x86LoadGate FIRST (never hold _supertonicInFlight > 0
        // while waiting on _x86LoadGate) so every other resident engine drains and disposes
        // synchronously before Supertonic maps its weights.
        _x86LoadGate.Wait(ct);
        try
        {
            Volatile.Write(ref _lastSupertonicUsedTicks, Environment.TickCount64);
            if (!SupertonicAdapter.IsSessionLoaded)
            {
                EvictBeforeLoadingSupertonicIfNeeded(resolved);
                Volatile.Write(ref _lastSupertonicUsedTicks, Environment.TickCount64);
                adapter.EnsureLoadedSync();
            }
            lock (_slotsLock)
            {
                Volatile.Write(ref _supertonicInFlight, _supertonicInFlight + 1);
                Volatile.Write(ref _lastSupertonicUsedTicks, Environment.TickCount64);
            }
        }
        finally
        {
            _x86LoadGate.Release();
        }
    }

    private static void ReleaseSupertonicInFlight()
    {
        lock (_slotsLock)
        {
            if (_supertonicInFlight > 0)
                Volatile.Write(ref _supertonicInFlight, _supertonicInFlight - 1);
            if (_supertonicInFlight == 0)
                Monitor.PulseAll(_slotsLock);
        }
    }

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
        {
            if (!Environment.Is64BitProcess)
                DisposeSync(toDispose);
            else
                DisposeOffLock(toDispose);
        }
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
        if (!Environment.Is64BitProcess)
            DisposeSync(toDispose);
        else
            DisposeOffLock(toDispose);
    }

    /// <summary>
    /// Enforce memory budget before loading an incoming engine slot:
    /// - On 32-bit (<c>win-x86</c>): strict single-active-engine eviction — drop every
    ///   other resident engine (including Supertonic and auxiliary Hebrew models) so
    ///   32-bit working set stays safely under 750 MB (&lt; 1.5 GB VA ceiling).
    /// - On 64-bit: LRU eviction down to <c>MaxResidentModelMb</c> (default 2560 MB).
    /// </summary>
    private static void EvictForIncoming(string incomingSlotKey, VoiceEngine incomingEngine, int incomingRamMb, EngineSettings resolved)
    {
        bool is32Bit = !Environment.Is64BitProcess;
        int budgetMb = EffectiveMemoryBudgetMb(resolved);
        var toDispose = new List<IDisposable>();
        bool unloadSupertonic = false;
        PhonikudPhonemizer? pk = null;
        RenikudPlusPhonemizer? rk = null;
        KokoroCompositePhonemizer? kp = null;
        LazyPolyg2pPhonemizer? pg = null;

        lock (_slotsLock)
        {
            if (is32Bit)
            {
                // Single-active-engine policy on 32-bit x86.
                foreach (var kv in _slots.ToArray())
                {
                    if (string.Equals(kv.Key, incomingSlotKey, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var slot = kv.Value;
                    slot.Retired = true;
                    _slots.Remove(kv.Key);
                    if (slot.InFlight == 0)
                        CollectSlotDisposalLocked(slot, toDispose);
                    else if (!_retiredInFlight.Contains(slot))
                        _retiredInFlight.Add(slot);
                }

                // Wait for every retired slot and any in-flight Supertonic synthesis to finish
                // BEFORE releasing _slotsLock and synchronously disposing/unloading native weights.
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

                        bool supertonicBusy = incomingEngine != VoiceEngine.Supertonic
                            && Volatile.Read(ref _supertonicInFlight) > 0;
                        if (!anyPending && !supertonicBusy)
                            break;

                        Monitor.Wait(_slotsLock);
                    }
                }
                finally
                {
                    _x86DrainInProgress = false;
                }

                if (incomingEngine != VoiceEngine.Supertonic && SupertonicAdapter.IsSessionLoaded)
                    unloadSupertonic = true;
                if (incomingEngine != VoiceEngine.Piper && _phonikud?.IsLoaded == true)
                    pk = _phonikud;
                if (incomingEngine != VoiceEngine.BlueTts && _renikud?.IsLoaded == true)
                    rk = _renikud;
                if (incomingEngine != VoiceEngine.Kokoro)
                    kp = _kokoroPhonemizer;
                if (incomingEngine != VoiceEngine.BlueTts)
                    pg = _polyg2p;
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

                    if (residentMb + incomingRamMb > budgetMb
                        && incomingEngine != VoiceEngine.Piper
                        && _phonikud?.IsLoaded == true)
                    {
                        pk = _phonikud;
                        residentMb -= _phonikud.ResidentRamMb;
                    }

                    if (residentMb + incomingRamMb > budgetMb
                        && incomingEngine != VoiceEngine.BlueTts
                        && _renikud?.IsLoaded == true)
                    {
                        rk = _renikud;
                        residentMb -= _renikud.ResidentRamMb;
                    }

                    if (residentMb + incomingRamMb > budgetMb
                        && incomingEngine != VoiceEngine.Supertonic
                        && SupertonicAdapter.IsSessionLoaded)
                    {
                        unloadSupertonic = true;
                    }
                }
            }
        }

        // On 32-bit x86, synchronously release evicted native sessions and auxiliary
        // phonemizers BEFORE loading the incoming engine so two engines never overlap
        // in the 2 GB VA space.
        if (is32Bit)
        {
            DisposeSync(toDispose);
            if (unloadSupertonic) SupertonicAdapter.UnloadSharedSync();
        }
        else
        {
            DisposeOffLock(toDispose);
            if (unloadSupertonic) SupertonicAdapter.UnloadShared();
        }
        if (pk is not null) { try { pk.TryUnloadWhenIdle(); } catch { } }
        if (rk is not null) { try { rk.TryUnloadWhenIdle(); } catch { } }
        if (kp is not null) { try { kp.Invalidate(); } catch { } }
        if (pg is not null) { try { pg.Invalidate(); } catch { } }
    }

    private static void EvictBeforeLoadingSupertonicIfNeeded(EngineSettings resolved)
    {
        if (SupertonicAdapter.IsSessionLoaded) return;
        EvictForIncoming("supertonic", VoiceEngine.Supertonic, EngineCapabilities.Supertonic.EstimatedRamMb(), resolved);
    }

    private static void EvictAllNonSupertonic()
    {
        var toDispose = new List<IDisposable>();
        PhonikudPhonemizer? pk;
        RenikudPlusPhonemizer? rk;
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
            pk = _phonikud;
            rk = _renikud;
        }
        DisposeOffLock(toDispose);
        try { pk?.TryUnloadWhenIdle(); } catch { }
        try { rk?.TryUnloadWhenIdle(); } catch { }
        try { _kokoroPhonemizer?.Invalidate(); } catch { }
        try { _polyg2p?.Invalidate(); } catch { }
    }

    /// <summary>
    /// Periodic idle-unload sweep driven from the telemetry heartbeat timer (throttled
    /// to once every 15 seconds). Unloads any idle engine slot (and idle auxiliary
    /// phonemizers / Supertonic session) whose last use exceeds <c>IdleUnloadSeconds</c>.
    /// Never unloads an engine with an in-flight synthesis lease.
    /// </summary>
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
        PhonikudPhonemizer? pk = null;
        RenikudPlusPhonemizer? rk = null;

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
            if (!hasPiperRemaining) pk = _phonikud;
            if (!hasBlueTtsRemaining) rk = _renikud;
        }

        DisposeOffLock(toDispose);
        if (pk is not null) { try { pk.TryUnloadWhenIdle(); } catch { } }
        if (rk is not null) { try { rk.TryUnloadWhenIdle(); } catch { } }

        if (SupertonicAdapter.IsSessionLoaded
            && Volatile.Read(ref _supertonicInFlight) == 0)
        {
            long stLast = Volatile.Read(ref _lastSupertonicUsedTicks);
            if (stLast > 0 && (now - stLast) >= idleMs)
            {
                try { SupertonicAdapter.UnloadShared(); } catch { }
            }
        }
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
        if (SupertonicAdapter.IsSessionLoaded)
            total += EngineCapabilities.Supertonic.EstimatedRamMb();
        if (_phonikud?.IsLoaded == true)
            total += _phonikud.ResidentRamMb;
        if (_renikud?.IsLoaded == true)
            total += _renikud.ResidentRamMb;
        return total;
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

    private static int EstimateRamMb(VoiceEngine engine, string precision) =>
        EngineCapabilities.For(engine).EstimatedRamMb(precision);

    private static string SlotKeyFor(VoiceEngine engine, VoiceId parsed, string precision) => engine switch
    {
        VoiceEngine.Piper => $"piper:{parsed.Bare.ToLowerInvariant()}",
        VoiceEngine.Kokoro => $"kokoro:{precision}",
        VoiceEngine.Phonon => $"phonon:{precision}",
        VoiceEngine.BlueTts => $"bluetts:{precision}",
        _ => "supertonic",
    };

    private static string ResolveInstalledPrecision(VoiceEngine engine, string modelsRoot, string? requestedPrecision) => engine switch
    {
        VoiceEngine.Kokoro => KokoroAssets.ResolveInstalledModel(modelsRoot, requestedPrecision)?.Precision
                              ?? EngineCapabilities.Kokoro.ResolvePrecision(requestedPrecision),
        VoiceEngine.Phonon => ResolvePhononPrecision(modelsRoot, requestedPrecision),
        VoiceEngine.BlueTts => BlueTtsAssets.ResolveInstalledPrecision(modelsRoot, requestedPrecision)
                               ?? EngineCapabilities.BlueTts.ResolvePrecision(requestedPrecision),
        _ => EngineCapabilities.For(engine).DefaultPrecision,
    };

    private static string ResolvePhononPrecision(string modelsRoot, string? requestedPrecision)
    {
        string want = EngineCapabilities.Phonon.ResolvePrecision(requestedPrecision);
        if (PhononAssets.HasPrecisionAssets(modelsRoot, want))
            return want;
        string alt = string.Equals(want, EngineCapabilities.PrecisionFp32, StringComparison.OrdinalIgnoreCase)
            ? EngineCapabilities.PrecisionInt8
            : EngineCapabilities.PrecisionFp32;
        return PhononAssets.HasPrecisionAssets(modelsRoot, alt) ? alt : want;
    }

    // --------------------------------------------------------- Synthesizer factories

    private static ISynthesizer CreateSynthesizer(
        VoiceEngine engine,
        VoiceId parsed,
        string baseDir,
        string modelsRoot,
        string precision,
        string requestedProvider,
        int deviceId,
        int intraOp,
        int interOp,
        EngineSettings resolved,
        out string actualProvider,
        out List<AuxLease>? auxLeases)
    {
        string optCacheDir = OptCacheManager.CacheDirectoryFor(modelsRoot);
        long maxOptCacheBytes = EffectiveMaxOptCacheBytes(resolved);
        actualProvider = requestedProvider;
        auxLeases = null;

        switch (engine)
        {
            case VoiceEngine.Piper:
            {
                string? modelPath = FindPhonikudPiperModel(modelsRoot, parsed.Bare);
                if (modelPath is null)
                    throw new FileNotFoundException(
                        $"Phonikud Piper voice '{parsed.Bare}' is not installed under '{Path.Combine(modelsRoot, "piper")}'.");
                if (!PhonikudAssets.IsInstalled(modelsRoot))
                    throw new FileNotFoundException(
                        $"Phonikud shared diacritizer (phonikud-1.0.int8.onnx + tokenizer.json) is missing under '{PhonikudAssets.DirectoryFor(modelsRoot)}'.");

                var (phonikud, pkLease) = GetOrCreatePhonikud(modelsRoot, ExecutionProviders.Cpu, intraOp, interOp, optCacheDir, maxOptCacheBytes);
                auxLeases = [pkLease];
                return CreateWithDirectMlFallback(
                    requestedProvider,
                    deviceId,
                    p => new PiperSynthesizer(
                        modelPath,
                        phonikud,
                        provider: p,
                        intraOpThreads: intraOp,
                        interOpThreads: interOp,
                        optCacheDir: optCacheDir,
                        cacheOwnerTag: $"piper-{parsed.Bare}",
                        maxOptCacheBytes: maxOptCacheBytes,
                        deviceId: deviceId),
                    out actualProvider);
            }

            case VoiceEngine.Kokoro:
            {
                var found = KokoroAssets.ResolveInstalledModel(modelsRoot, precision)
                    ?? throw new FileNotFoundException(
                        $"Kokoro ONNX model not found under '{KokoroAssets.DirectoryFor(modelsRoot)}'. Install a Kokoro voice in the Control Panel's Voices tab.");

                var phonemizer = GetOrCreateKokoroPhonemizer(modelsRoot);
                return CreateWithDirectMlFallback(
                    requestedProvider,
                    deviceId,
                    p => new KokoroSynthesizer(
                        modelPath: found.Path,
                        voicesDir: KokoroAssets.VoicesDirectoryFor(modelsRoot),
                        phonemizer: phonemizer,
                        precision: found.Precision,
                        provider: p,
                        deviceId: deviceId,
                        intraOpThreads: intraOp,
                        interOpThreads: interOp,
                        optCacheDir: optCacheDir,
                        cacheOwnerTag: $"kokoro-{found.Precision}",
                        enableOptCache: maxOptCacheBytes > 0,
                        maxOptCacheBytes: maxOptCacheBytes),
                    out actualProvider);
            }

            case VoiceEngine.Phonon:
            {
                bool fp32 = string.Equals(precision, EngineCapabilities.PrecisionFp32, StringComparison.OrdinalIgnoreCase);
                string lmPath = fp32 ? PhononAssets.Fp32ModelPathFor(modelsRoot) : PhononAssets.Int8ModelPathFor(modelsRoot);
                if (!PhononAssets.HasPrecisionAssets(modelsRoot, precision))
                    throw new FileNotFoundException(
                        $"Phonon {precision.ToUpperInvariant()} model assets are incomplete under '{PhononAssets.DirectoryFor(modelsRoot)}'.");

                var paths = new PhononModelPaths(
                    LmModelPath: lmPath,
                    MimiDecoderPath: PhononAssets.MimiDecoderPathFor(modelsRoot),
                    TokenizerPath: PhononAssets.TokenizerPathFor(modelsRoot),
                    VoicesDirectory: PhononAssets.VoicesDirectoryFor(modelsRoot),
                    Precision: precision,
                    OptCacheDir: optCacheDir);

                return CreateWithDirectMlFallback(
                    requestedProvider,
                    deviceId,
                    p => new PhononSynthesizer(
                        paths: paths,
                        provider: p,
                        deviceId: deviceId,
                        intraOpThreads: intraOp,
                        interOpThreads: interOp,
                        maxOptCacheBytes: maxOptCacheBytes),
                    out actualProvider);
            }

            case VoiceEngine.BlueTts:
            {
                string installedPrecision = BlueTtsAssets.ResolveInstalledPrecision(modelsRoot, precision)
                    ?? throw new FileNotFoundException(
                        $"BlueTTS V3 ONNX models are missing under '{BlueTtsAssets.DirectoryFor(modelsRoot)}'. Install a BlueTTS voice in the Control Panel's Voices tab.");

                var (polyg2p, pgLease) = GetOrCreatePolyg2p(modelsRoot, EngineArchDirFor(baseDir));
                auxLeases = [pgLease];
                RenikudPlusPhonemizer? renikud = null;
                if (BlueTtsAssets.HasHebrewPack(modelsRoot))
                {
                    var (rk, rkLease) = GetOrCreateRenikud(modelsRoot, ExecutionProviders.Cpu, intraOp, interOp, optCacheDir, maxOptCacheBytes);
                    renikud = rk;
                    auxLeases.Add(rkLease);
                }

                return CreateWithDirectMlFallback(
                    requestedProvider,
                    deviceId,
                    p => new BlueTtsSynthesizer(
                        modelDir: BlueTtsAssets.DirectoryFor(modelsRoot),
                        voicesDir: BlueTtsAssets.VoicesDirectoryFor(modelsRoot),
                        nonHebrewPhonemizer: polyg2p,
                        hebrewPhonemizer: renikud,
                        precision: installedPrecision,
                        provider: p,
                        deviceId: deviceId,
                        intraOpThreads: intraOp,
                        interOpThreads: interOp,
                        optCacheDir: optCacheDir,
                        cacheOwnerTag: $"bluetts-{installedPrecision}",
                        enableOptCache: maxOptCacheBytes > 0,
                        maxOptCacheBytes: maxOptCacheBytes),
                    out actualProvider);
            }

            default:
                throw new NotSupportedException($"Engine '{engine}' is not supported by WindowsEngineManager.");
        }
    }

    private static ISynthesizer CreateWithDirectMlFallback(
        string requestedProvider,
        int deviceId,
        Func<string, ISynthesizer> factory,
        out string actualProvider)
    {
        if (string.Equals(requestedProvider, ExecutionProviders.DirectMl, StringComparison.OrdinalIgnoreCase))
        {
            string? probeErr = OrtProviders.Probe(ExecutionProviders.DirectMl, deviceId);
            if (probeErr is null)
            {
                ISynthesizer? gpuSynth = null;
                try
                {
                    gpuSynth = factory(ExecutionProviders.DirectMl);
                    // Eagerly materialize DML sessions here so unsupported ops, bad deviceId,
                    // or VRAM OOM fall back cleanly to CPU without inflating DeviceLossCount.
                    gpuSynth.PreloadAsync().GetAwaiter().GetResult();
                    actualProvider = ExecutionProviders.DirectMl;
                    Supertonic.Helper.Diagnostic($"DirectML provider appended (device {deviceId})");
                    return gpuSynth;
                }
                catch (Exception ex) when (!SupertonicAdapter.IsNativeLoadError(ex)
                                           && ex is not FileNotFoundException
                                           && ex is not DirectoryNotFoundException)
                {
                    try { gpuSynth?.Dispose(); } catch { }
                    Supertonic.Helper.Diagnostic($"DirectML init failed, falling back to CPU: {ex.Message}");
                }
            }
            else
            {
                Supertonic.Helper.Diagnostic($"DirectML init failed, falling back to CPU: {probeErr}");
            }
        }
        actualProvider = ExecutionProviders.Cpu;
        return factory(ExecutionProviders.Cpu);
    }

    private static bool IsOrWrapsOnnxRuntimeException(Exception? ex, int depth = 0)
    {
        if (ex is null || depth > 16) return false;
        if (ex is Microsoft.ML.OnnxRuntime.OnnxRuntimeException) return true;
        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.InnerExceptions)
                if (IsOrWrapsOnnxRuntimeException(inner, depth + 1)) return true;
        }
        return IsOrWrapsOnnxRuntimeException(ex.InnerException, depth + 1);
    }

    private static SynthesisOptions BuildSynthesisOptions(
        VoiceEngine engine,
        VoiceId parsed,
        string lang,
        float synthSpeed,
        EngineSettings resolved,
        bool allowInlineCodeSwitch,
        ISynthesizer synth)
    {
        float silenceSec = Math.Clamp(resolved.SynthesisSilenceSec, 0f, 2f);
        switch (engine)
        {
            case VoiceEngine.Piper:
            {
                var cfg = (synth as PiperSynthesizer)?.Voice;
                float baseLengthScale = cfg?.LengthScale ?? 1.0f;
                float lengthScale = Math.Clamp(baseLengthScale / Math.Clamp(synthSpeed, 0.5f, 2.0f), 0.35f, 2.5f);
                return new PiperOptions(
                    VoiceId: parsed.Bare,
                    LengthScale: lengthScale,
                    NoiseScale: cfg?.NoiseScale ?? 0.667f,
                    NoiseW: cfg?.NoiseW ?? 0.8f,
                    SpeakerId: parsed.Speaker ?? 0,
                    SilenceSeconds: silenceSec);
            }

            case VoiceEngine.Kokoro:
            {
                // Kokoro voices are single-language (en-us / en-gb / zh / ja by voice-id prefix),
                // matching Linux HostConfig.KokoroLanguageForVoice.
                string kokoroLang = KokoroVocab.LanguageFromVoiceId(parsed.Bare);
                return new KokoroOptions(
                    VoiceId: parsed.Bare,
                    Language: kokoroLang,
                    Speed: Math.Clamp(synthSpeed, 0.5f, 2.0f),
                    SilenceSeconds: silenceSec);
            }

            case VoiceEngine.Phonon:
                return new PhononOptions(
                    VoiceId: parsed.Bare,
                    SilenceSeconds: silenceSec);

            case VoiceEngine.BlueTts:
            {
                string blueLang = BlueTtsAssets.NormalizeModelLanguage(lang);
                int steps = Math.Clamp(resolved.TotalStep > 0 ? resolved.TotalStep : BlueTtsAssets.DefaultSteps, 2, 24);
                float cfgScale = resolved.CfgScale is > 0f and var c ? Math.Clamp(c, 1.0f, 10.0f) : BlueTtsAssets.DefaultCfgScale;
                return new BlueTtsOptions(
                    VoiceId: parsed.Bare,
                    Language: blueLang,
                    TotalStep: steps,
                    Speed: Math.Clamp(synthSpeed, 0.5f, 2.0f),
                    CfgScale: cfgScale,
                    AllowInlineCodeSwitch: allowInlineCodeSwitch,
                    SilenceSeconds: Math.Min(silenceSec, 0.5f));
            }

            default:
                return new SupertonicOptions(
                    VoiceId: parsed.Bare,
                    Language: SupertonicLanguages.Normalize(lang),
                    TotalStep: Math.Max(1, resolved.TotalStep),
                    Speed: synthSpeed,
                    SilenceSeconds: silenceSec);
        }
    }

    // --------------------------------------------------------- Shared helpers & asset discovery

    private static SupertonicAdapter GetSupertonicAdapter(string bareVoiceId)
    {
        lock (_slotsLock)
        {
            if (!_supertonicAdapters.TryGetValue(bareVoiceId, out var adapter))
            {
                adapter = new SupertonicAdapter(bareVoiceId);
                _supertonicAdapters[bareVoiceId] = adapter;
            }
            return adapter;
        }
    }

    private static (PhonikudPhonemizer Instance, AuxLease Lease) GetOrCreatePhonikud(
        string modelsRoot, string provider, int intraOp, int interOp, string optCacheDir, long maxOptCacheBytes)
    {
        string key = $"{modelsRoot}|{provider}|{intraOp}|{interOp}";
        List<IDisposable>? toDispose = null;
        PhonikudPhonemizer result;
        AuxLease lease;
        lock (_slotsLock)
        {
            if (_phonikud is not null && _phonikudLease is not null
                && string.Equals(_phonikudKey, key, StringComparison.OrdinalIgnoreCase))
            {
                _phonikudLease.RefCount++;
                return (_phonikud, _phonikudLease);
            }
            var oldLease = _phonikudLease;
            result = new PhonikudPhonemizer(
                PhonikudAssets.ModelPathFor(modelsRoot),
                PhonikudAssets.TokenizerPathFor(modelsRoot),
                provider: provider,
                intraOpThreads: intraOp,
                interOpThreads: interOp,
                optCacheDir: optCacheDir,
                enableOptCache: false,
                maxOptCacheBytes: maxOptCacheBytes);
            lease = new AuxLease(result) { RefCount = 2 }; // 1 cache + 1 caller slot
            _phonikud = result;
            _phonikudLease = lease;
            _phonikudKey = key;
            if (oldLease is not null)
            {
                toDispose = [];
                RetireEngineSlotsLocked(VoiceEngine.Piper, toDispose);
                oldLease.RefCount--;
                if (oldLease.RefCount <= 0) toDispose.Add(oldLease.Resource);
            }
        }
        DisposeOffLock(toDispose);
        return (result, lease);
    }

    private static KokoroCompositePhonemizer GetOrCreateKokoroPhonemizer(string modelsRoot)
    {
        string lexDir = KokoroAssets.LexiconsDirectoryFor(modelsRoot);
        lock (_slotsLock)
        {
            if (_kokoroPhonemizer is not null && string.Equals(_kokoroLexDir, lexDir, StringComparison.OrdinalIgnoreCase))
                return _kokoroPhonemizer;
            _kokoroPhonemizer = new KokoroCompositePhonemizer(lexDir, espeakPhonemizer: null);
            _kokoroLexDir = lexDir;
            return _kokoroPhonemizer;
        }
    }

    private static (LazyPolyg2pPhonemizer Instance, AuxLease Lease) GetOrCreatePolyg2p(string modelsRoot, string engineArchDir)
    {
        string key = $"{modelsRoot}|{engineArchDir}";
        List<IDisposable>? toDispose = null;
        LazyPolyg2pPhonemizer result;
        AuxLease lease;
        lock (_slotsLock)
        {
            if (_polyg2p is not null && _polyg2pLease is not null
                && string.Equals(_polyg2pKey, key, StringComparison.OrdinalIgnoreCase))
            {
                _polyg2pLease.RefCount++;
                return (_polyg2p, _polyg2pLease);
            }
            var oldLease = _polyg2pLease;
            result = new LazyPolyg2pPhonemizer(modelsRoot, engineArchDir);
            lease = new AuxLease(result) { RefCount = 2 };
            _polyg2p = result;
            _polyg2pLease = lease;
            _polyg2pKey = key;
            if (oldLease is not null)
            {
                toDispose = [];
                RetireEngineSlotsLocked(VoiceEngine.BlueTts, toDispose);
                oldLease.RefCount--;
                if (oldLease.RefCount <= 0) toDispose.Add(oldLease.Resource);
            }
        }
        DisposeOffLock(toDispose);
        return (result, lease);
    }

    private static (RenikudPlusPhonemizer Instance, AuxLease Lease) GetOrCreateRenikud(
        string modelsRoot, string provider, int intraOp, int interOp, string optCacheDir, long maxOptCacheBytes)
    {
        string key = $"{modelsRoot}|{provider}|{intraOp}|{interOp}";
        List<IDisposable>? toDispose = null;
        RenikudPlusPhonemizer result;
        AuxLease lease;
        lock (_slotsLock)
        {
            if (_renikud is not null && _renikudLease is not null
                && string.Equals(_renikudKey, key, StringComparison.OrdinalIgnoreCase))
            {
                _renikudLease.RefCount++;
                return (_renikud, _renikudLease);
            }
            var oldLease = _renikudLease;
            result = new RenikudPlusPhonemizer(
                BlueTtsAssets.RenikudModelPathFor(modelsRoot),
                provider: provider,
                intraOpThreads: intraOp,
                interOpThreads: interOp,
                optCacheDir: optCacheDir,
                enableOptCache: false,
                maxOptCacheBytes: maxOptCacheBytes);
            lease = new AuxLease(result) { RefCount = 2 };
            _renikud = result;
            _renikudLease = lease;
            _renikudKey = key;
            if (oldLease is not null)
            {
                toDispose = [];
                RetireEngineSlotsLocked(VoiceEngine.BlueTts, toDispose);
                oldLease.RefCount--;
                if (oldLease.RefCount <= 0) toDispose.Add(oldLease.Resource);
            }
        }
        DisposeOffLock(toDispose);
        return (result, lease);
    }

    private static void CollectSlotDisposalLocked(EngineSlot slot, List<IDisposable> toDispose)
    {
        if (slot.Disposed) return;
        slot.Disposed = true;
        // Synth MUST precede its auxiliary phonemizers so sequential disposal tears down
        // the synthesizer before any shared phonemizer it referenced.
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
        DisposeOffLock(toDispose);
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

    private static bool IsSupertonicVoiceInstalled(string modelsRoot, string bareVoiceId)
    {
        if (!StorePath.IsSafeVoiceId(bareVoiceId)) return false;
        string onnxDir = Path.Combine(modelsRoot, "onnx");
        if (!File.Exists(Path.Combine(onnxDir, "tts.json"))
            || !File.Exists(Path.Combine(onnxDir, "vocoder.onnx")))
            return false;

        string? stylePath = StorePath.Under(Path.Combine(modelsRoot, "voice_styles"), bareVoiceId + ".json");
        return stylePath is not null && File.Exists(stylePath);
    }

    private static string? FindPhonikudPiperModel(string modelsRoot, string bareVoiceId)
    {
        if (!StorePath.IsSafeVoiceId(bareVoiceId)) return null;
        string piperRoot = Path.Combine(modelsRoot, "piper");
        string? voiceDir = StorePath.Under(piperRoot, bareVoiceId);
        if (voiceDir is null || !Directory.Exists(voiceDir)) return null;

        string onnxPath = Path.Combine(voiceDir, bareVoiceId + ".onnx");
        string jsonPath = onnxPath + ".json";
        if (!File.Exists(onnxPath) || !File.Exists(jsonPath)) return null;

        try
        {
            // Pure-MIT Windows ZIP never ships espeak-ng, so only Phonikud-backed Piper
            // voices (phoneme_type == "phonikud") are eligible here.
            var cfg = PiperVoiceConfig.Load(jsonPath);
            return cfg.IsPhonikud ? onnxPath : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetBlueTtsVoicePath(string modelsRoot, string bareVoiceId)
    {
        try { return BlueTtsAssets.VoicePathFor(modelsRoot, bareVoiceId); }
        catch { return null; }
    }

    private static void DisposeOffLock(List<IDisposable>? items)
    {
        if (items is null || items.Count == 0) return;
        // Dispose sequentially in one task so synthesizers always tear down BEFORE
        // any trailing ref-counted auxiliary phonemizers in the same batch.
        var batch = items;
        Task.Run(() => DisposeSync(batch));
    }

    private static void DisposeSync(List<IDisposable>? items)
    {
        if (items is null || items.Count == 0) return;
        foreach (var item in items)
        {
            try { item.Dispose(); } catch { /* best-effort native cleanup */ }
        }
    }
}
