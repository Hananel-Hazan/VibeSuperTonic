using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Daemon;

internal sealed class LoadedSlot
{
    public required string SlotKey { get; init; }
    public required VoiceEngine Engine { get; init; }
    public required string? BareVoice { get; init; }
    public required ISynthesizer Synth { get; init; }
    public int SampleRate;
    public required int EstimatedRamMb { get; init; }
    public required bool OwnedByRegistry { get; init; }
    public required bool UsesExternalResource { get; set; }
    public required bool SharesSingleSlot { get; init; }
    public required string Precision { get; init; }
    public string? InitialExecutionSignature { get; init; }
    public long LastUsedMs;

    public string? CurrentExecutionSignature =>
        Synth is IExecutionDecisionSource src
            ? FormatExecutionSignature(src.CurrentDecision, src.InterOpThreads)
            : InitialExecutionSignature;

    public static string? FormatExecutionSignature(ExecutionDecision? decision, int interOp) =>
        decision is null ? null : $"{decision.Provider}|{decision.Threads}|{interOp}";
}

internal enum SlotAcquireMode { SelectAndActivate, BindDeferredStartup, PinLeaseOnly }

internal readonly record struct SlotAcquireResult(EngineRegistry.Selection Selection, EngineRegistry.EngineLease? Lease);

internal sealed class EngineSlotManager(RegistrySharedState state, MemoryBudgetManager memory)
{
    private const int MaxCommitStoreRetries = 8;
    private readonly RegistrySharedState _state = state;
    private readonly MemoryBudgetManager _memory = memory;

    public static string? ComputeExecutionSignature(IEngineProvider provider, string? precision)
    {
        var dec = provider.ResolveExecution(precision);
        return dec is null ? null : LoadedSlot.FormatExecutionSignature(dec, provider.ResolveInterOpThreads());
    }

    public bool TryRetireStaleSlotLocked(LoadedSlot slot, string? wantedExecSig)
    {
        if (wantedExecSig is null) return false;
        string? curSig = slot.CurrentExecutionSignature;
        if (curSig is null || string.Equals(curSig, wantedExecSig, StringComparison.Ordinal)) return false;
        if (_state.Pins.ContainsKey(slot.Synth)) return false;
        if (ReferenceEquals(_state.Current, slot.Synth) && _state.SessionIdle() != SpeechStateProbe.Idle) return false;

        _state.Slots.Remove(slot.SlotKey);
        if (ReferenceEquals(_state.Current, slot.Synth)) _state.ClearCurrentLocked();
        if (slot.OwnedByRegistry) _memory.DisposeOffGate(slot.Synth, $"rebuilding {slot.SlotKey} for new execution policy");
        _state.Log($"engine: rebuilding '{slot.SlotKey}' ({curSig} -> {wantedExecSig})");
        return true;
    }

    public bool RetireStaleSlotsWhenIdle()
    {
        if (_state.SessionIdle() != SpeechStateProbe.Idle) return false;
        (LoadedSlot Slot, IEngineProvider Provider)[] snapshot;
        lock (_state.Gate)
        {
            if (_state.Disposed || _state.Slots.Count == 0) return false;
            var list = new List<(LoadedSlot, IEngineProvider)>(_state.Slots.Count);
            foreach (var slot in _state.Slots.Values)
                if (_state.Providers.TryGetValue(slot.Engine, out var prov)) list.Add((slot, prov));
            snapshot = list.ToArray();
        }
        var wanted = new (LoadedSlot Slot, string? Sig)[snapshot.Length];
        for (int i = 0; i < snapshot.Length; i++)
            wanted[i] = (snapshot[i].Slot, ComputeExecutionSignature(snapshot[i].Provider, snapshot[i].Slot.Precision));
        bool retiredAny = false;
        lock (_state.Gate)
        {
            if (_state.Disposed || _state.SessionIdle() != SpeechStateProbe.Idle) return false;
            foreach (var (slot, sig) in wanted)
                if (_state.Slots.TryGetValue(slot.SlotKey, out var live) && ReferenceEquals(live, slot) && TryRetireStaleSlotLocked(slot, sig))
                    retiredAny = true;
        }
        return retiredAny;
    }

