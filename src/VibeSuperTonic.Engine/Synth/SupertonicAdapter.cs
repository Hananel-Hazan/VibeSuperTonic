using Microsoft.ML.OnnxRuntime;
using Microsoft.Win32;
using Supertonic;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Engine.Settings;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Engine.Synth;

/// <summary>
/// One adapter per voice id. The heavy <see cref="TextToSpeech"/> ONNX session set
/// is shared statically across all voice ids — only the small <see cref="Style"/>
/// (per-voice embedding JSON) is per-instance. Synthesis is serialized via a static
/// gate because (a) ONNX <c>InferenceSession.Run</c> shouldn't be called concurrently
/// against the same DirectML provider, and (b) the device-loss recovery path needs
/// exclusive access to swap the shared session.
///
/// DirectML device-loss recovery: when the GPU is reset (TDR, sleep/resume, driver
/// crash) every <c>InferenceSession</c> in this process becomes permanently dead.
/// We catch the device-loss exception, dispose+null the shared session, and retry
/// ONCE on CPU — never on GPU. The earlier "retry on GPU" path could stall 10–30 s
/// inside <c>LoadTextToSpeech</c> on a still-recovering driver (Intel/AMD post-TDR
/// is the common offender) while holding the gate, which the SAPI host sees as
/// a freeze. CPU retry takes a known few seconds and always completes.
///
/// A SECOND loss within 60 s latches DML off for the rest of the process so the
/// NEXT utterance also skips GPU. The launcher's "Reset selected" clears the latch
/// so the user can re-try DirectML without restarting the host app.
///
/// Concurrency invariant: the shared session reference is read ONLY under
/// <c>_ttsGate</c>. Capturing it outside the gate and then using it inside is
/// the TOCTOU race the predecessor walked into — another thread could dispose
/// the session between read and use, leading to <c>ObjectDisposedException</c>
/// or, worse, native AV in ORT after the handle was reclaimed.
/// </summary>
internal sealed class SupertonicAdapter
{
    // Supertonic's natural pace; range 0.9-1.5 per their docs.
    public const float DefaultSpeed = 1.05f;

    private static readonly object _ttsGate = new();
    private static TextToSpeech? _sharedTts;
    private static string? _ttsOnnxDir;
    private static int _lastKnownSampleRate = EngineCapabilities.Supertonic.DefaultSampleRate;

    // Process-local DML health latch. Set true after repeated device-loss; once set,
    // GetSharedTts ignores the registry's UseDirectML and loads on CPU. Never
    // persisted — a driver glitch shouldn't silently downgrade the user's settings.
    private static volatile bool _useDmlLatchedOff;
    // Sliding window of recent device-loss timestamps for the latch heuristic.
    // Threshold = 2: the first loss might be a one-off (sleep/resume, transient
    // driver hiccup) and the NEXT utterance is allowed to retry GPU. Within the
    // CURRENT utterance, the retry always goes to CPU (forceCpu parameter on
    // GetSharedTtsLocked) regardless of the latch — that's how we avoid the
    // doomed second GPU load that stalls the host.
    private static readonly object _lossLogGate = new();
    private static readonly List<long> _lossTimestampsMs = new();
    private const int LossLatchThreshold = 2;
    private const int LossLatchWindowMs = 60_000;

    // Per-call watchdog. ONNX Run is not interruptible from the calling thread
    // without RunOptions.Terminate. A wedged DirectML driver can hang Run
    // indefinitely. If the call doesn't finish within this budget we (a) call
    // Terminate on the RunOptions to abort the in-flight Run, and (b) treat
    // it as a synthetic device-loss — the existing catch path disposes the
    // session, sets the latch as appropriate, and retries on CPU on attempt 1.
    // 30 s is roomy for legitimate CPU synth of the longest legal chunk
    // (~200 chars) on slow hardware. Internal because the engine's own ceiling
    // (SapiEngine.SynthHardTimeoutMs) is derived from it and must outlast it.
    internal const int SynthCallWatchdogMs = 30_000;
    // What a CPU session reload may take after the watchdog drops a GPU session:
    // up to 20 s measured on slow hardware (review item 34). Part of the same
    // ceiling — the reload and the retry both happen inside one chunk's wait.
    internal const int CpuReloadBudgetMs = 20_000;
    // Dispose backpressure: if more than this many native disposes are
    // already pending, a chronically sick DML driver is stuck in cleanup.
    // Queue no further dispose tasks — leak the handle instead.
    private const int MaxPendingDisposes = 4;

