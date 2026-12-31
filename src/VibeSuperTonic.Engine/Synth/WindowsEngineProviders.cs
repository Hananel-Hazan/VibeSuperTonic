using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Engine.Settings;
using VibeSuperTonic.Onnx.Shared;
using VibeSuperTonic.Onnx.Shared.BlueTts;
using VibeSuperTonic.Onnx.Shared.Kokoro;
using VibeSuperTonic.Onnx.Shared.Phonon;
using VibeSuperTonic.Onnx.Shared.Piper;
using VibeSuperTonic.Onnx.Shared.Supertonic;

namespace VibeSuperTonic.Engine.Synth;

internal sealed class AuxLease(IDisposable resource)
{
    public IDisposable Resource { get; } = resource;
    public int RefCount = 1;
}

internal interface IWindowsEngineProvider
{
    VoiceEngine Engine { get; }
    EngineDescriptor Descriptor { get; }
    string SlotKeyFor(VoiceId parsed, string precision);
    string ResolvePrecision(string modelsRoot, string? requestedPrecision);
    bool IsVoiceInstalled(StampCachedVoiceStore store, string modelsRoot, VoiceId parsed);
    int SampleRateHintFor(StampCachedVoiceStore store, VoiceId parsed);
    ISynthesizer CreateSynthesizer(
        StampCachedVoiceStore store,
        VoiceId parsed,
        string baseDir,
        string modelsRoot,
        string precision,
        string requestedProvider,
        int deviceId,
        int intraOp,
        int interOp,
        long maxOptCacheBytes,
        WindowsEngineAuxPool auxPool,
        out string actualProvider,
        out List<AuxLease>? auxLeases);
    SynthesisOptions BuildOptions(
        VoiceId parsed,
        string lang,
        float synthSpeed,
        EngineSettings resolved,
        bool allowInlineCodeSwitch,
        ISynthesizer synth);
    void PostPreload(ISynthesizer synth, VoiceId parsed) { }
}

/// <summary>
/// Shared lazy auxiliary phonemizer pool ref-counted against <see cref="WindowsEngineManager"/>
/// slots so hot swaps and eviction never dispose a phonemizer held by an in-flight call.
/// </summary>
internal sealed class WindowsEngineAuxPool
{
    private readonly object _slotsLock;
    private readonly Action<VoiceEngine, List<IDisposable>> _retireEngineSlotsLocked;

    private PhonikudPhonemizer? _phonikud;
    private AuxLease? _phonikudLease;
    private string? _phonikudKey;

    private KokoroCompositePhonemizer? _kokoroPhonemizer;
    private string? _kokoroLexDir;

    private LazyPolyg2pPhonemizer? _polyg2p;
    private AuxLease? _polyg2pLease;
    private string? _polyg2pKey;

    private RenikudPlusPhonemizer? _renikud;
    private AuxLease? _renikudLease;
    private string? _renikudKey;

    public WindowsEngineAuxPool(object slotsLock, Action<VoiceEngine, List<IDisposable>> retireEngineSlotsLocked)
    {
        _slotsLock = slotsLock;
        _retireEngineSlotsLocked = retireEngineSlotsLocked;
    }

    public int LoadedRamMbLocked()
    {
        int total = 0;
        if (_phonikud?.IsLoaded == true) total += _phonikud.ResidentRamMb;
        if (_renikud?.IsLoaded == true) total += _renikud.ResidentRamMb;
        return total;
    }

    public void UnloadFor32BitEviction(
        VoiceEngine incomingEngine,
        out PhonikudPhonemizer? pk,
        out RenikudPlusPhonemizer? rk,
        out KokoroCompositePhonemizer? kp,
        out LazyPolyg2pPhonemizer? pg)
    {
        pk = incomingEngine != VoiceEngine.Piper && _phonikud?.IsLoaded == true ? _phonikud : null;
        rk = incomingEngine != VoiceEngine.BlueTts && _renikud?.IsLoaded == true ? _renikud : null;
        kp = incomingEngine != VoiceEngine.Kokoro ? _kokoroPhonemizer : null;
        pg = incomingEngine != VoiceEngine.BlueTts ? _polyg2p : null;
    }

    public void UnloadForBudget(
        VoiceEngine incomingEngine,
        ref int residentMb,
        int incomingRamMb,
        int budgetMb,
        out PhonikudPhonemizer? pk,
        out RenikudPlusPhonemizer? rk)
    {
        pk = null;
        rk = null;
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
    }

    public void SnapshotAllForResetLocked(out PhonikudPhonemizer? pk, out RenikudPlusPhonemizer? rk)
    {
        pk = _phonikud;
        rk = _renikud;
    }