    public void InvalidateStores()
    {
        IEngineProvider[] providers;
        (string SlotKey, VoiceEngine Engine, string? BareVoice)[] slotSnapshots;
        lock (_state.Gate)
        {
            providers = _state.Providers.Values.ToArray();
            slotSnapshots = _state.Slots.Values.Select(s => (s.SlotKey, s.Engine, s.BareVoice)).ToArray();
        }
        foreach (var p in providers) p.InvalidateStore();
        var refreshed = new List<(string SlotKey, bool UsesExternal)>(slotSnapshots.Length);
        foreach (var snap in slotSnapshots)
        {
            var prov = providers.FirstOrDefault(p => p.Engine == snap.Engine);
            if (prov is not null)
                refreshed.Add((snap.SlotKey, prov.UsesExternalResource(new VoiceId(snap.Engine, snap.BareVoice ?? ""))));
        }
        lock (_state.Gate)
        {
            foreach (var (slotKey, usesExt) in refreshed)
                if (_state.Slots.TryGetValue(slotKey, out var slot)) slot.UsesExternalResource = usesExt;
            Interlocked.Increment(ref _state.StoreMutationGeneration);
        }
    }

    public IEngineProvider? SelectDefaultProviderLocked() =>
        _state.Providers.Count == 0 ? null : _state.Providers.Values.OrderBy(p => p.IsInstalled ? 0 : 1).ThenBy(p => p.UnqualifiedPriority).FirstOrDefault();

    public IEngineProvider? SelectFallbackProviderLocked() =>
        _state.Providers.Count == 0 ? null :
        _state.Providers.Values.Where(static p => p.IsInstalled).OrderBy(static p => p.OwnsFallbackUnqualified ? 0 : 1).ThenBy(static p => p.UnqualifiedPriority).FirstOrDefault()
        ?? _state.Providers.Values.FirstOrDefault(static p => p.OwnsFallbackUnqualified)
        ?? SelectDefaultProviderLocked();

    public (IEngineProvider? Provider, string? Error) ResolveProvider(VoiceId voice)
    {
        lock (_state.Gate)
        {
            if (voice.Engine != VoiceEngine.Unspecified)
            {
                if (!_state.Providers.TryGetValue(voice.Engine, out var explicitProv))
                    return (null, $"{EngineCapabilities.ForOrNull(voice.Engine)?.DisplayName ?? voice.Engine.ToString()} engine is not available.");
                return explicitProv.OwnsVoice(voice) ? (explicitProv, null) : (null, $"{explicitProv.Descriptor.DisplayName} voice '{voice.Bare}' is not installed.");
            }
            foreach (var p in _state.Providers.Values.OrderBy(static x => x.UnqualifiedPriority))
                if (!p.OwnsFallbackUnqualified && p.OwnsVoice(voice)) return (p, null);
            foreach (var p in _state.Providers.Values.OrderBy(static x => x.UnqualifiedPriority))
                if (p.OwnsFallbackUnqualified && p.OwnsVoice(voice)) return (p, null);
            if (!_state.Providers.Values.Any(static x => !x.OwnsFallbackUnqualified && x.IsInstalled))
            {
                var fb = _state.Providers.Values.Where(static x => x.OwnsFallbackUnqualified).OrderBy(static x => x.UnqualifiedPriority).FirstOrDefault();
                if (fb is not null) return (fb, null);
            }
            return (null, $"voice '{voice.Bare}' is not installed.");
        }
    }