    // External reset request — set by SessionRegistry when the launcher writes a
    // <pid>.reset marker. Consumed at the top of every Synthesize call via
    // Interlocked.Exchange so two threads can't both observe true and both
    // dispose (which would nuke a freshly-rebuilt session and force a second
    // unnecessary rebuild).
    private static int _resetRequestedFlag;
    // Counter exposed to the launcher as part of session telemetry.
    private static int _deviceLossCount;
    // Pending native disposes — incremented when DisposeSharedTtsLocked spawns
    // its fire-and-forget Task and decremented when that Task finishes. Stays
    // nonzero while a sick DML driver is stuck inside D3D12 cleanup. Surfaced
    // via LastDeviceEvent if any dispose has been pending for more than 30 s
    // so the user gets some indication their driver is unhappy at the
    // cleanup-layer (even when synthesis itself keeps working on CPU).
    private static int _pendingDisposeCount;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> _disposeStartTicksMs = new();
    private static int _disposeTaskSeq;
    // Short human-readable note about the most recent DML event (loss caught,
    // retry succeeded, latch tripped). TelemetryWriter surfaces this as
    // LastError when SapiEngine isn't reporting a synthesis exception — that's
    // the only signal the user has that a silent GPU→CPU fallback happened.
    private static volatile string? _lastDeviceEvent;
    public static int DeviceLossCount => _deviceLossCount;
    public static bool DmlLatchedOff => _useDmlLatchedOff;
    public static string LastDeviceEvent
    {
        get
        {
            // Augment the cached message with a stuck-dispose warning if any
            // background dispose has been pending too long. The check is cheap
            // (one dictionary scan) and only matters when something's wrong.
            if (Volatile.Read(ref _pendingDisposeCount) > 0)
            {
                long now = Environment.TickCount64;
                foreach (var kv in _disposeStartTicksMs)
                {
                    if (now - kv.Value > 30_000)
                    {
                        return (_lastDeviceEvent ?? "")
                            + $" [warn: native dispose has been pending {((now - kv.Value) / 1000)}s — DML driver may be stuck in cleanup]";
                    }
                }
            }
            return _lastDeviceEvent ?? "";
        }
    }

    // ==== Test injection (internal) ====
    // Set to nonzero from the test harness to make the NEXT Synthesize call
    // throw a synthetic device-loss exception (matching IsDeviceLoss's substring
    // checks) instead of running ONNX. Drives the catch/recover/retry path
    // deterministically without needing to artificially kill the GPU. Decremented
    // once consumed. Zero in production.
    internal static int _testInjectDeviceLossOnNextCall;

    // Test hook: set to nonzero to make the next Synthesize call block
    // inside tts.Call (on _testHangRelease.Wait) until either the watchdog
    // fires or the test releases the event. Used by Stress12.
    internal static int _testInjectHangOnNextCall;
    internal static readonly ManualResetEventSlim _testHangRelease = new(false);

    /// <summary>
    /// Requests a session drop AND clears the DML health latch so the next
    /// rebuild gets to retry DirectML. The latch is process-local, so without
    /// this clear the only way to re-enable GPU was to restart the host app.
    /// </summary>
    public static void RequestReset()
    {
        Interlocked.Exchange(ref _resetRequestedFlag, 1);
        _useDmlLatchedOff = false;
        lock (_lossLogGate) _lossTimestampsMs.Clear();
        _lastDeviceEvent = "Reset requested — DirectML re-enabled. Next Speak will retry GPU.";
        WindowsEngineManager.NotifyResetRequested();
    }

    /// <summary>
    /// Requests a session drop and nothing else: the DML latch and the loss
    /// window stay as they are. What the engine's own hang ceiling uses — a hang
    /// is evidence against the GPU, and <see cref="RequestReset"/>, which is the
    /// user's "Reset selected", clears exactly that evidence (review item 34).
    /// </summary>
    public static void RequestSessionRebuild()
    {
        Interlocked.Exchange(ref _resetRequestedFlag, 1);
        _lastDeviceEvent = "Session rebuild requested after a synth hang; DirectML latch unchanged.";
        WindowsEngineManager.NotifyResetRequested();
    }

    // Lock-free visibility check so WindowsEngineManager never takes _ttsGate
    // while holding _slotsLock (prevents lock-ordering contention with Synthesize).
    internal static bool IsSessionLoaded => Volatile.Read(ref _sharedTts) is not null;

    internal static int LastKnownSampleRate => Volatile.Read(ref _lastKnownSampleRate);

    /// <summary>Drop the shared Supertonic session asynchronously off-lock (64-bit LRU / idle unload).</summary>
    internal static void UnloadShared()
    {
        lock (_ttsGate) DisposeSharedTtsLocked();
    }

    /// <summary>
    /// Drop and synchronously dispose the shared Supertonic session off <c>_ttsGate</c>.
    /// Used by 32-bit (<c>win-x86</c>) single-active-engine eviction so native weights unmap
    /// from the 2 GB VA space BEFORE the incoming engine loads.
    /// </summary>
    internal static void UnloadSharedSync()
    {
        TextToSpeech? dead;
        lock (_ttsGate)
        {
            dead = _sharedTts;
            Volatile.Write(ref _sharedTts, null);
            _ttsOnnxDir = null;
            _sharedProvider = "";
            _sharedIntraOpThreads = -1;
            _sharedProfileApplied = false;
            _sharedGpuSkippedForBattery = false;
            EffectiveIntraOpThreads = -1;
            EffectiveProvider = "";
        }
        if (dead is null) return;
        if (Volatile.Read(ref _pendingDisposeCount) > MaxPendingDisposes) return;
        try { dead.Dispose(); } catch { /* best-effort */ }
    }

    /// <summary>Ensure shared ONNX session and this voice's style are loaded synchronously.</summary>
    internal void EnsureLoadedSync()
    {
        GetSharedTts(out string baseDir);
        EnsureStyleLoaded(baseDir);
    }

    internal static bool IsDeviceLossException(Exception ex) => IsDeviceLoss(ex);
    internal static bool IsNativeLoadError(Exception ex) => IsNativeLoadFailure(ex);
    internal static string FormatNativeLoadDiagnostic() => NativeLoadDiagnostic();
    internal static bool IsOrWrapsTermination(Exception ex) => IsOrWrapsOnnxTermination(ex);

