using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Onnx.Shared;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Pluggable multi-engine synthesizer registry with lock-free ONNX session loading
/// outside <c>_gate</c>, RAM-budgeted LRU eviction, context-aware idle unloading,
/// and exact <see cref="EngineLease"/> pinning across all engines.
/// </summary>
public class EngineRegistry : IStreamingSynthesizer
{
    public const int DefaultMaxResidentModelMb64 = 2560;
    public const int DefaultMaxResidentModelMb32 = 750;
    public const int DefaultIdleUnloadSeconds = 300;
    public static readonly TimeSpan SpeechdSuppressionWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan IdleSweepInterval = TimeSpan.FromSeconds(30);

    public static int DefaultMaxResidentModelMb =>
        Environment.Is64BitProcess ? DefaultMaxResidentModelMb64 : DefaultMaxResidentModelMb32;

    public readonly record struct Selection(bool Changed, int SampleRate, string? Error, bool NeedsIdle = false);

    private readonly RegistrySharedState _state;
    private readonly MemoryBudgetManager _memory;
    private readonly EngineSlotManager _slotManager;
    private readonly Func<VoiceEngine, string?, IReadOnlyList<PreloadWarmupStep>>? _resolveWarmupSteps;
    private readonly Timer? _idleTimer;

    internal TimeSpan BackgroundDisposeDrainTimeout { get; set; } = BackgroundWorkTracker.DefaultDrainTimeout;

    public EngineRegistry(
        Func<SpeechStateProbe> sessionIdle, Action<string> log,
        Func<int>? maxResidentModelMb = null, Func<int>? idleUnloadSeconds = null,
        Func<string, string?>? precisionForVoice = null, Func<long>? nowMs = null,
        bool evictPreviousSlotOnSelect = false, bool startIdleTimer = true,
        Func<VoiceEngine, string?, IReadOnlyList<PreloadWarmupStep>>? resolveWarmupSteps = null,
        params IEngineProvider[] providers)
    {
        ArgumentNullException.ThrowIfNull(sessionIdle);
        ArgumentNullException.ThrowIfNull(log);
        var nowFn = nowMs ?? (() => Environment.TickCount64);
        _resolveWarmupSteps = resolveWarmupSteps;
        _state = new RegistrySharedState
        {
            Owner = this, SessionIdle = sessionIdle, Log = log, NowMs = nowFn,
            MaxResidentModelMb = maxResidentModelMb ?? (() => DefaultMaxResidentModelMb),
            IdleUnloadSeconds = idleUnloadSeconds ?? (() => DefaultIdleUnloadSeconds),
            PrecisionForVoice = precisionForVoice ?? (_ => null),
            EvictPreviousSlotOnSelect = evictPreviousSlotOnSelect, LastActivityMs = nowFn(),
        };
        _memory = new MemoryBudgetManager(_state);
        _slotManager = new EngineSlotManager(_state, _memory);

        if (providers is not null)
            foreach (var p in providers) if (p is not null) _state.Providers[p.Engine] = p;

        if (startIdleTimer)
        {
            _idleTimer = new Timer(_ =>
            {
                try { SweepIdleNow(); }
                catch { /* background sweep must never throw unobserved */ }
            }, null, IdleSweepInterval, IdleSweepInterval);
        }
    }

    public void RegisterProvider(IEngineProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (_state.Gate) { ObjectDisposedException.ThrowIf(_state.Disposed, this); _state.Providers[provider.Engine] = provider; }
    }

    public bool TryGetProvider(VoiceEngine engine, out IEngineProvider provider)
    {
        lock (_state.Gate) return _state.Providers.TryGetValue(engine, out provider!);
    }

    public bool SupportsBenchmark(VoiceEngine engine) =>
        TryGetProvider(engine, out var provider) && provider.SupportsBenchmark;

    public ISynthesizer CreateForBenchmark(VoiceId voice, string? precision, int intraOpThreads, string provider)
    {
        var (engProvider, error) = _slotManager.ResolveProvider(voice);
        if (engProvider is null) throw new InvalidOperationException(error ?? $"No engine provider found for '{voice}'.");
        return engProvider.CreateForBenchmark(voice, precision, intraOpThreads, provider);
    }

    public bool RetireStaleSlotsWhenIdle() => _slotManager.RetireStaleSlotsWhenIdle();
    public void InvalidateStores() => _slotManager.InvalidateStores();