    public EngineRegistry.Selection SelectAtStartup(string? voiceId, Func<bool>? shouldAbort)
    {
        if (shouldAbort?.Invoke() == true) return new(false, 0, null, NeedsIdle: true);
        VoiceId? requested = VoiceId.TryParse(voiceId, out var parsed) ? parsed : null;
        IEngineProvider? provider;
        string? resolveError = null;
        VoiceId effectiveId;

        if (requested is null)
        {
            lock (_state.Gate) provider = SelectDefaultProviderLocked();
            if (provider is null) return new(false, 0, "no engine provider is registered");
            effectiveId = new VoiceId(provider.Engine, provider.ResolveRepresentativeVoice() ?? "");
        }
        else
        {
            (provider, resolveError) = ResolveProvider(requested.Value);
            bool anotherInstalled = false;
            if (provider is not null && requested.Value.Engine == VoiceEngine.Unspecified && !provider.IsInstalled)
                lock (_state.Gate) anotherInstalled = _state.Providers.Values.Any(p => p.Engine != provider.Engine && p.IsInstalled);

            if (resolveError is not null || provider is null || anotherInstalled)
            {
                IEngineProvider? fallback;
                lock (_state.Gate) fallback = SelectFallbackProviderLocked();
                if (fallback is not null && fallback.IsInstalled && (provider is null || fallback.Engine != provider.Engine))
                {
                    string? rep = fallback.ResolveRepresentativeVoice();
                    if (fallback.DeferSampleRateOnStartup)
                    { _state.Log($"engine: '{voiceId ?? "(default)"}' is not installed; {fallback.Key} instead, loaded on first use"); provider = fallback; effectiveId = new(fallback.Engine, rep ?? ""); }
                    else if (!string.IsNullOrWhiteSpace(rep))
                    {
                        string qualifiedFb = VoiceId.For(fallback.Engine, rep).ToString();
                        _state.Log($"engine: '{voiceId ?? "(default)"}' is not installed; selecting {qualifiedFb} instead");
                        return shouldAbort?.Invoke() == true ? new(false, 0, null, NeedsIdle: true) : SelectCore(qualifiedFb, pin: false, out _, shouldAbort);
                    }
                    else return StartupFail(resolveError ?? $"voice '{voiceId}' is not installed.");
                }
                else if (resolveError is not null || provider is null)
                {
                    if (fallback is not null && fallback.DeferSampleRateOnStartup)
                    { _state.Log($"engine: '{voiceId}' is not installed; {fallback.Key} instead, loaded on first use"); provider = fallback; effectiveId = new(fallback.Engine, fallback.ResolveRepresentativeVoice() ?? ""); }
                    else return StartupFail(resolveError ?? $"voice '{voiceId}' is not installed.");
                }
                else effectiveId = Qualify(provider, requested.Value);
            }
            else effectiveId = Qualify(provider, requested.Value);
        }

        if (shouldAbort?.Invoke() == true) return new(false, 0, null, NeedsIdle: true);
        if (provider.DeferSampleRateOnStartup)
        {
            string? precision = string.IsNullOrWhiteSpace(effectiveId.Bare) ? null : _state.PrecisionForVoice(effectiveId.ToString());
            return AcquireOrLoadSlot(SlotAcquireMode.BindDeferredStartup, provider, effectiveId, precision, voiceId, pin: false, pinVoice: false, shouldAbort).Selection;
        }
        string? coreId = requested is null && !string.IsNullOrWhiteSpace(effectiveId.Bare) ? effectiveId.ToString() : voiceId;
        return SelectCore(coreId, pin: false, out _, shouldAbort);

        static VoiceId Qualify(IEngineProvider p, VoiceId v) => v.Engine == VoiceEngine.Unspecified ? new(p.Engine, v.Bare) : v;
        EngineRegistry.Selection StartupFail(string msg) { _state.Log($"engine: {msg}"); return new(false, 0, msg); }
    }

    public EngineRegistry.Selection SelectCore(string? requestedId, bool pin, out EngineRegistry.EngineLease? lease, Func<bool>? shouldAbort = null)
    {
        lease = null;
        if (shouldAbort?.Invoke() == true) return new(false, 0, null, NeedsIdle: true);

        VoiceId? requested = VoiceId.TryParse(requestedId, out var parsed) ? parsed : null;
        IEngineProvider? provider;
        string? resolveError;
        if (requested is null)
        {
            lock (_state.Gate) provider = SelectFallbackProviderLocked();
            resolveError = provider is null ? "no engine provider is registered." : null;
        }
        else (provider, resolveError) = ResolveProvider(requested.Value);

        if (resolveError is not null || provider is null)
        {
            string msg = resolveError ?? $"voice '{requestedId ?? "(default)"}' is not installed.";
            _state.Log($"engine: {msg}");
            return new(false, 0, msg);
        }

        VoiceId effectiveId = requested is { } req
            ? (req.Engine == VoiceEngine.Unspecified ? new(provider.Engine, req.Bare) : req)
            : new(provider.Engine, provider.ResolveRepresentativeVoice() ?? "");
        var acquired = AcquireOrLoadSlot(
            SlotAcquireMode.SelectAndActivate, provider, effectiveId,
            requestedId is null ? null : _state.PrecisionForVoice(requestedId),
            requestedId, pin, pinVoice: pin, shouldAbort);
        lease = acquired.Lease;
        return acquired.Selection;
    }

    public EngineRegistry.EngineLease GetOrLoadSlotAndPin(IEngineProvider provider, VoiceId voice, string? precision, bool pinVoice) =>
        AcquireOrLoadSlot(SlotAcquireMode.PinLeaseOnly, provider, voice, precision, voice.Bare, pin: true, pinVoice: pinVoice, shouldAbort: null).Lease!;