    internal static (bool UseDml, int IntraOp, int InterOp, int DeviceId, bool ProfileApplied, bool GpuSkippedForBattery)
        ResolveExecutionPolicy(string baseDir, string modelFingerprintDir, bool forceCpu, EngineSettings? resolvedSettings = null)
    {
        int intraOp = 0, interOp = 1, dmlDevice = 0;
        bool useDml = false, gpuOnBattery = false;
        try
        {
            var es = resolvedSettings ?? EngineSettingsCache.Resolve();
            intraOp = es.OnnxThreads;
            interOp = es.OnnxInterOpThreads;
            useDml = es.UseDirectML;
            gpuOnBattery = es.GpuOnBattery;
            dmlDevice = es.DirectMLDeviceId;
        }
        catch { /* defaults */ }

        bool noProfile = BenchSwitches.IsAuthorised(
            Environment.GetEnvironmentVariable(BenchSwitches.NoProfileVariable), Environment.ProcessId);

        bool profileApplied = false;
        var applied = intraOp == CpuBudget.Auto && !noProfile
            ? BenchmarkProfileCache.Applicable(baseDir, modelFingerprintDir)
            : null;
        var decision = DirectMlPolicy.Decide(
            applied, useDml, noProfile ? PowerStates.Unknown : PowerSource.Read(), gpuOnBattery);
        useDml = decision.Provider == ExecutionProviders.DirectMl;
        bool gpuSkippedForBattery = decision.SkippedForBattery;
        if (decision.FromProfile)
        {
            intraOp = decision.Threads;
            profileApplied = true;
        }

        if (_useDmlLatchedOff || forceCpu)
        {
            useDml = false;
            if (applied is not null)
            {
                var cpuFallback = DirectMlPolicy.Decide(
                    applied, useDirectMl: false, PowerStates.Unknown, gpuOnBattery: false);
                if (cpuFallback.FromProfile)
                {
                    intraOp = cpuFallback.Threads;
                    profileApplied = true;
                }
            }
        }

        return (useDml, intraOp, interOp, dmlDevice, profileApplied, gpuSkippedForBattery);
    }

    internal static void UpdateExternalTelemetryState(
        string provider, int intraOpThreads, bool profileApplied, bool gpuSkippedForBattery)
    {
        EffectiveProvider = provider;
        EffectiveIntraOpThreads = intraOpThreads;
        ProfileApplied = profileApplied;
        GpuSkippedForBattery = gpuSkippedForBattery;
    }

    internal static void RecordExternalDeviceLoss(Exception ex)
    {
        bool latchNow = RecordLossAndShouldLatch();
        bool wasAlreadyLatched = _useDmlLatchedOff;
        if (latchNow) _useDmlLatchedOff = true;

        string shortMsg = ex.Message ?? "";
        if (shortMsg.Length > 160) shortMsg = shortMsg.Substring(0, 157) + "…";
        _lastDeviceEvent = latchNow
            ? (wasAlreadyLatched
                ? $"DirectML device-loss while latched off (#{_deviceLossCount}). Retrying on CPU. [{shortMsg}]"
                : $"DirectML device-loss (×{_deviceLossCount} in {LossLatchWindowMs / 1000}s). GPU disabled for this process — falling back to CPU. Click \"Reset selected\" to re-enable GPU. [{shortMsg}]")
            : $"DirectML device-loss caught (#{_deviceLossCount}). Rebuilding on CPU for this retry — next utterance may retry GPU. [{shortMsg}]";
    }

    private readonly object _styleGate = new();
    private readonly string _voiceId;
    private Style? _style;

    public SupertonicAdapter(string voiceId) => _voiceId = voiceId;

    private static string GetBaseDirOrThrow()
    {
        // HKCU, then HKLM for an all-users registration (review item 11).
        var baseDir = DataPaths.RegisteredBaseDir();
        if (string.IsNullOrEmpty(baseDir))
            throw new InvalidOperationException("VibeSuperTonic BaseDir not configured or missing (neither HKCU nor HKLM records an existing folder)");
        return baseDir;
    }