    public (ExecutionDecision? Decision, int InterOpThreads) ResolveExecutionFor(VoiceEngine engine, string? precision = null)
    {
        IEngineProvider? provider;
        lock (_state.Gate) _state.Providers.TryGetValue(engine, out provider);
        if (provider is not null && provider.ResolveExecution(precision) is { } dec)
            return (dec, provider.ResolveInterOpThreads());
        lock (_state.Gate)
            foreach (var slot in _state.Slots.Values)
                if (slot.Engine == engine && slot.Synth is IExecutionDecisionSource src)
                    return (src.CurrentDecision, src.InterOpThreads);
        return (null, 0);
    }

    public bool NotifyVoiceInstalled(VoiceEngine engine, string voiceId, Action<string>? progress = null) =>
        TryGetProvider(engine, out var provider)
        && provider.OnPostInstall(voiceId, progress, usesExternal => _memory.PinExternalDisposable(engine, usesExternal));

    public void NotifyBeforeVoiceRemove(VoiceEngine engine, string bareVoice)
    {
        if (TryGetProvider(engine, out var provider)) provider.OnBeforeRemove(bareVoice);
    }

    public string Engine { get { lock (_state.Gate) return _state.CurrentEngine is { } eng ? EngineCapabilities.KeyFor(eng) : ""; } }
    public VoiceEngine? ActiveEngine { get { lock (_state.Gate) return _state.CurrentEngine; } }
    public string? ActiveVoice { get { lock (_state.Gate) return _state.CurrentEngine is null ? null : _state.CurrentVoiceBare; } }
    public int MaxResidentModelMb => Math.Max(0, _state.MaxResidentModelMb());
    public int ResidentModelMb { get { lock (_state.Gate) return _memory.ComputeResidentModelMbLocked(); } }

    public IReadOnlyList<string> LoadedEnginesSnapshot
    {
        get
        {
            lock (_state.Gate)
            {
                var list = new List<string>(_state.Slots.Count + 2);
                foreach (var p in _state.Providers.Values.OrderBy(x => x.ExternalResidentName, StringComparer.OrdinalIgnoreCase))
                    if (p.IsExternalResident()) list.Add(p.ExternalResidentName);
                foreach (var slot in _state.Slots.Values.OrderBy(s => s.SlotKey, StringComparer.OrdinalIgnoreCase))
                    list.Add(slot.SlotKey);
                return list;
            }
        }
    }

    public void NotifySpeechdActivity() { lock (_state.Gate) _state.BumpActivityLocked(isSpeechd: true); }

    public static string StartupVoice(string? voiceOverride, HostConfig config) =>
        string.IsNullOrWhiteSpace(voiceOverride) ? config.ConfiguredVoice : voiceOverride.Trim();

    public Selection Select(string? requestedId) => _slotManager.SelectCore(requestedId, pin: false, out _, shouldAbort: null);
    internal Selection Select(string? requestedId, Func<bool>? shouldAbort) => _slotManager.SelectCore(requestedId, pin: false, out _, shouldAbort);
    public Selection Select(string? requestedId, out EngineLease? lease) => _slotManager.SelectCore(requestedId, pin: true, out lease, shouldAbort: null);
    internal Selection Select(string? requestedId, out EngineLease? lease, Func<bool>? shouldAbort) => _slotManager.SelectCore(requestedId, pin: true, out lease, shouldAbort);
    public Selection SelectAtStartup(string? voiceId) => SelectAtStartup(voiceId, shouldAbort: null);
    internal Selection SelectAtStartup(string? voiceId, Func<bool>? shouldAbort) => _slotManager.SelectAtStartup(voiceId, shouldAbort);

    public string? ValidateVoice(string? requestedId)
    {
        lock (_state.Gate) { if (_state.Disposed) return "the engine registry has been shut down"; }
        if (!VoiceId.TryParse(requestedId, out var parsed))
        {
            lock (_state.Gate) return _state.Providers.Count > 0 ? null : "no engine provider is registered.";
        }
        var (provider, error) = _slotManager.ResolveProvider(parsed);
        return error ?? (provider is null ? $"voice '{requestedId}' is not installed." : null);
    }

    public EngineLease? PinVoice(string requestedId) => PinVoice(requestedId, out _);