    public void InvalidateStatelessCaches()
    {
        try { _kokoroPhonemizer?.Invalidate(); } catch { }
        try { _polyg2p?.Invalidate(); } catch { }
    }

    public void SnapshotUnusedLocked(bool hasPiper, bool hasBlueTts, out PhonikudPhonemizer? pk, out RenikudPlusPhonemizer? rk)
    {
        pk = !hasPiper ? _phonikud : null;
        rk = !hasBlueTts ? _renikud : null;
    }

    public (PhonikudPhonemizer Instance, AuxLease Lease) GetOrCreatePhonikud(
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
            lease = new AuxLease(result) { RefCount = 2 };
            _phonikud = result;
            _phonikudLease = lease;
            _phonikudKey = key;
            if (oldLease is not null)
            {
                toDispose = [];
                _retireEngineSlotsLocked(VoiceEngine.Piper, toDispose);
                oldLease.RefCount--;
                if (oldLease.RefCount <= 0) toDispose.Add(oldLease.Resource);
            }
        }
        DisposeOffLock(toDispose);
        return (result, lease);
    }

    public KokoroCompositePhonemizer GetOrCreateKokoroPhonemizer(string modelsRoot)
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

    public (LazyPolyg2pPhonemizer Instance, AuxLease Lease) GetOrCreatePolyg2p(string modelsRoot, string engineArchDir)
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
                _retireEngineSlotsLocked(VoiceEngine.BlueTts, toDispose);
                oldLease.RefCount--;
                if (oldLease.RefCount <= 0) toDispose.Add(oldLease.Resource);
            }
        }
        DisposeOffLock(toDispose);
        return (result, lease);
    }

    public (RenikudPlusPhonemizer Instance, AuxLease Lease) GetOrCreateRenikud(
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
                _retireEngineSlotsLocked(VoiceEngine.BlueTts, toDispose);
                oldLease.RefCount--;
                if (oldLease.RefCount <= 0) toDispose.Add(oldLease.Resource);
            }
        }
        DisposeOffLock(toDispose);
        return (result, lease);
    }

    private static void DisposeOffLock(List<IDisposable>? items)
    {
        if (items is null || items.Count == 0) return;
        var batch = items;
        Task.Run(() =>
        {
            foreach (var item in batch)
            {
                try { item.Dispose(); } catch { }
            }
        });
    }
}

internal static class WindowsEngineProviders
{
    public static IReadOnlyDictionary<VoiceEngine, IWindowsEngineProvider> CreateRegistry() =>
        new Dictionary<VoiceEngine, IWindowsEngineProvider>
        {
            [VoiceEngine.Supertonic] = new SupertonicWindowsProvider(),
            [VoiceEngine.Piper] = new PiperWindowsProvider(),
            [VoiceEngine.Kokoro] = new KokoroWindowsProvider(),
            [VoiceEngine.Phonon] = new PhononWindowsProvider(),
            [VoiceEngine.BlueTts] = new BlueTtsWindowsProvider(),
        };