    /// <summary>
    /// Returns the cached shared <see cref="TextToSpeech"/>, building it on first use.
    /// Caller MUST hold <see cref="_ttsGate"/>. <paramref name="forceCpu"/> overrides
    /// the configured EP for THIS load only — used by the device-loss retry path so
    /// a still-recovering DML driver doesn't get a second doomed GPU load attempt
    /// (the failure mode that stalls the SAPI host while the gate is held).
    /// </summary>
    private static TextToSpeech GetSharedTtsLocked(out string baseDir, bool forceCpu = false)
    {
        baseDir = GetBaseDirOrThrow();
        if (_sharedTts is not null)
        {
            // Restore Supertonic's own telemetry fields in case another engine (e.g.
            // Phonon or Kokoro INT8 on CPU) updated the process-wide snapshot since
            // Supertonic last spoke.
            EffectiveProvider = _sharedProvider;
            EffectiveIntraOpThreads = _sharedIntraOpThreads;
            ProfileApplied = _sharedProfileApplied;
            GpuSkippedForBattery = _sharedGpuSkippedForBattery;
            return _sharedTts;
        }

        string onnxDir = Path.Combine(baseDir, "models", "onnx");
        if (!Directory.Exists(onnxDir))
            throw new FileNotFoundException($"Supertonic ONNX directory missing: {onnxDir}");
        // Pull the user's tweaks from the settings file (cached by mtime). The
        // Control Panel surfaces all of these on the Advanced tab so users can
        // experiment with their CPU/GPU.
        int intraOp = 0, interOp = 1, dmlDevice = 0;
        bool useDml = false, gpuOnBattery = false;
        try
        {
            var es = EngineSettingsCache.Resolve();
            intraOp = es.OnnxThreads;
            interOp = es.OnnxInterOpThreads;
            useDml = es.UseDirectML;
            gpuOnBattery = es.GpuOnBattery;
            dmlDevice = es.DirectMLDeviceId;
        }
        catch { /* defaults */ }

        // A measurement beats a default, and a decision beats a measurement.
        //
        // OnnxThreads = 0 has always meant "let ORT decide", which measured as the
        // WORST configuration on the machine that motivated this work: ORT's own
        // pick spent eleven times the cores to finish later than two threads. It
        // now means "use what this machine measured about itself, and fall back to
        // ORT's pick if it has never been measured" — so an install that has never
        // run a sweep behaves exactly as it did before.
        //
        // A non-zero OnnxThreads is left alone on purpose. That is a person who
        // opened the Advanced tab and typed a number, and a knob that silently
        // loses to a measurement is a knob that generates bug reports.
        //
        // ...unless this process is MEASURING the engine rather than speaking.
        // The thread sweep selects its "auto" candidate by writing OnnxThreads = 0
        // — the same value that means "apply the profile" — so without this it
        // measures the profile the last sweep saved instead of ORT's own pick.
        // Self-referential, and silent: the thread read-back below exempts auto by
        // design. Measured 2026-08-20, same machine twenty minutes apart: the
        // contaminated row read 0.69 cores at RTF 0.25, the clean one 13.2 at 0.35.
        bool noProfile = BenchSwitches.IsAuthorised(
            Environment.GetEnvironmentVariable(BenchSwitches.NoProfileVariable), Environment.ProcessId);

        // Cleared per session build, not once per process: a session rebuilt after
        // a reset must not keep reporting the previous one's provenance.
        ProfileApplied = false;
        GpuSkippedForBattery = false;

        // One decision, shared with the Control Panel's prediction of it
        // (DirectMlPolicy). Three things can change the provider, in a fixed
        // order: the checkbox is a veto (unticked means CPU whatever a profile
        // says), a stored profile may then pick between what is left, and the
        // battery rule can still knock DirectML out. Nothing can put it back.
        // Power is read here, once per session build — never polled.
        var applied = intraOp == CpuBudget.Auto && !noProfile
            ? BenchmarkProfileCache.Applicable(baseDir, onnxDir)
            : null;
        // A process that is MEASURING the engine asked for a specific provider and
        // must get it: a sweep's DirectML row run unplugged would otherwise be
        // silently CPU, and a full table of numbers would all describe one
        // configuration. So the battery rule is not consulted there.
        var decision = DirectMlPolicy.Decide(
            applied, useDml, noProfile ? PowerStates.Unknown : PowerSource.Read(), gpuOnBattery);
        useDml = decision.Provider == ExecutionProviders.DirectMl;
        GpuSkippedForBattery = decision.SkippedForBattery;
        if (decision.FromProfile)
        {
            // Threads come from the rows that describe the provider in force, so
            // a battery veto lands on a MEASURED CPU count when the sweep has one;
            // when it has none the thread count stays ORT's own pick, as before.
            intraOp = decision.Threads;
            ProfileApplied = true;
        }

        // Honor the in-process latch: repeated GPU device-loss in this process
        // means the DML path is unhealthy here; force CPU until process exit.
        if (_useDmlLatchedOff || forceCpu)
        {
            useDml = false;
            if (applied is not null)
            {
                var cpuFallback = DirectMlPolicy.Decide(
                    applied, useDirectMl: false, PowerStates.Unknown, gpuOnBattery: false);
                if (cpuFallback.FromProfile)
                {
                    intraOp = cpuFallback.Threads;
                    ProfileApplied = true;
                }
            }
        }
        try
        {
            var loaded = Helper.LoadTextToSpeech(onnxDir, out bool gpuActive, useGpu: useDml,
                intraOpThreads: intraOp, interOpThreads: interOp, directMLDevice: dmlDevice);
            Volatile.Write(ref _lastKnownSampleRate, loaded.SampleRate > 0 ? loaded.SampleRate : EngineCapabilities.Supertonic.DefaultSampleRate);
            Volatile.Write(ref _sharedTts, loaded);
            _sharedProvider = gpuActive ? "directml" : "cpu";
            EffectiveProvider = _sharedProvider;
        }
        catch (Exception ex) when (IsNativeLoadFailure(ex))
        {
            throw new InvalidOperationException(NativeLoadDiagnostic(), ex);
        }

        // What the session was ACTUALLY built with, as opposed to what settings
        // asked for. Telemetry publishes this, which is what lets a sweep verify
        // that the thread count it requested reached ORT at all — without it, every
        // way that request could fail produces one symptom: a full table of numbers
        // that all describe the same configuration.
        _sharedIntraOpThreads = intraOp;
        _sharedProfileApplied = ProfileApplied;
        _sharedGpuSkippedForBattery = GpuSkippedForBattery;
        EffectiveIntraOpThreads = intraOp;
        _ttsOnnxDir = onnxDir;
        return _sharedTts;
    }