    internal SlotAcquireResult AcquireOrLoadSlot(
        SlotAcquireMode mode, IEngineProvider provider, VoiceId effectiveId, string? precision,
        string? requestedId, bool pin, bool pinVoice, Func<bool>? shouldAbort)
    {
        if (shouldAbort?.Invoke() == true) return Aborted();
        string targetSlotKey = provider.SlotKey(effectiveId, precision);
        if (mode != SlotAcquireMode.BindDeferredStartup
            && TryHandleExistingSlot(mode, provider, effectiveId, precision, targetSlotKey, requestedId, pin, pinVoice, insideLoadGate: false, shouldAbort, out var fast, out _, out _))
            return fast;
        if (shouldAbort?.Invoke() == true) return Aborted();

        var loadGate = _state.SlotLoadGates.GetOrAdd(targetSlotKey, static _ => new SemaphoreSlim(1, 1));
        loadGate.Wait();
        IDisposable? coldLoadScope = null;
        try
        {
            if (shouldAbort?.Invoke() == true) return Aborted();
            if (TryHandleExistingSlot(mode, provider, effectiveId, precision, targetSlotKey, requestedId, pin, pinVoice, insideLoadGate: true, shouldAbort, out var raced, out coldLoadScope, out long genBeforeLoad))
                return raced;

            ISynthesizer built;
            try { built = provider.Create(effectiveId, precision); }
            catch (Exception ex) when (mode == SlotAcquireMode.SelectAndActivate)
            {
                string why = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
                _state.Log($"engine: could not load the {provider.Descriptor.DisplayName} voice '{effectiveId.Bare}' ({why})");
                return new(new(false, 0, $"the voice '{effectiveId.Bare}' could not be loaded — {why}"), null);
            }

            bool ownsBuilt = provider.OwnsInstances;
            EngineRegistry.EngineLease? lease = null;
            try
            {
                if (shouldAbort?.Invoke() == true) { DisposeOwned(ref ownsBuilt, built, $"preempted {targetSlotKey}"); return Aborted(); }
                if (mode != SlotAcquireMode.BindDeferredStartup && Volatile.Read(ref _state.StoreMutationGeneration) != genBeforeLoad && !provider.OwnsVoice(effectiveId))
                { DisposeOwned(ref ownsBuilt, built, $"removed {targetSlotKey}"); return NotInstalled(mode, provider, effectiveId); }

                int builtRate = mode == SlotAcquireMode.BindDeferredStartup ? 0 : built.SampleRate;
                string? builtExecSig = built is IExecutionDecisionSource srcExec
                    ? LoadedSlot.FormatExecutionSignature(srcExec.CurrentDecision, srcExec.InterOpThreads)
                    : ComputeExecutionSignature(provider, precision);

                var slot = new LoadedSlot
                {
                    SlotKey = targetSlotKey, Engine = provider.Engine, Synth = built, SampleRate = builtRate,
                    BareVoice = mode == SlotAcquireMode.BindDeferredStartup && string.IsNullOrWhiteSpace(effectiveId.Bare)
                        ? provider.ResolveRepresentativeVoice() : (string.IsNullOrWhiteSpace(effectiveId.Bare) ? null : effectiveId.Bare),
                    EstimatedRamMb = provider.EstimatedRamMb(effectiveId, precision), OwnedByRegistry = provider.OwnsInstances,
                    UsesExternalResource = provider.UsesExternalResource(effectiveId), SharesSingleSlot = provider.SharesSingleSlot,
                    Precision = provider.Descriptor.ResolvePrecision(precision), InitialExecutionSignature = builtExecSig, LastUsedMs = _state.NowMs(),
                };

                ISynthesizer? busyCurrent = null;
                int busyCachedRate = 0;
                List<ExternalUnloadRequest>? externalsToUnload = null;
                LoadedSlot? postActivateSlot = null;
                bool disposed = false, aborted = false, exhausted = false;
                EngineRegistry.Selection committed = default;

                for (int attempt = 0; attempt < MaxCommitStoreRetries; attempt++)
                {
                    if (shouldAbort?.Invoke() == true) { aborted = true; break; }
                    long currentGen = Volatile.Read(ref _state.StoreMutationGeneration);
                    if (currentGen != genBeforeLoad)
                    {
                        if (mode != SlotAcquireMode.BindDeferredStartup && !provider.OwnsVoice(effectiveId))
                        { DisposeOwned(ref ownsBuilt, built, $"removed {targetSlotKey}"); return NotInstalled(mode, provider, effectiveId); }
                        genBeforeLoad = currentGen;
                    }

                    bool mutated = false;
                    lock (_state.Gate)
                    {
                        if (_state.Disposed) disposed = true;
                        else if (shouldAbort?.Invoke() == true) aborted = true;
                        else if (Volatile.Read(ref _state.StoreMutationGeneration) != genBeforeLoad) mutated = true;
                        else if (mode == SlotAcquireMode.BindDeferredStartup)
                        {
                            if (!_state.Slots.ContainsKey(targetSlotKey))
                            {
                                _state.Slots[targetSlotKey] = slot; ownsBuilt = false;
                                SetCurrentLocked(slot, slot.BareVoice, 0);
                            }
                        }
                        else if (mode == SlotAcquireMode.SelectAndActivate)
                        {
                            var target = _state.Slots.TryGetValue(targetSlotKey, out var racedSlot) ? racedSlot : slot;
                            committed = ActivateSlotLocked(target, provider, effectiveId, pin, out lease, out busyCurrent, out busyCachedRate, out externalsToUnload, out postActivateSlot, ref ownsBuilt, insertOnCommit: ReferenceEquals(target, slot));
                        }
                        else
                        {
                            var target = _state.Slots.TryGetValue(targetSlotKey, out var racedSlot) ? racedSlot : slot;
                            if (ReferenceEquals(target, slot)) { _state.Slots[targetSlotKey] = slot; ownsBuilt = false; }
                            lease = CommitWarmLeaseLocked(target, effectiveId, pinVoice, null, out externalsToUnload);
                            postActivateSlot = target;
                        }
                    }
                    if (!mutated) break;
                    if (attempt + 1 == MaxCommitStoreRetries) exhausted = true;
                }

                if (aborted) { DisposeOwned(ref ownsBuilt, built, $"preempted {slot.SlotKey}"); return Aborted(); }
                if (disposed) { if (ownsBuilt) { ownsBuilt = false; _memory.DisposeSyncOffGate(built, $"disposed {slot.SlotKey}"); } return Shutdown(mode); }
                if (exhausted)
                {
                    DisposeOwned(ref ownsBuilt, built, $"retry-exhausted {slot.SlotKey}");
                    string retryMsg = $"The voice store kept changing while loading '{effectiveId.Bare}'; please retry.";
                    return mode == SlotAcquireMode.PinLeaseOnly ? throw new InvalidOperationException(retryMsg) : new(new(false, 0, retryMsg), null);
                }
                if (ownsBuilt) DisposeOwned(ref ownsBuilt, built, mode == SlotAcquireMode.BindDeferredStartup ? $"duplicate startup {slot.SlotKey}" : $"unused {slot.SlotKey}");
                if (mode == SlotAcquireMode.BindDeferredStartup) { _state.Log($"engine: {provider.Key} for '{requestedId ?? "(default)"}', loaded on first use"); return new(new(false, 0, null), null); }
                if (busyCurrent is not null || committed.NeedsIdle) return new(NeedsIdleSelection(busyCurrent, busyCachedRate, requestedId), null);

                _memory.UnloadExternals(externalsToUnload, protectedSlotKey: targetSlotKey);
                if (postActivateSlot is not null) RunPostSlotActivated(provider, postActivateSlot);
                return new(committed, lease);
            }
            catch (Exception ex)
            {
                if (lease is not null) { try { lease.Dispose(); } catch { } }
                if (ownsBuilt) { ownsBuilt = false; try { built.Dispose(); } catch { } }
                if (mode == SlotAcquireMode.SelectAndActivate) return new(SelectError(requestedId, ex), null);
                throw;
            }
        }
        finally { coldLoadScope?.Dispose(); loadGate.Release(); }
    }