    internal static ISynthesizer CreateWithDirectMlFallback(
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
                    gpuSynth.PreloadAsync().GetAwaiter().GetResult();
                    actualProvider = ExecutionProviders.DirectMl;
                    SupertonicSynthesizer.Diagnostic($"DirectML provider appended (device {deviceId})");
                    return gpuSynth;
                }
                catch (Exception ex) when (!WindowsExecutionCoordinator.IsNativeLoadError(ex)
                                           && ex is not FileNotFoundException
                                           && ex is not DirectoryNotFoundException)
                {
                    try { gpuSynth?.Dispose(); } catch { }
                    SupertonicSynthesizer.Diagnostic($"DirectML init failed, falling back to CPU: {ex.Message}");
                }
            }
            else
            {
                SupertonicSynthesizer.Diagnostic($"DirectML init failed, falling back to CPU: {probeErr}");
            }
        }

        actualProvider = ExecutionProviders.Cpu;
        return factory(ExecutionProviders.Cpu);
    }

    private sealed class SupertonicWindowsProvider : IWindowsEngineProvider
    {
        public VoiceEngine Engine => VoiceEngine.Supertonic;
        public EngineDescriptor Descriptor => EngineCapabilities.Supertonic;
        public string SlotKeyFor(VoiceId parsed, string precision) => Descriptor.Key;
        public string ResolvePrecision(string modelsRoot, string? requestedPrecision) => Descriptor.DefaultPrecision;

        public bool IsVoiceInstalled(StampCachedVoiceStore store, string modelsRoot, VoiceId parsed) =>
            store.HasVoice(parsed.Bare);

        public int SampleRateHintFor(StampCachedVoiceStore store, VoiceId parsed) => Descriptor.DefaultSampleRate;

        public ISynthesizer CreateSynthesizer(
            StampCachedVoiceStore store,
            VoiceId parsed,
            string baseDir,
            string modelsRoot,
            string precision,
            string requestedProvider,
            int deviceId,
            int intraOp,
            int interOp,
            long maxOptCacheBytes,
            WindowsEngineAuxPool auxPool,
            out string actualProvider,
            out List<AuxLease>? auxLeases)
        {
            auxLeases = null;
            string onnxDir = Path.Combine(modelsRoot, Descriptor.OnnxFolderName);
            if (!Directory.Exists(onnxDir))
                throw new FileNotFoundException($"Supertonic ONNX directory missing: {onnxDir}");

            string optCacheDir = OptCacheManager.CacheDirectoryFor(modelsRoot);
            return CreateWithDirectMlFallback(
                requestedProvider,
                deviceId,
                p => new SupertonicSynthesizer(
                    modelsRoot: modelsRoot,
                    provider: p,
                    intraOpThreads: intraOp,
                    interOpThreads: interOp,
                    optCacheDir: optCacheDir,
                    maxOptCacheBytes: maxOptCacheBytes,
                    deviceId: deviceId),
                out actualProvider);
        }

        public SynthesisOptions BuildOptions(
            VoiceId parsed, string lang, float synthSpeed, EngineSettings resolved, bool allowInlineCodeSwitch, ISynthesizer synth) =>
            new SupertonicOptions(
                VoiceId: parsed.Bare,
                Language: SupertonicLanguages.Normalize(lang),
                TotalStep: Math.Max(1, resolved.TotalStep),
                Speed: synthSpeed,
                SilenceSeconds: Math.Clamp(resolved.SynthesisSilenceSec, 0f, 2f));
    }

    private sealed class PiperWindowsProvider : IWindowsEngineProvider
    {
        public VoiceEngine Engine => VoiceEngine.Piper;
        public EngineDescriptor Descriptor => EngineCapabilities.Piper;
        public string SlotKeyFor(VoiceId parsed, string precision) => $"piper:{parsed.Bare.ToLowerInvariant()}";
        public string ResolvePrecision(string modelsRoot, string? requestedPrecision) => Descriptor.DefaultPrecision;

        public bool IsVoiceInstalled(StampCachedVoiceStore store, string modelsRoot, VoiceId parsed)
        {
            string? onnxPath = store.VoicePath(parsed.Bare);
            if (onnxPath is null || !PhonikudAssets.IsInstalled(modelsRoot))
                return false;
            try { return PiperVoiceConfig.Load(onnxPath + ".json").IsPhonikud; }
            catch { return false; }
        }

        public int SampleRateHintFor(StampCachedVoiceStore store, VoiceId parsed)
        {
            string? onnxPath = store.VoicePath(parsed.Bare);
            if (onnxPath is not null)
            {
                try { return PiperVoiceConfig.Load(onnxPath + ".json").SampleRate; }
                catch { }
            }
            return Descriptor.DefaultSampleRate;
        }

        public ISynthesizer CreateSynthesizer(
            StampCachedVoiceStore store,
            VoiceId parsed,
            string baseDir,
            string modelsRoot,
            string precision,
            string requestedProvider,
            int deviceId,
            int intraOp,
            int interOp,
            long maxOptCacheBytes,
            WindowsEngineAuxPool auxPool,
            out string actualProvider,
            out List<AuxLease>? auxLeases)
        {
            string? modelPath = store.VoicePath(parsed.Bare);
            if (modelPath is null)
                throw new FileNotFoundException(
                    $"Phonikud Piper voice '{parsed.Bare}' is not installed under '{Path.Combine(modelsRoot, "piper")}'.");
            try
            {
                if (!PiperVoiceConfig.Load(modelPath + ".json").IsPhonikud)
                    throw new FileNotFoundException(
                        $"Piper voice '{parsed.Bare}' requires Phonikud phoneme_type on Windows.");
            }
            catch (FileNotFoundException) { throw; }
            catch
            {
                throw new FileNotFoundException(
                    $"Phonikud Piper voice config '{modelPath}.json' could not be loaded.");
            }
            if (!PhonikudAssets.IsInstalled(modelsRoot))
                throw new FileNotFoundException(
                    $"Phonikud shared diacritizer (phonikud-1.0.int8.onnx + tokenizer.json) is missing under '{PhonikudAssets.DirectoryFor(modelsRoot)}'.");

            string optCacheDir = OptCacheManager.CacheDirectoryFor(modelsRoot);
            var (phonikud, pkLease) = auxPool.GetOrCreatePhonikud(
                modelsRoot, ExecutionProviders.Cpu, intraOp, interOp, optCacheDir, maxOptCacheBytes);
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

        public SynthesisOptions BuildOptions(
            VoiceId parsed, string lang, float synthSpeed, EngineSettings resolved, bool allowInlineCodeSwitch, ISynthesizer synth)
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
                SilenceSeconds: Math.Clamp(resolved.SynthesisSilenceSec, 0f, 2f));
        }
    }

    private sealed class KokoroWindowsProvider : IWindowsEngineProvider
    {
        public VoiceEngine Engine => VoiceEngine.Kokoro;
        public EngineDescriptor Descriptor => EngineCapabilities.Kokoro;
        public string SlotKeyFor(VoiceId parsed, string precision) => $"kokoro:{precision}";

        public string ResolvePrecision(string modelsRoot, string? requestedPrecision) =>
            KokoroAssets.ResolveInstalledModel(modelsRoot, requestedPrecision)?.Precision
            ?? Descriptor.ResolvePrecision(requestedPrecision);

        public bool IsVoiceInstalled(StampCachedVoiceStore store, string modelsRoot, VoiceId parsed) =>
            KokoroAssets.HasModelOnDisk(modelsRoot) && store.HasVoice(parsed.Bare);

        public int SampleRateHintFor(StampCachedVoiceStore store, VoiceId parsed) => Descriptor.DefaultSampleRate;

        public ISynthesizer CreateSynthesizer(
            StampCachedVoiceStore store,
            VoiceId parsed,
            string baseDir,
            string modelsRoot,
            string precision,
            string requestedProvider,
            int deviceId,
            int intraOp,
            int interOp,
            long maxOptCacheBytes,
            WindowsEngineAuxPool auxPool,
            out string actualProvider,
            out List<AuxLease>? auxLeases)
        {
            auxLeases = null;
            var found = KokoroAssets.ResolveInstalledModel(modelsRoot, precision)
                ?? throw new FileNotFoundException(
                    $"Kokoro ONNX model not found under '{KokoroAssets.DirectoryFor(modelsRoot)}'. Install a Kokoro voice in the Control Panel's Voices tab.");

            string optCacheDir = OptCacheManager.CacheDirectoryFor(modelsRoot);
            var phonemizer = auxPool.GetOrCreateKokoroPhonemizer(modelsRoot);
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

        public SynthesisOptions BuildOptions(
            VoiceId parsed, string lang, float synthSpeed, EngineSettings resolved, bool allowInlineCodeSwitch, ISynthesizer synth) =>
            new KokoroOptions(
                VoiceId: parsed.Bare,
                Language: KokoroVocab.LanguageFromVoiceId(parsed.Bare),
                Speed: Math.Clamp(synthSpeed, 0.5f, 2.0f),
                SilenceSeconds: Math.Clamp(resolved.SynthesisSilenceSec, 0f, 2f));
    }

    private sealed class PhononWindowsProvider : IWindowsEngineProvider
    {
        public VoiceEngine Engine => VoiceEngine.Phonon;
        public EngineDescriptor Descriptor => EngineCapabilities.Phonon;
        public string SlotKeyFor(VoiceId parsed, string precision) => $"phonon:{precision}";

        public string ResolvePrecision(string modelsRoot, string? requestedPrecision)
        {
            string want = Descriptor.ResolvePrecision(requestedPrecision);
            if (PhononAssets.HasPrecisionAssets(modelsRoot, want))
                return want;
            string alt = string.Equals(want, EngineCapabilities.PrecisionFp32, StringComparison.OrdinalIgnoreCase)
                ? EngineCapabilities.PrecisionInt8
                : EngineCapabilities.PrecisionFp32;
            return PhononAssets.HasPrecisionAssets(modelsRoot, alt) ? alt : want;
        }

        public bool IsVoiceInstalled(StampCachedVoiceStore store, string modelsRoot, VoiceId parsed) =>
            PhononAssets.HasAnyModelAssets(modelsRoot) && store.HasVoice(parsed.Bare);

        public int SampleRateHintFor(StampCachedVoiceStore store, VoiceId parsed) => Descriptor.DefaultSampleRate;

        public ISynthesizer CreateSynthesizer(
            StampCachedVoiceStore store,
            VoiceId parsed,
            string baseDir,
            string modelsRoot,
            string precision,
            string requestedProvider,
            int deviceId,
            int intraOp,
            int interOp,
            long maxOptCacheBytes,
            WindowsEngineAuxPool auxPool,
            out string actualProvider,
            out List<AuxLease>? auxLeases)
        {
            auxLeases = null;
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
                OptCacheDir: OptCacheManager.CacheDirectoryFor(modelsRoot));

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

        public SynthesisOptions BuildOptions(
            VoiceId parsed, string lang, float synthSpeed, EngineSettings resolved, bool allowInlineCodeSwitch, ISynthesizer synth) =>
            new PhononOptions(
                VoiceId: parsed.Bare,
                SilenceSeconds: Math.Clamp(resolved.SynthesisSilenceSec, 0f, 2f));

        public void PostPreload(ISynthesizer synth, VoiceId parsed)
        {
            if (synth is PhononSynthesizer phonon && !string.IsNullOrWhiteSpace(parsed.Bare))
            {
                try { phonon.WarmVoicePrefix(parsed.Bare); } catch { }
            }
        }
    }

    private sealed class BlueTtsWindowsProvider : IWindowsEngineProvider
    {
        public VoiceEngine Engine => VoiceEngine.BlueTts;
        public EngineDescriptor Descriptor => EngineCapabilities.BlueTts;
        public string SlotKeyFor(VoiceId parsed, string precision) => $"bluetts:{precision}";

        public string ResolvePrecision(string modelsRoot, string? requestedPrecision) =>
            BlueTtsAssets.ResolveInstalledPrecision(modelsRoot, requestedPrecision)
            ?? Descriptor.ResolvePrecision(requestedPrecision);

        public bool IsVoiceInstalled(StampCachedVoiceStore store, string modelsRoot, VoiceId parsed) =>
            BlueTtsAssets.IsCoreInstalled(modelsRoot) && store.HasVoice(parsed.Bare);

        public int SampleRateHintFor(StampCachedVoiceStore store, VoiceId parsed) => Descriptor.DefaultSampleRate;

        public ISynthesizer CreateSynthesizer(
            StampCachedVoiceStore store,
            VoiceId parsed,
            string baseDir,
            string modelsRoot,
            string precision,
            string requestedProvider,
            int deviceId,
            int intraOp,
            int interOp,
            long maxOptCacheBytes,
            WindowsEngineAuxPool auxPool,
            out string actualProvider,
            out List<AuxLease>? auxLeases)
        {
            string installedPrecision = BlueTtsAssets.ResolveInstalledPrecision(modelsRoot, precision)
                ?? throw new FileNotFoundException(
                    $"BlueTTS V3 ONNX models are missing under '{BlueTtsAssets.DirectoryFor(modelsRoot)}'. Install a BlueTTS voice in the Control Panel's Voices tab.");

            string optCacheDir = OptCacheManager.CacheDirectoryFor(modelsRoot);
            var (polyg2p, pgLease) = auxPool.GetOrCreatePolyg2p(modelsRoot, WindowsEngineManager.EngineArchDirFor(baseDir));
            auxLeases = [pgLease];
            RenikudPlusPhonemizer? renikud = null;
            if (BlueTtsAssets.HasHebrewPack(modelsRoot))
            {
                var (rk, rkLease) = auxPool.GetOrCreateRenikud(
                    modelsRoot, ExecutionProviders.Cpu, intraOp, interOp, optCacheDir, maxOptCacheBytes);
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

        public SynthesisOptions BuildOptions(
            VoiceId parsed, string lang, float synthSpeed, EngineSettings resolved, bool allowInlineCodeSwitch, ISynthesizer synth)
        {
            string blueLang = BlueTtsAssets.NormalizeModelLanguage(lang);
            int steps = Math.Clamp(resolved.TotalStep > 0 ? resolved.TotalStep : BlueTtsAssets.DefaultSteps, 2, 24);
            float cfgScale = resolved.CfgScale is > 0f and var c
                ? Math.Clamp(c, 1.0f, 10.0f)
                : BlueTtsAssets.DefaultCfgScale;
            return new BlueTtsOptions(
                VoiceId: parsed.Bare,
                Language: blueLang,
                TotalStep: steps,
                Speed: Math.Clamp(synthSpeed, 0.5f, 2.0f),
                CfgScale: cfgScale,
                AllowInlineCodeSwitch: allowInlineCodeSwitch,
                SilenceSeconds: Math.Min(Math.Clamp(resolved.SynthesisSilenceSec, 0f, 2f), 0.5f));
        }
    }
}