    private static volatile string _sharedProvider = "";
    private static volatile int _sharedIntraOpThreads = -1;
    private static volatile bool _sharedProfileApplied;
    private static volatile bool _sharedGpuSkippedForBattery;

    private static volatile int _effectiveIntraOpThreads = -1;
    private static volatile string _effectiveProvider = "";
    private static volatile bool _profileApplied;
    private static volatile bool _gpuSkippedForBattery;

    /// <summary>
    /// Intra-op threads the live shared session was built with, or -1 when there
    /// is no session in this process yet.
    ///
    /// <para>Not the settings value: <c>0</c> in settings can mean ORT's pick or a
    /// measured profile's count, and those are different numbers with the same
    /// spelling.</para>
    /// </summary>
    internal static int EffectiveIntraOpThreads
    {
        get => _effectiveIntraOpThreads;
        private set => _effectiveIntraOpThreads = value;
    }

    /// <summary>
    /// Execution provider the live shared session actually got — "directml" only
    /// when DirectML genuinely appended, never merely because it was requested.
    /// </summary>
    internal static string EffectiveProvider
    {
        get => _effectiveProvider;
        private set => _effectiveProvider = value;
    }

    /// <summary>
    /// Whether the live shared session was built from a stored benchmark profile
    /// rather than from the settings as written.
    ///
    /// <para>Published so a sweep can <em>verify</em> that its
    /// <c>VIBESUPERTONIC_NO_PROFILE</c> request took effect, rather than trusting
    /// that it did. This closes the one hole in the read-back guard: a numbered
    /// candidate is checked by comparing the thread count it asked for against
    /// the count the engine reports, but the <c>auto</c> candidate asks for 0 and
    /// is therefore exempt — which is exactly the row a profile substitutes
    /// itself into. Without this flag the sweep has no way to tell "ORT picked
    /// this" from "the last sweep did".</para>
    /// </summary>
    internal static bool ProfileApplied
    {
        get => _profileApplied;
        private set => _profileApplied = value;
    }

    /// <summary>
    /// True when DirectML would have been used and the battery rule is the only
    /// reason it was not. Published so the Status tab can say so instead of
    /// leaving "why is my GPU idle" with three indistinguishable causes.
    /// </summary>
    internal static bool GpuSkippedForBattery
    {
        get => _gpuSkippedForBattery;
        private set => _gpuSkippedForBattery = value;
    }