    public EngineLease? PinVoice(string requestedId, out string? error)
    {
        error = null;
        if (!VoiceId.TryParse(requestedId, out var parsed)) { error = $"voice '{requestedId}' is not installed."; return null; }
        var (provider, resolveError) = _slotManager.ResolveProvider(parsed);
        if (provider is null || resolveError is not null) { error = resolveError ?? $"voice '{requestedId}' is not installed."; return null; }
        try { return _slotManager.GetOrLoadSlotAndPin(provider, parsed, _state.PrecisionForVoice(requestedId), pinVoice: true); }
        catch (Exception ex) { error = $"the voice '{requestedId}' could not be loaded — {ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}"; return null; }
    }

    public int SweepIdleNow() => _memory.SweepIdleNow();

    public static double ProcessResidentMb() => MemoryBudgetManager.ProcessResidentMb();
    internal static double ProcessResidentMb(Func<string?>? readStatmLine) => MemoryBudgetManager.ProcessResidentMb(readStatmLine);
    internal static bool TryParseProcStatmResidentMb(string? line, long pageSizeBytes, out double residentMb) =>
        MemoryBudgetManager.TryParseProcStatmResidentMb(line, pageSizeBytes, out residentMb);

    internal static bool TryConfigureGlobalOrtThreadPoolIfOptedIn(
        int intraOpThreads, int interOpThreads = 1, bool allowSpinning = true, Action<string>? log = null)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("VST_ORT_GLOBAL_POOL")?.Trim(), "1", StringComparison.Ordinal))
            return false;
        bool ok = OrtSessionFactory.TryInitializeGlobalThreadPool(intraOpThreads, Math.Max(1, interOpThreads), allowSpinning);
        log?.Invoke(ok
            ? $"ort: initialized global thread pool (intra={intraOpThreads}, inter={Math.Max(1, interOpThreads)})"
            : "ort: global thread pool opt-in requested (VST_ORT_GLOBAL_POOL=1), but OrtEnv was already created");
        return ok;
    }

    public bool UnloadVoice(string voiceId, bool unloadSharedSlot = true)
    {
        if (!VoiceId.TryParse(voiceId, out var parsed)) return false;
        IEngineProvider? resolved = parsed.Engine == VoiceEngine.Unspecified ? _slotManager.ResolveProvider(parsed).Provider : null;
        VoiceEngine targetEngine = parsed.Engine != VoiceEngine.Unspecified ? parsed.Engine : resolved?.Engine ?? VoiceEngine.Unspecified;
        return targetEngine != VoiceEngine.Unspecified && _memory.UnloadVoiceCore(targetEngine, parsed.Bare, unloadSharedSlot);
    }

    public bool IsRendering(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return false;
        if (VoiceId.TryParse(voiceId, out var parsed))
        {
            lock (_state.Gate)
                return parsed.Engine != VoiceEngine.Unspecified
                    ? _state.PinnedVoices.ContainsKey((parsed.Engine, parsed.Bare))
                    : _state.PinnedVoices.Keys.Any(k => string.Equals(k.Bare, parsed.Bare, StringComparison.OrdinalIgnoreCase));
        }
        string trimmed = voiceId.Trim();
        lock (_state.Gate) return _state.PinnedVoices.Keys.Any(k => string.Equals(k.Bare, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsEngineRendering(VoiceEngine engine) { lock (_state.Gate) return _state.PinnedEngineRenders.GetValueOrDefault(engine) > 0; }

    public int SampleRate
    {
        get
        {
            ISynthesizer? cur; int cached;
            lock (_state.Gate) { cur = _state.Current; cached = _state.CurrentSampleRate; }
            return cached > 0 ? cached : (cur is not null ? cur.SampleRate : 0);
        }
    }

    public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
        SynthesizeDetailed(text, options, cancellationToken).Pcm;

    public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        Volatile.Write(ref _state.LastActivityMs, _state.NowMs());
        using var lease = AcquireLeaseForOptions(options);
        return lease.SynthesizePinnedDetailed(text, options, cancellationToken);
    }

    internal short[] SynthesizeWithRate(string text, SynthesisOptions options, out int sampleRate, CancellationToken cancellationToken = default)
    {
        var result = SynthesizeDetailed(text, options, cancellationToken);
        sampleRate = result.SampleRate;
        return result.Pcm;
    }

    public bool CanStream(SynthesisOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        VoiceEngine target = EngineForOptions(options);
        string? precision = _state.PrecisionForVoice(VoiceIdForOptions(options, target).ToString());
        ISynthesizer? synthToProbe = null;
        bool pinned = false, providerSupports = false;
        lock (_state.Gate)
        {
            if (_state.Disposed) return false;
            if (_state.Providers.TryGetValue(target, out var provider))
            {
                string slotKey = provider.SlotKey(VoiceIdForOptions(options, target), precision);
                if (_state.Slots.TryGetValue(slotKey, out var slot))
                {
                    synthToProbe = slot.Synth;
                    _state.Pins[slot.Synth] = _state.Pins.GetValueOrDefault(slot.Synth) + 1;
                    pinned = true;
                }
                else providerSupports = provider.SupportsStreaming;
            }
        }
        if (synthToProbe is null) return providerSupports;
        try { return synthToProbe is IStreamingSynthesizer s && s.CanStream(options); }
        finally { if (pinned) _memory.Release(synthToProbe, voice: null); }
    }

    public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
        string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        Volatile.Write(ref _state.LastActivityMs, _state.NowMs());
        using var lease = AcquireLeaseForOptions(options);
        await foreach (var block in lease.SynthesizePinnedStreamAsync(text, options, cancellationToken).WithCancellation(cancellationToken))
            yield return block;
    }

    private EngineLease AcquireLeaseForOptions(SynthesisOptions options)
    {
        VoiceEngine engine = EngineForOptions(options);
        IEngineProvider? provider;
        lock (_state.Gate) { ObjectDisposedException.ThrowIf(_state.Disposed, this); _state.Providers.TryGetValue(engine, out provider); }
        if (provider is null)
            throw new InvalidOperationException($"{EngineCapabilities.ForOrNull(engine)?.DisplayName ?? engine.ToString()} engine is not available.");
        var voiceId = VoiceIdForOptions(options, engine);
        if (!provider.OwnsVoice(voiceId))
            throw new InvalidOperationException($"{provider.Descriptor.DisplayName} voice '{voiceId.Bare}' is not installed.");
        return _slotManager.GetOrLoadSlotAndPin(provider, voiceId, _state.PrecisionForVoice(voiceId.ToString()), pinVoice: true);
    }

    internal string? SlotKeyForOptions(SynthesisOptions options) => SlotKeyForOptions(options, EngineForOptions(options));

    private string? SlotKeyForOptions(SynthesisOptions options, VoiceEngine engine)
    {
        IEngineProvider? provider;
        lock (_state.Gate) _state.Providers.TryGetValue(engine, out provider);
        if (provider is null) return null;
        var vid = VoiceIdForOptions(options, engine);
        return provider.SlotKey(vid, _state.PrecisionForVoice(vid.ToString()));
    }

    private VoiceEngine EngineForOptions(SynthesisOptions options)
    {
        if (VoiceId.TryParse(options.VoiceId, out var vid) && vid.Engine != VoiceEngine.Unspecified) return vid.Engine;
        VoiceEngine byType = options switch
        {
            SupertonicOptions => VoiceEngine.Supertonic, PiperOptions => VoiceEngine.Piper,
            KokoroOptions => VoiceEngine.Kokoro, PhononOptions => VoiceEngine.Phonon,
            BlueTtsOptions => VoiceEngine.BlueTts, _ => VoiceEngine.Unspecified,
        };
        if (byType != VoiceEngine.Unspecified) return byType;
        if (!string.IsNullOrWhiteSpace(options.VoiceId) && VoiceId.TryParse(options.VoiceId, out var bareVid))
            if (_slotManager.ResolveProvider(bareVid).Provider is { } prov) return prov.Engine;
        throw new ArgumentOutOfRangeException(nameof(options), options.GetType().Name, "Unsupported SynthesisOptions type.");
    }

    private static VoiceId VoiceIdForOptions(SynthesisOptions options, VoiceEngine engine) => new(engine, VoiceId.Parse(options.VoiceId).Bare);

    public async Task PreloadAsync(CancellationToken cancellationToken = default)
    {
        ISynthesizer? current; VoiceEngine activeEngine; IEngineProvider? provider = null;
        string? activeVoiceBare; VoiceEngine? pinnedExternal = null;
        IDisposable preloadScope; CancellationTokenSource linkedCts;
        lock (_state.Gate)
        {
            ObjectDisposedException.ThrowIf(_state.Disposed, this);
            current = _state.Current;
            if (current is null || _state.CurrentEngine is not { } eng) return;

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _state.DisposeCts.Token);
            preloadScope = _state.BackgroundWork.EnterScope();
            activeEngine = eng; activeVoiceBare = _state.CurrentVoiceBare;
            _state.Providers.TryGetValue(activeEngine, out provider);
            _state.Pins[current] = _state.Pins.GetValueOrDefault(current) + 1;
            bool usesExternal = _state.CurrentSlotKey is not null && _state.Slots.TryGetValue(_state.CurrentSlotKey, out var curSlot) && curSlot.UsesExternalResource;
            _state.BumpActivityLocked(externalEngine: usesExternal ? activeEngine : null);
            if (usesExternal)
            {
                _state.PinnedExternals[activeEngine] = _state.PinnedExternals.GetValueOrDefault(activeEngine) + 1;
                _state.RetiredExternals.Remove(activeEngine);
                pinnedExternal = activeEngine;
            }
        }

        CancellationToken token = linkedCts.Token;
        try
        {
            await current.PreloadAsync(token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ISynthesizer inner = current is IExecutionDecisionSource src ? src.InnerSynthesizer : current;
            if (provider is not null && !token.IsCancellationRequested)
            {
                try { await Task.Run(() => provider.WarmSlotAfterPreload(activeVoiceBare, inner, token), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (_state.DisposeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { return; }
            }

            IReadOnlyList<PreloadWarmupStep>? steps = _resolveWarmupSteps?.Invoke(activeEngine, activeVoiceBare);
            if (steps is null && provider is not null && !string.IsNullOrWhiteSpace(activeVoiceBare))
            {
                var desc = provider.Descriptor;
                steps = provider.BuildStartupWarmupSteps(new WarmupContext(
                    activeVoiceBare, desc.SupportedLanguages.FirstOrDefault() ?? "en", desc.DefaultSteps, 1.0f, desc.SupportsCfgScale ? 4.0f : 0f, false));
            }
            if (steps is not { Count: > 0 }) return;

            foreach (var step in steps)
            {
                token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _state.Disposed) || _state.SessionIdle() != SpeechStateProbe.Idle) break;
                if (step.GpuOnly && !IsRunningOnGpu(current, activeEngine)) continue;
                try
                {
                    if (current is ResilientSynthesizer resilient)
                        await Task.Run(() => resilient.Warmup(step.Text, step.Options, token), token).ConfigureAwait(false);
                    else
                        await Task.Run(() => _ = current.SynthesizeDetailed(step.Text, step.Options, token), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch { /* non-fatal */ }
            }
        }
        finally { _memory.Release(current, voice: null, pinnedExternal); linkedCts.Dispose(); preloadScope.Dispose(); }
    }

    private bool IsRunningOnGpu(ISynthesizer current, VoiceEngine activeEngine) =>
        current is IExecutionDecisionSource execSrc
            ? ExecutionProviders.IsGpu(execSrc.CurrentDecision.Provider)
            : (ResolveExecutionFor(activeEngine).Decision is { } dec && ExecutionProviders.IsGpu(dec.Provider));

    public void Dispose()
    {
        List<ISynthesizer> release = []; IEngineProvider[] providers;
        lock (_state.Gate)
        {
            if (_state.Disposed) return;
            _state.Disposed = true;
            providers = _state.Providers.Values.ToArray();
            foreach (var slot in _state.Slots.Values) if (slot.OwnedByRegistry) release.Add(slot.Synth);
            _state.Slots.Clear(); release.AddRange(_state.Retired); _state.Retired.Clear();
            _state.Pins.Clear(); _state.PinnedVoices.Clear(); _state.PinnedEngineRenders.Clear();
            _state.PinnedExternals.Clear(); _state.RetiredExternals.Clear(); _state.ClearCurrentLocked();
        }
        try { _state.DisposeCts.Cancel(); } catch { }
        foreach (var p in providers) { try { p.DrainBackgroundWork(BackgroundDisposeDrainTimeout); } catch { } }
        if (_idleTimer is not null)
        {
            try { using var done = new ManualResetEvent(false); if (_idleTimer.Dispose(done)) done.WaitOne(BackgroundDisposeDrainTimeout); }
            catch { }
        }
        bool drained = _state.BackgroundWork.Drain(BackgroundDisposeDrainTimeout);
        foreach (var synth in release) { try { synth.Dispose(); } catch { } }
        if (drained) { try { _state.DisposeCts.Dispose(); } catch { } }
    }

    /// <summary>One render's pinned hold on a specific engine instance.</summary>
    public sealed class EngineLease : ISynthesizer, IStreamingSynthesizer
    {
        private readonly EngineRegistry _owner;
        private readonly VoiceEngine _engineKind;
        private readonly string? _voice;
        private readonly string? _slotKey;
        private readonly bool _pinsExternal;
        private ISynthesizer? _engine;

        internal EngineLease(EngineRegistry owner, ISynthesizer engine, VoiceEngine engineKind, string? voice, int sampleRate, string? slotKey, bool pinsExternal)
        {
            _owner = owner; _engine = engine; _engineKind = engineKind; _voice = voice; _slotKey = slotKey; _pinsExternal = pinsExternal; SampleRate = sampleRate;
        }

        public int SampleRate { get; }

        private bool MatchesPinned(SynthesisOptions options)
        {
            if (VoiceId.TryParse(options.VoiceId, out var parsed))
            {
                if (parsed.Engine != VoiceEngine.Unspecified)
                {
                    if (parsed.Engine != _engineKind) return false;
                    string? qualifiedKey = _owner.SlotKeyForOptions(options, _engineKind);
                    return qualifiedKey is not null && string.Equals(qualifiedKey, _slotKey, StringComparison.OrdinalIgnoreCase);
                }
                bool isBuiltIn = _engineKind is VoiceEngine.Supertonic or VoiceEngine.Piper or VoiceEngine.Kokoro or VoiceEngine.Phonon or VoiceEngine.BlueTts;
                if (!isBuiltIn && !string.IsNullOrWhiteSpace(_voice) && string.Equals(parsed.Bare, _voice, StringComparison.OrdinalIgnoreCase)) return true;
            }
            string? targetKey = _owner.SlotKeyForOptions(options);
            return targetKey is not null && string.Equals(targetKey, _slotKey, StringComparison.OrdinalIgnoreCase);
        }

        public bool CanStream(SynthesisOptions options) =>
            MatchesPinned(options) ? (_engine is IStreamingSynthesizer s && s.CanStream(options)) : _owner.CanStream(options);

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            SynthesizeDetailed(text, options, cancellationToken).Pcm;

        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken cancellationToken = default)
        {
            var engine = _engine ?? throw new ObjectDisposedException(nameof(EngineLease));
            if (!MatchesPinned(options)) return _owner.SynthesizeDetailed(text, options, cancellationToken);
            _owner._state.TouchLeaseActivity(_slotKey, _engineKind, _pinsExternal);
            return engine.SynthesizeDetailed(text, options, cancellationToken);
        }

        internal SynthesisResult SynthesizePinnedDetailed(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
            (_engine ?? throw new ObjectDisposedException(nameof(EngineLease))).SynthesizeDetailed(text, options, cancellationToken);

        public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
            string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var engine = _engine ?? throw new ObjectDisposedException(nameof(EngineLease));
            if (!MatchesPinned(options))
            {
                await foreach (var block in _owner.SynthesizeStreamAsync(text, options, cancellationToken).WithCancellation(cancellationToken)) yield return block;
                yield break;
            }
            _owner._state.TouchLeaseActivity(_slotKey, _engineKind, _pinsExternal);
            await foreach (var block in SynthesizeStreamWithEngineAsync(engine, text, options, cancellationToken).WithCancellation(cancellationToken)) yield return block;
        }

        internal async IAsyncEnumerable<StreamingAudioBlock> SynthesizePinnedStreamAsync(
            string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var engine = _engine ?? throw new ObjectDisposedException(nameof(EngineLease));
            await foreach (var block in SynthesizeStreamWithEngineAsync(engine, text, options, cancellationToken).WithCancellation(cancellationToken)) yield return block;
        }

        private static async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamWithEngineAsync(
            ISynthesizer engine, string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (engine is IStreamingSynthesizer streaming && streaming.CanStream(options))
            {
                await foreach (var block in streaming.SynthesizeStreamAsync(text, options, cancellationToken).WithCancellation(cancellationToken)) yield return block;
                yield break;
            }
            var result = engine.SynthesizeDetailed(text, options, cancellationToken);
            yield return new StreamingAudioBlock(result.Pcm, result.SampleRate, IsFinal: true, result.WordTimings);
        }

        public Task PreloadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
            var engine = Interlocked.Exchange(ref _engine, null);
            if (engine is not null)
                _owner._memory.Release(engine, _voice, _pinsExternal ? _engineKind : null, _slotKey, touchActivity: true, engineKind: _engineKind);
        }
    }
}