    private bool TryHandleExistingSlot(
        SlotAcquireMode mode, IEngineProvider provider, VoiceId effectiveId, string? precision, string targetSlotKey,
        string? requestedId, bool pin, bool pinVoice, bool insideLoadGate, Func<bool>? shouldAbort,
        out SlotAcquireResult result, out IDisposable? coldLoadScope, out long genBeforeLoad)
    {
        result = default; coldLoadScope = null; genBeforeLoad = 0;
        bool hasWarm;
        lock (_state.Gate) { if (_state.Disposed) { result = Shutdown(mode); return true; } hasWarm = _state.Slots.ContainsKey(targetSlotKey); }

        ISynthesizer? busyCurrent = null; int busyCachedRate = 0;
        List<ExternalUnloadRequest>? externalsToUnload = null; IDisposable? extScope = null;
        LoadedSlot? warmNeedRate = null; LoadedSlot? postActivateSlot = null;
        EngineRegistry.EngineLease? lease = null; EngineRegistry.Selection? warmSelection = null;
        bool busy = false, aborted = false;

        try
        {
            bool? dynamicUsesExternal = mode != SlotAcquireMode.BindDeferredStartup && hasWarm ? provider.UsesExternalResource(effectiveId) : null;
            string? wantedExecSig = mode != SlotAcquireMode.BindDeferredStartup && hasWarm ? ComputeExecutionSignature(provider, precision) : null;
            lock (_state.Gate)
            {
                if (_state.Disposed) { result = Shutdown(mode); return true; }
                if (insideLoadGate) genBeforeLoad = Volatile.Read(ref _state.StoreMutationGeneration);

                if (shouldAbort?.Invoke() == true) aborted = true;
                else if (_state.Slots.TryGetValue(targetSlotKey, out var warm) && (mode == SlotAcquireMode.BindDeferredStartup || !TryRetireStaleSlotLocked(warm, wantedExecSig)))
                {
                    if (mode == SlotAcquireMode.BindDeferredStartup)
                    { SetCurrentLocked(warm, effectiveId.Bare, warm.SampleRate); _state.Log($"engine: {provider.Key} for '{requestedId ?? "(default)"}', loaded on first use"); warmSelection = new EngineRegistry.Selection(false, warm.SampleRate, null); }
                    else if (Volatile.Read(ref warm.SampleRate) <= 0)
                    {
                        if (mode == SlotAcquireMode.SelectAndActivate && !insideLoadGate && _state.SessionIdle() != SpeechStateProbe.Idle && !ReferenceEquals(_state.Current, warm.Synth))
                        { busy = true; busyCurrent = _state.Current; busyCachedRate = _state.CurrentSampleRate; }
                        else { warmNeedRate = warm; _state.Pins[warm.Synth] = _state.Pins.GetValueOrDefault(warm.Synth) + 1; }
                    }
                    else CommitExistingSlotLocked(warm, mode, provider, effectiveId, pin, pinVoice, dynamicUsesExternal, insideLoadGate, alreadyCurrentCheck: false, ref warmSelection, ref lease, ref busyCurrent, ref busyCachedRate, ref externalsToUnload, ref postActivateSlot, ref busy, ref extScope);
                }
                else if (mode == SlotAcquireMode.SelectAndActivate && _state.SessionIdle() != SpeechStateProbe.Idle) { busy = true; busyCurrent = _state.Current; busyCachedRate = _state.CurrentSampleRate; }
                else if (insideLoadGate) coldLoadScope = _state.BackgroundWork.EnterScope();
            }

            if (aborted) { result = Aborted(); return true; }
            if (warmNeedRate is not null)
            {
                try
                {
                    int probedRate = warmNeedRate.Synth.SampleRate;
                    lock (_state.Gate)
                    {
                        if (_state.Disposed) { result = Shutdown(mode); return true; }
                        Volatile.Write(ref warmNeedRate.SampleRate, probedRate);
                        if (ReferenceEquals(_state.Current, warmNeedRate.Synth)) _state.CurrentSampleRate = probedRate;
                        if (shouldAbort?.Invoke() == true) aborted = true;
                        else CommitExistingSlotLocked(warmNeedRate, mode, provider, effectiveId, pin, pinVoice, dynamicUsesExternal, insideLoadGate, alreadyCurrentCheck: !insideLoadGate, ref warmSelection, ref lease, ref busyCurrent, ref busyCachedRate, ref externalsToUnload, ref postActivateSlot, ref busy, ref extScope);
                    }
                }
                finally { _memory.Release(warmNeedRate.Synth, voice: null); }
            }

            if (aborted) { extScope?.Dispose(); result = Aborted(); return true; }
            if (busy) { extScope?.Dispose(); result = new(NeedsIdleSelection(busyCurrent, busyCachedRate, requestedId), null); return true; }
            if (warmSelection is not null || lease is not null) { _memory.UnloadExternals(externalsToUnload, extScope, targetSlotKey); if (postActivateSlot is not null) RunPostSlotActivated(provider, postActivateSlot); result = new(warmSelection ?? default, lease); return true; }
            return false;
        }
        catch (Exception ex) when (mode == SlotAcquireMode.SelectAndActivate) { extScope?.Dispose(); if (lease is not null) { try { lease.Dispose(); } catch { } } result = new(SelectError(requestedId, ex), null); return true; }
        catch { extScope?.Dispose(); if (lease is not null) { try { lease.Dispose(); } catch { } } throw; }
    }

