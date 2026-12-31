using System.Diagnostics;
using System.Runtime.InteropServices;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Daemon;

internal readonly record struct ExternalUnloadRequest(
    IEngineProvider Provider,
    long Generation,
    bool FromIdleSweep);

internal sealed class MemoryBudgetManager(RegistrySharedState state)
{
    private readonly RegistrySharedState _state = state;

    public int ComputeResidentModelMbLocked()
    {
        int total = 0;
        foreach (var p in _state.Providers.Values)
            if (p.IsExternalResident()) total += Math.Max(0, p.ExternalResidentRamMb);
        foreach (var slot in _state.Slots.Values)
            total += Math.Max(0, slot.EstimatedRamMb);
        return total;
    }

    public bool HasSlotUsingExternalLocked(VoiceEngine engine, string? protectedSlotKey = null)
    {
        foreach (var slot in _state.Slots.Values)
            if (slot.Engine == engine && slot.UsesExternalResource) return true;
        return protectedSlotKey is not null
               && _state.Slots.TryGetValue(protectedSlotKey, out var prot)
               && prot.Engine == engine && prot.UsesExternalResource;
    }

    public bool IsExternalResourceInUseLocked(VoiceEngine engine, string? protectedSlotKey) =>
        _state.PinnedExternals.GetValueOrDefault(engine) > 0 || HasSlotUsingExternalLocked(engine, protectedSlotKey);

    public ExternalUnloadRequest CreateEvictionUnloadRequestLocked(IEngineProvider provider) =>
        new(provider, _state.ExternalUseGeneration.GetValueOrDefault(provider.Engine), FromIdleSweep: false);

    private bool CanStillUnloadExternal(ExternalUnloadRequest req)
    {
        lock (_state.Gate)
        {
            if (_state.Disposed) return false;
            if (req.FromIdleSweep)
            {
                if (_state.AnyActivityGeneration != req.Generation) return false;
                if (_state.SessionIdle() != SpeechStateProbe.Idle) return false;
                return !IsExternalResourceInUseLocked(req.Provider.Engine, protectedSlotKey: null);
            }
            if (_state.ExternalUseGeneration.GetValueOrDefault(req.Provider.Engine) != req.Generation) return false;
            return !IsExternalResourceInUseLocked(req.Provider.Engine, protectedSlotKey: null);
        }
    }

    public bool TryUnloadExternalGuarded(ExternalUnloadRequest req) =>
        req.Provider.TryUnloadExternal(() => CanStillUnloadExternal(req));

    public static void MergeExternalUnloads(ref List<ExternalUnloadRequest>? target, List<ExternalUnloadRequest>? extra)
    {
        if (extra is null || extra.Count == 0) return;
        if (target is null) { target = extra; return; }
        foreach (var req in extra)
        {
            bool exists = false;
            for (int i = 0; i < target.Count; i++)
                if (target[i].Provider.Engine == req.Provider.Engine) { exists = true; break; }
            if (!exists) target.Add(req);
        }
    }

    public IDisposable? EnterExternalUnloadScopeLocked(List<ExternalUnloadRequest>? externals) =>
        externals is { Count: > 0 } ? _state.BackgroundWork.EnterScope() : null;

    public void UnloadExternals(List<ExternalUnloadRequest>? externals, IDisposable? scope = null, string? protectedSlotKey = null)
    {
        HashSet<VoiceEngine>? failedExternals = null;
        try
        {
            if (externals is null) return;
            foreach (var req in externals)
            {
                if (!TryUnloadExternalGuarded(req) && req.Provider.IsExternalResident())
                {
                    failedExternals ??= new HashSet<VoiceEngine>();
                    failedExternals.Add(req.Provider.Engine);
                }
            }
        }
        finally { scope?.Dispose(); }

        if (failedExternals is not null)
        {
            List<ExternalUnloadRequest>? retryExternals = null;
            IDisposable? retryScope = null;
            lock (_state.Gate)
            {
                if (!_state.Disposed)
                {
                    EnforceRamBudgetLocked(protectedSlotKey ?? _state.CurrentSlotKey, out retryExternals, skipExternals: failedExternals);
                    retryScope = EnterExternalUnloadScopeLocked(retryExternals);
                }
            }
            using (retryScope)
            {
                if (retryExternals is not null)
                    foreach (var req in retryExternals) TryUnloadExternalGuarded(req);
            }
        }
    }