    /// <summary>
    /// Is this ONNX Runtime's native DLL failing to load, in any of the shapes
    /// that failure arrives in? The first touch of ORT runs a static constructor,
    /// so the real cause is usually buried under a
    /// <see cref="TypeInitializationException"/>.
    /// </summary>
    private static bool IsNativeLoadFailure(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is DllNotFoundException or BadImageFormatException) return true;
        return false;
    }

    /// <summary>
    /// Replace Windows' least helpful error message with the actual cause.
    ///
    /// A missing Visual C++ redistributable makes <c>onnxruntime.dll</c> fail to
    /// load with "Unable to load DLL '…\onnxruntime.dll' or one of its
    /// dependencies: The specified module could not be found. (0x8007007E)" —
    /// which names the file that IS present and says nothing about the one that
    /// is not. Every reader checks onnxruntime.dll, finds it, and starts hunting
    /// a corrupt download.
    ///
    /// This message reaches the user twice: engine.log, and the Monitor tab's
    /// LastError column via the Speak catch. Both are places someone lands while
    /// wondering why a voice they can see makes no sound.
    /// </summary>
    private static string NativeLoadDiagnostic()
    {
        string bitness = IntPtr.Size == 8 ? "x64" : "x86";
        string redist = IntPtr.Size == 8 ? "Microsoft.VCRedist.2015+.x64" : "Microsoft.VCRedist.2015+.x86";
        return
            $"ONNX Runtime's native library could not be loaded in this {bitness} host. " +
            "The file itself ships with the engine, so the missing piece is one of its " +
            $"dependencies — almost always the {bitness} Visual C++ runtime, which ONNX " +
            "Runtime links against and which Windows does not name in its error. " +
            $"Fix: winget install {redist}   " +
            "(The Control Panel's Status tab checks this and can install it for you.)";
    }

    /// <summary>
    /// External entry point — used by preload helpers that don't have Synthesize
    /// on the stack. Locks <c>_ttsGate</c> internally. Inside Synthesize, prefer
    /// <see cref="GetSharedTtsLocked"/> so the gate stays held across the get
    /// and the subsequent <c>Run</c> (no TOCTOU window).
    /// </summary>
    private static TextToSpeech GetSharedTts(out string baseDir)
    {
        lock (_ttsGate) return GetSharedTtsLocked(out baseDir);
    }

    /// <summary>
    /// Drops the shared session from the cache. Caller MUST hold <c>_ttsGate</c>.
    /// The native <c>Dispose</c> runs on a background task because on a sick DML
    /// driver post-device-loss it can stall for seconds inside D3D12 cleanup, and
    /// we don't want that holding the gate (the visible symptom would be a hung
    /// SAPI host). The Task root keeps the object alive until cleanup finishes;
    /// if it never does, the handles leak until process exit — better than a
    /// deadlock that the user can only resolve by killing the host.
    ///
    /// We track pending disposes so that, if one stays stuck beyond 30 s, the
    /// next telemetry write surfaces a warning. That's the user's signal that
    /// their DML driver isn't just losing the device — it's also failing to
    /// clean it up. (Without the warning the only symptom would be slowly
    /// growing native memory, which the launcher's monitor doesn't show.)
    /// </summary>
    private static void DisposeSharedTtsLocked(Task? waitBeforeDispose = null, RunOptions? runOptionsToDispose = null)
    {
        var dead = _sharedTts;
        Volatile.Write(ref _sharedTts, null);
        _ttsOnnxDir = null;
        _sharedProvider = "";
        _sharedIntraOpThreads = -1;
        _sharedProfileApplied = false;
        _sharedGpuSkippedForBattery = false;
        // No session, so nothing is in force. Reported rather than left stale:
        // telemetry publishing the dead session's thread count would tell a sweep
        // (or the Status tab) about a configuration that no longer exists.
        EffectiveIntraOpThreads = -1;
        EffectiveProvider = "";
        if (dead is null && runOptionsToDispose is null) return;

        // Backpressure: if multiple disposes are already pending, the DML
        // driver is stuck in cleanup. Queuing yet another Task that will
        // also stall just grows the threadpool and leaks native handles
        // faster. Leak this handle deliberately — GC may eventually
        // finalize the SafeHandle on process exit. LastDeviceEvent's
        // existing 30 s warning surface tells the user their driver is
        // sick; the user can restart the host to clear.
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
            try { runOptionsToDispose?.Dispose(); } catch { /* best-effort */ }
            try { dead?.Dispose(); }
            catch { /* best-effort */ }
            finally
            {
                _disposeStartTicksMs.TryRemove(id, out _);
                Interlocked.Decrement(ref _pendingDisposeCount);
            }
        }

        // #113: when an in-flight callTask timed out on the watchdog, NEVER free
        // RunOptions or InferenceSessions underneath native Run(). Defer cleanup
        // until callTask actually unwinds (leaking cleanly if the driver wedges forever).
        if (waitBeforeDispose is not null && !waitBeforeDispose.IsCompleted)
        {
            _ = waitBeforeDispose.ContinueWith(_ => PerformDispose(), TaskScheduler.Default);
        }
        else
        {
            Task.Run(PerformDispose);
        }
    }

    /// <summary>
    /// Returns true if the exception (or any wrapping <see cref="AggregateException"/>
    /// or InnerException in its tree) is a DirectML device-loss / device-removed
    /// failure. ORT wraps the DXGI HRESULT into an <c>OnnxRuntimeException</c>
    /// whose message contains the HRESULT and a description we can match on.
    /// <para>
    /// We walk both <c>InnerException</c> and (for AggregateException)
    /// <c>InnerExceptions</c>. The predecessor's linear walk missed the
    /// Aggregate branch — under ORT versions that raise device-loss inside a
    /// parallel scheduler, the device-loss could be siblings in an aggregate
    /// and the walk would only check the first. A depth cap prevents pathological
    /// cyclic exception chains from looping (rare but observed in some interop
    /// scenarios).
    /// </para>
    /// </summary>
    private static bool IsOrWrapsOnnxTermination(Exception? ex, int depth = 0)
    {
        if (ex is null || depth > 16) return false;
        if (ex is OnnxRuntimeException or OperationCanceledException) return true;
        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.InnerExceptions)
                if (IsOrWrapsOnnxTermination(inner, depth + 1)) return true;
        }
        return IsOrWrapsOnnxTermination(ex.InnerException, depth + 1);
    }

    private static bool IsDeviceLoss(Exception ex) => IsDeviceLossInternal(ex, depth: 0);

    private static bool IsDeviceLossInternal(Exception? ex, int depth)
    {
        if (ex is null || depth > 16) return false;
        string msg = ex.Message ?? "";
        if (msg.Contains("887A0005", StringComparison.Ordinal)) return true;
        if (msg.Contains("887A0020", StringComparison.Ordinal)) return true; // DXGI_ERROR_DRIVER_INTERNAL_ERROR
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

    /// <summary>
    /// Records a device-loss event and returns true if the latch should engage.
    /// Window-based: <see cref="LossLatchThreshold"/> losses within
    /// <see cref="LossLatchWindowMs"/> trips the latch.
    /// </summary>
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

    private void EnsureStyleLoaded(string baseDir)
    {
        if (_style is not null) return;
        lock (_styleGate)
        {
            if (_style is not null) return;
            string voiceFile = Path.Combine(baseDir, "models", "voice_styles", $"{_voiceId}.json");
            if (!File.Exists(voiceFile))
                throw new FileNotFoundException($"Voice style file missing: {voiceFile}");
            _style = Helper.LoadVoiceStyle(new List<string> { voiceFile }, verbose: false);
        }
    }

    /// <param name="silenceSec">Silence the model inserts where its own splitter
    /// cuts the text (SynthesisSilenceSec). The SDK's default, 0.3 s, is what every
    /// call got before 0.3.0, whatever the Advanced tab said (review item 33).</param>
    public short[] Synthesize(string text, int totalStep = 8, float speed = DefaultSpeed,
        CancellationToken cancellationToken = default, string? lang = null, float silenceSec = 0.3f)
    {
        // Normalize here rather than trusting the caller: `lang` originates in
        // settings.json (user-editable) or a SAPI client's xml:lang (arbitrary
        // LCID). The SDK THROWS on an unknown code, and a thrown Speak is a
        // silent voice — degrade to English instead.
        string langCode = SupertonicLanguages.Normalize(lang);

        // Honor cancellation before we do anything heavy. If the SAPI client
        // aborted the parent Speak before this prefetch task ran, we don't
        // even want to take the gate — bail immediately so the next Speak
        // doesn't queue behind us.
        cancellationToken.ThrowIfCancellationRequested();

        // Honor an external reset request (launcher → SessionRegistry → here) before
        // we hand any new work to the (possibly-dead) shared session. Interlocked
        // consume so two threads can't both observe the flag and both dispose — that
        // would nuke a session the first thread just rebuilt and force a redundant
        // second rebuild before the user hears anything.
        if (Interlocked.Exchange(ref _resetRequestedFlag, 0) == 1)
        {
            lock (_ttsGate) DisposeSharedTtsLocked();
        }

        EnsureStyleLoaded(GetBaseDirOrThrow());

        // Up to two attempts. Attempt 0 honors the configured EP. Attempt 1 (only
        // reached on a device-loss) forces CPU regardless of the persistent latch.
        // The persistent latch reflects multi-loss policy ("next utterance might
        // still try GPU"); forceCpu is the WITHIN-CALL recovery guarantee that the
        // retry doesn't roll the dice on the same still-recovering driver and
        // stall LoadTextToSpeech for 10–30 s while the gate is held.
        Exception? firstLoss = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_ttsGate)
            {
                // Snapshot captured INSIDE the gate. Critical correctness point:
                // if we read _sharedTts outside the lock and then locked, another
                // thread could dispose between read and use — leaving `tts`
                // pointing at a disposed InferenceSession. The native handles
                // could already have been freed and reused, turning the next
                // Run into an AV that takes down the SAPI host.
                var tts = GetSharedTtsLocked(out _, forceCpu: attempt > 0);
                // Read Supertonic's own _sharedProvider (not the process-wide EffectiveProvider
                // telemetry field, which a concurrent non-Supertonic engine may overwrite).
                bool sessionIsGpu = string.Equals(_sharedProvider, "directml", StringComparison.OrdinalIgnoreCase);
                Task? orphanedCall = null;
                RunOptions? runOptions = null;
                bool runOptionsTransferred = false;
                try
                {
                    // Test-only injection: simulate a device-loss on this call.
                    // The marker string is matched by IsDeviceLoss so it routes
                    // through the same catch+recover path real device-losses use.
                    if (Interlocked.Exchange(ref _testInjectDeviceLossOnNextCall, 0) > 0)
                    {
                        throw new InvalidOperationException(
                            "[ErrorCode:Fail] VIBESUPERTONIC_TEST_DEVICE_LOSS — synthetic device removed (887A0005) for harness coverage");
                    }

                    bool injectHang = Interlocked.Exchange(ref _testInjectHangOnNextCall, 0) > 0;

                    // RunOptions lets both SPVES_ABORT cancellation and the watchdog
                    // call Terminate on an in-flight ORT Run (#113). Owned explicitly
                    // (not `using var`) so a watchdog timeout can defer disposal into
                    // callTask.ContinueWith instead of freeing native memory underneath Run().
                    runOptions = new RunOptions();
                    var runOptionsLocal = runOptions;

                    using var cancelReg = cancellationToken.Register(() =>
                    {
                        try { runOptionsLocal.Terminate = true; } catch { /* best-effort */ }
                    });

                    var ct = cancellationToken;
                    var styleLocal = _style!;
                    var ttsLocal = tts;
                    var textLocal = text;
                    var totalStepLocal = totalStep;
                    var speedLocal = speed;
                    var langLocal = langCode;
                    var silenceLocal = silenceSec;
                    Task<(float[] wav, float[] duration)> callTask = Task.Run(() =>
                    {
                        if (injectHang)
                        {
                            // Block until the test releases us or the token
                            // cancels. The watchdog should fire well before
                            // the 5-minute ceiling — that's just a backstop
                            // so a buggy test doesn't pin a thread forever.
                            _testHangRelease.Wait(TimeSpan.FromMinutes(5), ct);
                        }
                        return ttsLocal.Call(textLocal, langLocal, styleLocal, totalStepLocal, speedLocal,
                            silenceDuration: silenceLocal, cancellationToken: ct, runOptions: runOptionsLocal);
                    }, cancellationToken);

                    if (!callTask.Wait(SynthCallWatchdogMs))
                    {
                        // Watchdog fired. Try to terminate the in-flight Run
                        // so the orphan unwinds quickly (no-op if the wedge
                        // is below ORT's level — that's the driver's problem).
                        try { runOptions.Terminate = true; } catch { /* best-effort */ }
                        orphanedCall = callTask;

                        // Only treat a watchdog timeout as DirectML device-loss when
                        // the session actually ran on DirectML (or hang test injection).
                        // On CPU, drop the stalled session and fail with TimeoutException
                        // without falsely incrementing DeviceLossCount or latching DML off.
                        if (sessionIsGpu || injectHang)
                        {
                            throw new InvalidOperationException(
                                $"[ErrorCode:Fail] VIBESUPERTONIC_TEST_DEVICE_LOSS — synth watchdog timeout after {SynthCallWatchdogMs} ms (treating as device-loss for recovery)");
                        }
                        runOptionsTransferred = true;
                        DisposeSharedTtsLocked(waitBeforeDispose: orphanedCall, runOptionsToDispose: runOptions);
                        throw new TimeoutException($"CPU synthesis watchdog timeout after {SynthCallWatchdogMs} ms.");
                    }

                    var (wav, _) = callTask.Result;
                    return FloatToInt16(wav);
                }
                catch (Exception ex) when (cancellationToken.IsCancellationRequested && IsOrWrapsOnnxTermination(ex))
                {
                    throw new OperationCanceledException("Synthesis cancelled.", ex, cancellationToken);
                }
                catch (Exception ex) when (IsDeviceLoss(ex))
                {
                    firstLoss ??= ex;
                    bool latchNow = RecordLossAndShouldLatch();
                    bool wasAlreadyLatched = _useDmlLatchedOff;

                    // Latch is a process-global health signal. Set it whenever
                    // the window says we should — independent of who did the
                    // dispose. The predecessor scoped this to a ReferenceEquals
                    // branch, which silently dropped the decision under any
                    // race; the latch then never tripped on subsequent utterances
                    // and the user would loop through repeated device-losses
                    // wondering why GPU never disabled itself.
                    if (latchNow) _useDmlLatchedOff = true;

                    // We hold the gate, so _sharedTts is still the session we
                    // just used (no other thread can have swapped it). Drop it,
                    // deferring disposal until orphanedCall finishes if it timed out (#113).
                    if (orphanedCall is not null)
                    {
                        runOptionsTransferred = true;
                        DisposeSharedTtsLocked(waitBeforeDispose: orphanedCall, runOptionsToDispose: runOptions);
                    }
                    else
                    {
                        DisposeSharedTtsLocked();
                    }

                    string shortMsg = ex.Message ?? "";
                    if (shortMsg.Length > 160) shortMsg = shortMsg.Substring(0, 157) + "…";
                    _lastDeviceEvent = latchNow
                        ? (wasAlreadyLatched
                            ? $"DirectML device-loss while latched off (#{_deviceLossCount}). Retrying on CPU. [{shortMsg}]"
                            : $"DirectML device-loss (×{_deviceLossCount} in {LossLatchWindowMs / 1000}s). GPU disabled for this process — falling back to CPU. Click \"Reset selected\" to re-enable GPU. [{shortMsg}]")
                        : $"DirectML device-loss caught (#{_deviceLossCount}). Rebuilding on CPU for this retry — next utterance may retry GPU. [{shortMsg}]";

                    // Fall through to the next loop iteration. The lock will be
                    // released as we exit this lock block, giving other threads
                    // (including a queued reset) a chance to make progress before
                    // we re-acquire and rebuild. forceCpu=true on the retry
                    // iteration forces CPU even when the persistent latch is off,
                    // so a transient one-off loss doesn't stall the host.
                }
                finally
                {
                    if (runOptions is not null && !runOptionsTransferred)
                    {
                        if (orphanedCall is not null && !orphanedCall.IsCompleted)
                        {
                            var ro = runOptions;
                            _ = orphanedCall.ContinueWith(_ => { try { ro.Dispose(); } catch { } }, TaskScheduler.Default);
                        }
                        else
                        {
                            try { runOptions.Dispose(); } catch { }
                        }
                    }
                }
            }
        }
        // Both attempts failed. firstLoss is the original device-loss; surface it
        // so the operator sees the underlying DXGI code in engine.log.
        throw new InvalidOperationException(
            "DirectML device-loss recovery failed after one CPU retry.", firstLoss);
    }

    // SanitizeForSynth and the three-pass chunker moved to VibeSuperTonic.Core.Text
    // (TextSanitizer, SentenceChunker). Both were pure text work in a class that is
    // otherwise DirectML device-loss machinery, and the Linux daemon needs both
    // while needing none of the rest — R-12. Callers use SentenceChunker.Chunk
    // directly; a forwarding shim here would just be a second name for it.
    //
    // SanitizeForSynth's old doc comment claimed the offset drift from stripping
    // was "not user-observable". That was true only because nothing highlighted
    // words accurately enough to notice. TextOffsetMap tracks it now; see R-2.

    /// <summary>
    /// Kick off background ONNX model + style loading so the first Speak doesn't pay the cost.
    /// Safe to call multiple times — load is idempotent.
    /// </summary>
    public Task PreloadAsync() => Task.Run(() =>
    {
        try
        {
            GetSharedTts(out string baseDir);
            EnsureStyleLoaded(baseDir);
        }
        catch { /* ignore — Speak will surface real errors */ }
    });

    /// <summary>
    /// Voice-agnostic pre-warm of the shared ONNX models. Safe to call from static init —
    /// no voice id required because the heavy 380 MB load is shared. Per-voice Style files
    /// are tiny and load on first use.
    /// </summary>
    public static Task PreloadSharedAsync() => Task.Run(() =>
    {
        try { GetSharedTts(out _); }
        catch { /* swallow — first real Speak will report */ }
    });

    // The local FloatToInt16 was a character-for-character duplicate of
    // AudioBuffer.FloatToPcm16, which the Linux backend already calls. Two copies
    // of the clamp-and-scale is exactly the drift Core exists to prevent: the two
    // platforms would render the same model to subtly different PCM the first
    // time one of them changed rounding or clipping.
    private static short[] FloatToInt16(float[] wav) => AudioBuffer.FloatToPcm16(wav);

    public int SampleRate
    {
        get
        {
            var tts = GetSharedTts(out _);
            return tts.SampleRate;
        }
    }
}