    private void CommitExistingSlotLocked(
        LoadedSlot slot, SlotAcquireMode mode, IEngineProvider provider, VoiceId effectiveId, bool pin, bool pinVoice,
        bool? dynamicUsesExternal, bool insideLoadGate, bool alreadyCurrentCheck,
        ref EngineRegistry.Selection? selection, ref EngineRegistry.EngineLease? lease, ref ISynthesizer? busyCurrent,
        ref int busyCachedRate, ref List<ExternalUnloadRequest>? externalsToUnload, ref LoadedSlot? postActivateSlot, ref bool busy, ref IDisposable? extScope)
    {
        if (mode == SlotAcquireMode.SelectAndActivate)
        {
            bool alreadyCurrentWarm = alreadyCurrentCheck && string.Equals(_state.CurrentSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase) && ReferenceEquals(_state.Current, slot.Synth);
            bool owns = false;
            selection = ActivateSlotLocked(slot, provider, effectiveId, pin, out lease, out busyCurrent, out busyCachedRate, out externalsToUnload, out postActivateSlot, ref owns, usesExternalOverride: dynamicUsesExternal);
            busy = busyCurrent is not null || selection.Value.NeedsIdle;
            if (alreadyCurrentWarm && !selection.Value.NeedsIdle && selection.Value.Error is null)
                selection = new EngineRegistry.Selection(false, Volatile.Read(ref slot.SampleRate), null);
        }
        else
        {
            lease = CommitWarmLeaseLocked(slot, effectiveId, pinVoice, dynamicUsesExternal, out externalsToUnload);
            postActivateSlot = slot;
        }
        extScope = _memory.EnterExternalUnloadScopeLocked(externalsToUnload);
    }