    public void EnforceRamBudgetLocked(
        string? protectedSlotKey,
        out List<ExternalUnloadRequest>? externalsToUnload,
        IReadOnlySet<VoiceEngine>? skipExternals = null)
    {
        externalsToUnload = null;
        int budget = Math.Max(0, _state.MaxResidentModelMb());
        if (budget <= 0) return;

        int total = ComputeResidentModelMbLocked();
        if (protectedSlotKey is not null
            && _state.Slots.TryGetValue(protectedSlotKey, out var protectedSlot)
            && protectedSlot.UsesExternalResource
            && _state.Providers.TryGetValue(protectedSlot.Engine, out var protectedProv)
            && !protectedProv.IsExternalResident())
        {
            total += Math.Max(0, protectedProv.ExternalEstimatedRamMb);
        }
        if (total <= budget) return;

        bool busy = _state.SessionIdle() != SpeechStateProbe.Idle;
        var scheduledExternals = new HashSet<VoiceEngine>();

        while (total > budget)
        {
            bool reclaimedExternal = false;
            foreach (var p in _state.Providers.Values)
            {
                if (total <= budget) break;
                if (skipExternals is not null && skipExternals.Contains(p.Engine)) continue;
                if (!p.IsExternalResident() || scheduledExternals.Contains(p.Engine)) continue;
                if (IsExternalResourceInUseLocked(p.Engine, protectedSlotKey)) continue;

                scheduledExternals.Add(p.Engine);
                externalsToUnload ??= new List<ExternalUnloadRequest>(2);
                externalsToUnload.Add(CreateEvictionUnloadRequestLocked(p));
                int extMb = Math.Max(0, p.ExternalResidentRamMb);
                total -= extMb;
                reclaimedExternal = true;
                _state.Log($"engine: scheduling unload of '{p.ExternalResidentName}' (~{extMb} MB) to stay within {budget} MB budget");
            }
            if (total <= budget) break;

            LoadedSlot? victim = null;
            foreach (var slot in _state.Slots.Values)
            {
                if (!slot.OwnedByRegistry) continue;
                if (protectedSlotKey is not null && string.Equals(slot.SlotKey, protectedSlotKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (busy && string.Equals(slot.SlotKey, _state.CurrentSlotKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (_state.Pins.ContainsKey(slot.Synth)) continue;
                if (victim is null || slot.LastUsedMs < victim.LastUsedMs) victim = slot;
            }

            if (victim is not null)
            {
                _state.Slots.Remove(victim.SlotKey);
                if (string.Equals(_state.CurrentSlotKey, victim.SlotKey, StringComparison.OrdinalIgnoreCase))
                    _state.ClearCurrentLocked();
                DisposeOffGate(victim.Synth, $"LRU-evicted {victim.SlotKey}");
                total -= Math.Max(0, victim.EstimatedRamMb);
                _state.Log($"engine: evicted '{victim.SlotKey}' (~{victim.EstimatedRamMb} MB) to stay within {budget} MB budget");

                if (victim.UsesExternalResource
                    && (skipExternals is null || !skipExternals.Contains(victim.Engine))
                    && _state.Providers.TryGetValue(victim.Engine, out var victimProv)
                    && victimProv.IsExternalResident()
                    && !IsExternalResourceInUseLocked(victim.Engine, protectedSlotKey)
                    && scheduledExternals.Add(victim.Engine))
                {
                    externalsToUnload ??= new List<ExternalUnloadRequest>(2);
                    externalsToUnload.Add(CreateEvictionUnloadRequestLocked(victimProv));
                    int extMb = Math.Max(0, victimProv.ExternalResidentRamMb);
                    total -= extMb;
                    _state.Log($"engine: scheduling unload of '{victimProv.ExternalResidentName}' (~{extMb} MB) to stay within {budget} MB budget");
                }
                continue;
            }

            if (!reclaimedExternal) break;
        }
    }

    public int SweepIdleNow()
    {
        int idleSec = _state.IdleUnloadSeconds();
        if (idleSec <= 0) return 0;

        long now = _state.NowMs();
        long idleMs = (long)idleSec * 1000L;
        if (IsSuppressedOrActive(now, idleMs)) return 0;

        int unloaded = 0;
        List<ExternalUnloadRequest>? externalsToUnload = null;
        IDisposable? extScope = null;

        lock (_state.Gate)
        {
            if (_state.Disposed || IsSuppressedOrActive(_state.NowMs(), idleMs)) return 0;
            now = _state.NowMs();

            var victims = new List<LoadedSlot>();
            foreach (var slot in _state.Slots.Values)
            {
                if (!slot.OwnedByRegistry || _state.Pins.ContainsKey(slot.Synth)) continue;
                if (now - slot.LastUsedMs >= idleMs) victims.Add(slot);
            }

            foreach (var victim in victims)
            {
                _state.Slots.Remove(victim.SlotKey);
                if (string.Equals(_state.CurrentSlotKey, victim.SlotKey, StringComparison.OrdinalIgnoreCase))
                    _state.ClearCurrentLocked();
                DisposeOffGate(victim.Synth, $"idle {victim.SlotKey}");
                _state.Log($"engine: unloaded idle '{victim.SlotKey}' after {idleSec} s");
                unloaded++;
            }

            long sweepGen = _state.AnyActivityGeneration;
            foreach (var p in _state.Providers.Values)
            {
                if (!p.IsExternalResident() || IsExternalResourceInUseLocked(p.Engine, protectedSlotKey: null)) continue;
                externalsToUnload ??= new List<ExternalUnloadRequest>(2);
                externalsToUnload.Add(new ExternalUnloadRequest(p, sweepGen, FromIdleSweep: true));
            }
            extScope = EnterExternalUnloadScopeLocked(externalsToUnload);
        }

        using (extScope)
        {
            if (externalsToUnload is not null)
                foreach (var req in externalsToUnload)
                    if (TryUnloadExternalGuarded(req)) { _state.Log($"engine: unloaded idle '{req.Provider.ExternalResidentName}' after {idleSec} s"); unloaded++; }
        }

        if (unloaded > 0) ScheduleIdleMemoryTrim();
        return unloaded;
    }

    private bool IsSuppressedOrActive(long now, long idleMs)
    {
        long lastSpeechd = Volatile.Read(ref _state.LastSpeechdActivityMs);
        if (lastSpeechd != long.MinValue && now - lastSpeechd < (long)EngineRegistry.SpeechdSuppressionWindow.TotalMilliseconds)
            return true;
        if (now - Volatile.Read(ref _state.LastActivityMs) < idleMs) return true;
        return _state.SessionIdle() != SpeechStateProbe.Idle;
    }

    private void ScheduleIdleMemoryTrim()
    {
        lock (_state.Gate)
        {
            if (_state.Disposed) return;
            _state.BackgroundWork.Track(() =>
            {
                try
                {
                    if (Volatile.Read(ref _state.Disposed)) return;
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                    if (!Volatile.Read(ref _state.Disposed)) TrimLinuxMallocArena();
                }
                catch { /* best-effort OS memory return */ }
            });
        }
    }

    public bool UnloadVoiceCore(VoiceEngine engine, string bare, bool unloadSharedSlot)
    {
        ExternalUnloadRequest? externalToUnload = null;
        IDisposable? extScope = null;
        IEngineProvider? provider = null;
        LoadedSlot? retainedSharedSlot = null;
        bool unloaded = false;

        lock (_state.Gate)
        {
            if (_state.Disposed) return false;
            Interlocked.Increment(ref _state.StoreMutationGeneration);
            _state.Providers.TryGetValue(engine, out provider);
            bool isShared = provider?.SharesSingleSlot
                ?? (EngineCapabilities.ForOrNull(engine)?.StoreLayout != VoiceStoreLayout.PerVoiceSubdir);

            if (isShared && !unloadSharedSlot)
            {
                if (_state.CurrentEngine == engine
                    && string.Equals(_state.CurrentVoiceBare, bare, StringComparison.OrdinalIgnoreCase)
                    && _state.SessionIdle() == SpeechStateProbe.Idle)
                    _state.ClearCurrentLocked();
                foreach (var s in _state.Slots.Values)
                    if (s.Engine == engine) { retainedSharedSlot = s; break; }
            }
            else
            {
                var matching = _state.Slots.Values
                    .Where(s => s.OwnedByRegistry && s.Engine == engine
                                && (string.Equals(s.BareVoice, bare, StringComparison.OrdinalIgnoreCase) || s.SharesSingleSlot))
                    .ToList();
                string display = provider?.Descriptor.DisplayName ?? EngineCapabilities.ForOrNull(engine)?.DisplayName ?? engine.ToString();

                foreach (var slot in matching)
                {
                    bool isCurrent = string.Equals(_state.CurrentSlotKey, slot.SlotKey, StringComparison.OrdinalIgnoreCase);
                    if (isCurrent && _state.SessionIdle() != SpeechStateProbe.Idle) continue;
                    _state.Slots.Remove(slot.SlotKey);
                    if (isCurrent) _state.ClearCurrentLocked();
                    DisposeOffGate(slot.Synth, $"removed {display} voice '{bare}'");
                    _state.Log($"engine: unloaded {display} voice '{bare}'");
                    unloaded = true;
                }

                if (provider is not null && provider.IsExternalResident())
                {
                    if (!IsExternalResourceInUseLocked(engine, protectedSlotKey: null))
                    {
                        externalToUnload = CreateEvictionUnloadRequestLocked(provider);
                        extScope = _state.BackgroundWork.EnterScope();
                    }
                    else if (!HasSlotUsingExternalLocked(engine) && _state.PinnedExternals.GetValueOrDefault(engine) > 0)
                    {
                        _state.RetiredExternals.Add(engine);
                    }
                }
            }
        }

        provider?.OnAfterRemove(bare, retainedSharedSlot?.Synth);
        using (extScope)
        {
            if (externalToUnload is { } req && TryUnloadExternalGuarded(req))
                unloaded = true;
        }
        return unloaded;
    }

    public EngineRegistry.EngineLease PinSpecificLocked(
        ISynthesizer engine, VoiceEngine kind, string? voice, int sampleRate, string? slotKey, bool usesExternal = false)
    {
        _state.Pins[engine] = _state.Pins.GetValueOrDefault(engine) + 1;
        if (voice is not null)
        {
            var key = (kind, voice);
            _state.PinnedVoices[key] = _state.PinnedVoices.GetValueOrDefault(key) + 1;
            _state.PinnedEngineRenders[kind] = _state.PinnedEngineRenders.GetValueOrDefault(kind) + 1;
        }
        if (usesExternal)
        {
            _state.ExternalUseGeneration[kind] = _state.ExternalUseGeneration.GetValueOrDefault(kind) + 1;
            _state.PinnedExternals[kind] = _state.PinnedExternals.GetValueOrDefault(kind) + 1;
            _state.RetiredExternals.Remove(kind);
        }
        return new EngineRegistry.EngineLease(_state.Owner, engine, kind, voice, sampleRate, slotKey, usesExternal);
    }

    public IDisposable? PinSlotAndExternalDisposable(ISynthesizer synth, VoiceEngine engine, bool usesExternal)
    {
        lock (_state.Gate)
        {
            if (_state.Disposed) return null;
            _state.Pins[synth] = _state.Pins.GetValueOrDefault(synth) + 1;
            if (usesExternal) PinExternalLocked(engine);
        }
        return new ActionDisposable(() => Release(synth, voice: null, usesExternal ? engine : null, slotKey: null, touchActivity: false));
    }

    public IDisposable? PinExternalDisposable(VoiceEngine engine, bool usesExternal)
    {
        if (!usesExternal) return null;
        lock (_state.Gate)
        {
            if (_state.Disposed) return null;
            PinExternalLocked(engine);
        }
        return new ActionDisposable(() => ReleaseExternalPin(engine));
    }

    private void PinExternalLocked(VoiceEngine engine)
    {
        _state.PinnedExternals[engine] = _state.PinnedExternals.GetValueOrDefault(engine) + 1;
        _state.RetiredExternals.Remove(engine);
        _state.ExternalUseGeneration[engine] = _state.ExternalUseGeneration.GetValueOrDefault(engine) + 1;
    }

    public void ReleaseExternalPin(VoiceEngine engine)
    {
        lock (_state.Gate) ReleaseExternalLocked(engine);
    }

    private void ReleaseExternalLocked(VoiceEngine engine)
    {
        if (!_state.PinnedExternals.TryGetValue(engine, out int extCount)) return;
        if (extCount > 1) { _state.PinnedExternals[engine] = extCount - 1; return; }
        _state.PinnedExternals.Remove(engine);
        if (!_state.Disposed && _state.RetiredExternals.Remove(engine)
            && _state.Providers.TryGetValue(engine, out var prov)
            && prov.IsExternalResident()
            && !IsExternalResourceInUseLocked(engine, protectedSlotKey: null))
        {
            TrackExternalUnloadLocked(CreateEvictionUnloadRequestLocked(prov));
        }
    }

    public void Release(
        ISynthesizer engine, string? voice, VoiceEngine? pinnedExternalEngine = null,
        string? slotKey = null, bool touchActivity = false, VoiceEngine engineKind = VoiceEngine.Unspecified)
    {
        lock (_state.Gate)
        {
            if (touchActivity && !_state.Disposed)
            {
                long now = _state.BumpActivityLocked();
                if (slotKey is not null && _state.Slots.TryGetValue(slotKey, out var slot))
                    slot.LastUsedMs = now;
            }
            if (pinnedExternalEngine is { } extEng) ReleaseExternalLocked(extEng);
            if (voice is not null)
            {
                var vKey = (engineKind, voice);
                if (_state.PinnedVoices.TryGetValue(vKey, out int v))
                {
                    if (v <= 1) _state.PinnedVoices.Remove(vKey); else _state.PinnedVoices[vKey] = v - 1;
                }
                if (_state.PinnedEngineRenders.TryGetValue(engineKind, out int er))
                {
                    if (er <= 1) _state.PinnedEngineRenders.Remove(engineKind); else _state.PinnedEngineRenders[engineKind] = er - 1;
                }
            }
            if (_state.Pins.TryGetValue(engine, out int n))
            {
                if (n > 1) _state.Pins[engine] = n - 1;
                else
                {
                    _state.Pins.Remove(engine);
                    if (_state.Retired.Remove(engine)) DisposeOffGate(engine, "a voice a render was still using");
                }
            }
        }
    }

    private void TrackExternalUnloadLocked(ExternalUnloadRequest req) =>
        _state.BackgroundWork.Track(() =>
        {
            try { TryUnloadExternalGuarded(req); }
            catch (Exception ex) { _state.Log($"engine: unloading '{req.Provider.ExternalResidentName}' failed: {ex.Message}"); }
        });

    public void DisposeOffGate(ISynthesizer? synth, string what)
    {
        if (synth is null) return;
        if (_state.Pins.ContainsKey(synth)) { _state.Retired.Add(synth); return; }
        TrackDisposeLocked(synth, what);
    }

    public void TrackDisposeLocked(ISynthesizer synth, string what) =>
        _state.BackgroundWork.Track(() => DisposeSyncOffGate(synth, what));

    public void DisposeOutsideGate(ISynthesizer synth, string what)
    {
        lock (_state.Gate) { if (!_state.Disposed) { TrackDisposeLocked(synth, what); return; } }
        DisposeSyncOffGate(synth, what);
    }

    public void DisposeSyncOffGate(ISynthesizer synth, string what)
    {
        try { synth.Dispose(); }
        catch (Exception ex) { _state.Log($"engine: releasing {what} failed: {ex.Message}"); }
        finally { if (!Volatile.Read(ref _state.Disposed)) TrimLinuxMallocArena(); }
    }

    public static double ProcessResidentMb(Func<string?>? readStatmLine = null)
    {
        if (readStatmLine is not null || OperatingSystem.IsLinux())
        {
            try
            {
                string? line = readStatmLine is not null ? readStatmLine() : ReadProcSelfStatmLine();
                if (TryParseProcStatmResidentMb(line, Environment.SystemPageSize, out double mb)) return mb;
            }
            catch { /* fall back to WorkingSet64 */ }
        }
        try { using var p = Process.GetCurrentProcess(); return p.WorkingSet64 / (1024.0 * 1024.0); }
        catch { return 0; }
    }

    public static bool TryParseProcStatmResidentMb(string? line, long pageSizeBytes, out double residentMb)
    {
        residentMb = 0;
        if (string.IsNullOrWhiteSpace(line) || pageSizeBytes <= 0) return false;
        string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 2 || !long.TryParse(fields[1], out long residentPages) || residentPages < 0) return false;
        residentMb = residentPages * (double)pageSizeBytes / (1024.0 * 1024.0);
        return true;
    }

    private static string? ReadProcSelfStatmLine()
    {
        using var reader = new StreamReader("/proc/self/statm");
        return reader.ReadLine();
    }

    private static void TrimLinuxMallocArena()
    {
        if (!OperatingSystem.IsLinux()) return;
        try { _ = MallocTrim(0); } catch { /* non-glibc libc */ }
    }

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;
        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