    private void SetCurrentLocked(LoadedSlot slot, string? voiceBare, int sampleRate)
    {
        _state.Current = slot.Synth;
        _state.CurrentEngine = slot.Engine;
        _state.CurrentVoiceBare = voiceBare;
        _state.CurrentSlotKey = slot.SlotKey;
        _state.CurrentSampleRate = sampleRate;
    }

    private static SlotAcquireResult Aborted() => new(new(false, 0, null, NeedsIdle: true), null);

    private static SlotAcquireResult Shutdown(SlotAcquireMode mode) =>
        mode == SlotAcquireMode.PinLeaseOnly
            ? throw new ObjectDisposedException(nameof(EngineRegistry))
            : new(new(false, 0, "the engine registry has been shut down"), null);

    private void DisposeOwned(ref bool ownsBuilt, ISynthesizer built, string what)
    {
        if (!ownsBuilt) return;
        ownsBuilt = false;
        _memory.DisposeOutsideGate(built, what);
    }

    private static SlotAcquireResult NotInstalled(SlotAcquireMode mode, IEngineProvider provider, VoiceId effectiveId)
    {
        string msg = $"{provider.Descriptor.DisplayName} voice '{effectiveId.Bare}' is not installed.";
        return mode == SlotAcquireMode.PinLeaseOnly ? throw new InvalidOperationException(msg) : new(new(false, 0, msg), null);
    }

    private void RunPostSlotActivated(IEngineProvider provider, LoadedSlot slot) =>
        provider.OnSlotActivated(slot.BareVoice, slot.Synth, usesExternal => _memory.PinSlotAndExternalDisposable(slot.Synth, slot.Engine, usesExternal));

    private EngineRegistry.Selection ActivateSlotLocked(
        LoadedSlot slot, IEngineProvider provider, VoiceId effectiveId, bool pin,
        out EngineRegistry.EngineLease? lease, out ISynthesizer? busyCurrent, out int busyCachedRate,
        out List<ExternalUnloadRequest>? externalsToUnload, out LoadedSlot? activatedSlot,
        ref bool ownsBuilt, bool insertOnCommit = false, bool? usesExternalOverride = null)
    {
        lease = null; busyCurrent = null; busyCachedRate = 0; externalsToUnload = null; activatedSlot = null;
        if (usesExternalOverride is { } refreshedExt) slot.UsesExternalResource = refreshedExt;

        if (string.Equals(_state.CurrentSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase) && ReferenceEquals(_state.Current, slot.Synth))
        {
            if (_state.SessionIdle() == SpeechStateProbe.Idle && !string.IsNullOrWhiteSpace(effectiveId.Bare))
                _state.CurrentVoiceBare = effectiveId.Bare;
            slot.LastUsedMs = _state.BumpActivityLocked(externalEngine: slot.UsesExternalResource ? slot.Engine : null);
            if (slot.UsesExternalResource) _state.RetiredExternals.Remove(slot.Engine);
            int curRate = Volatile.Read(ref slot.SampleRate);
            if (pin) lease = _memory.PinSpecificLocked(slot.Synth, slot.Engine, effectiveId.Bare, curRate, slot.SlotKey, slot.UsesExternalResource);
            _memory.EnforceRamBudgetLocked(protectedSlotKey: slot.SlotKey, out externalsToUnload);
            return new(false, curRate, null);
        }

        if (_state.SessionIdle() != SpeechStateProbe.Idle)
        { busyCurrent = _state.Current; busyCachedRate = _state.CurrentSampleRate; return new(false, busyCachedRate, null, NeedsIdle: true); }

        _state.Retired.Remove(slot.Synth);
        if (insertOnCommit) { _state.Slots[slot.SlotKey] = slot; ownsBuilt = false; }

        string prevEngineKey = _state.CurrentEngine is { } prevEng ? EngineCapabilities.KeyFor(prevEng) : "(none)";
        string? prevSlotKey = _state.CurrentSlotKey;
        bool changed = !string.Equals(prevSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase);
        int rate = Volatile.Read(ref slot.SampleRate);

        SetCurrentLocked(slot, string.IsNullOrWhiteSpace(effectiveId.Bare) ? slot.BareVoice : effectiveId.Bare, rate);
        slot.LastUsedMs = _state.BumpActivityLocked(externalEngine: slot.UsesExternalResource ? slot.Engine : null);
        if (slot.UsesExternalResource) _state.RetiredExternals.Remove(slot.Engine);

        if (_state.EvictPreviousSlotOnSelect && prevSlotKey is not null
            && !string.Equals(prevSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase)
            && _state.Slots.TryGetValue(prevSlotKey, out var prevSlot)
            && !prevSlot.SharesSingleSlot && _state.Slots.Remove(prevSlotKey, out var evicted))
        {
            if (evicted.OwnedByRegistry) _memory.DisposeOffGate(evicted.Synth, $"the previous {evicted.SlotKey} voice");
            if (evicted.UsesExternalResource && _state.Providers.TryGetValue(evicted.Engine, out var evictedProv)
                && evictedProv.IsExternalResident() && !_memory.IsExternalResourceInUseLocked(evicted.Engine, protectedSlotKey: slot.SlotKey))
            {
                externalsToUnload ??= new List<ExternalUnloadRequest>(1);
                externalsToUnload.Add(_memory.CreateEvictionUnloadRequestLocked(evictedProv));
            }
        }

        _memory.EnforceRamBudgetLocked(protectedSlotKey: slot.SlotKey, out var budgetExternals);
        MemoryBudgetManager.MergeExternalUnloads(ref externalsToUnload, budgetExternals);
        if (pin) lease = _memory.PinSpecificLocked(slot.Synth, slot.Engine, effectiveId.Bare, rate, slot.SlotKey, slot.UsesExternalResource);

        _state.Log($"engine: {prevEngineKey} -> {provider.Key} '{effectiveId.Bare}', {rate} Hz");
        activatedSlot = slot;
        return new(changed, rate, null);
    }

    private EngineRegistry.EngineLease CommitWarmLeaseLocked(
        LoadedSlot warm, VoiceId voice, bool pinVoice, bool? dynamicUsesExternal, out List<ExternalUnloadRequest>? externalsToUnload)
    {
        if (dynamicUsesExternal is { } refreshedExt) warm.UsesExternalResource = refreshedExt;
        if (warm.UsesExternalResource) _state.RetiredExternals.Remove(warm.Engine);
        warm.LastUsedMs = _state.BumpActivityLocked(externalEngine: warm.UsesExternalResource ? warm.Engine : null);
        var lease = _memory.PinSpecificLocked(warm.Synth, warm.Engine, pinVoice ? voice.Bare : null, Volatile.Read(ref warm.SampleRate), warm.SlotKey, warm.UsesExternalResource);
        _memory.EnforceRamBudgetLocked(protectedSlotKey: warm.SlotKey, out externalsToUnload);
        return lease;
    }

    private EngineRegistry.Selection NeedsIdleSelection(ISynthesizer? current, int cachedRate, string? requestedId)
    {
        if (cachedRate > 0) return new(false, cachedRate, null, NeedsIdle: true);
        if (current is null) return new(false, 0, null, NeedsIdle: true);
        try { return new(false, current.SampleRate, null, NeedsIdle: true); }
        catch (Exception ex) { return SelectError(requestedId, ex); }
    }

    private EngineRegistry.Selection SelectError(string? requestedId, Exception ex)
    {
        string why = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
        _state.Log($"engine: could not select '{requestedId ?? "(default)"}' ({why})");
        return new(false, 0, $"the voice '{requestedId ?? "(default)"}' is not ready — {why}");
    }
}
