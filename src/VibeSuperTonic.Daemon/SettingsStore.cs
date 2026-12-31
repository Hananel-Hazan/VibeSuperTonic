using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Daemon;

internal sealed record ConfigState(
    LinuxSettings Settings,
    JsonObject? RawSettings,
    ConcurrentDictionary<string, LinuxSettings> Scoped,
    PronunciationsConfig Pronunciations,
    IReadOnlyList<Regex?> Compiled,
    SpeechSessionOptions SessionOptions,
    float SynthSpeed,
    double SupertonicStretch,
    double RequestedRate,
    bool Writable,
    IReadOnlyList<string> Notes);

internal sealed record EngineRuntimeAdapter(
    VoiceEngine Engine,
    EngineDescriptor Descriptor,
    int UnqualifiedPriority,
    int BenchmarkPriority,
    bool IsFallbackOwner,
    Func<string, bool> IsVoiceInstalled,
    Func<IReadOnlyList<string>> InstalledVoices,
    Func<string?, string?> ResolvePrecision,
    Func<string, bool> SupportsLanguage,
    Func<string?, string?, bool> HasAssetsForPrecision,
    Func<string, LinuxSettings, string> LanguageForVoice,
    Func<string, int> SampleRateHint,
    Func<string, string?, LinuxSettings, double, double, int?, HostConfig.UtterancePlan> PlanUtterance,
    Func<ConfigState, string?, object?, string, string?, string?> ResolveBenchmarkSampleLang,
    Func<ConfigState, string?, string?> ResolveRepresentativeVoice,
    Func<ConfigState, string?, string?, string?, IReadOnlyList<PreloadWarmupStep>> BuildWarmupSteps);

/// <summary>
/// Owns atomic loading and mtime-cached reloading of <c>settings.json</c> and
/// <c>pronunciations.json</c>, per-engine/per-voice scoped settings resolution,
/// and the per-engine runtime adapters.
/// </summary>
internal sealed class SettingsStore
{
    public const int MaxInterChunkSilenceMs = 10_000;

    private readonly object _gate = new();
    private volatile ConfigState _state;
    private long _settingsMtime = long.MinValue;
    private long _pronMtime = long.MinValue;
    private bool _everLoaded;

    private LanguageRouter? _router;
    private Dictionary<VoiceEngine, EngineRuntimeAdapter> _adapters = new();
    private EngineRuntimeAdapter[] _adaptersByUnqualifiedPriority = [];
    private EngineRuntimeAdapter[] _adaptersByBenchmarkPriority = [];
    private readonly ConcurrentDictionary<EngineDescriptor, EngineRuntimeAdapter> _dynamicAdapters = new(ReferenceEqualityComparer.Instance);

    internal readonly StampCachedVoiceStore SupertonicStore;
    internal readonly StampCachedVoiceStore KokoroStore;
    internal readonly StampCachedVoiceStore PhononStore;
    internal readonly StampCachedVoiceStore BlueTtsStore;

    public SettingsStore(string dataDir, string modelsRoot)
    {
        DataDir = dataDir;
        ModelsRoot = modelsRoot;
        PiperVoices = new PiperVoiceStore(modelsRoot);
        KokoroVoices = new KokoroVoiceStore(modelsRoot);
        PhononVoices = new PhononVoiceStore(modelsRoot);
        BlueTtsVoices = new BlueTtsVoiceStore(modelsRoot);
        SupertonicStore = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Supertonic);
        KokoroStore = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Kokoro);
        PhononStore = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Phonon);
        BlueTtsStore = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.BlueTts);
        _state = new ConfigState(
            new LinuxSettings(), null, new ConcurrentDictionary<string, LinuxSettings>(StringComparer.Ordinal),
            new PronunciationsConfig(), Array.Empty<Regex?>(), new SpeechSessionOptions(),
            SpeechRate.DefaultEngineSpeed, 1.0, SpeechRate.DefaultEngineSpeed, false, Array.Empty<string>());
    }

    internal void BindRouter(LanguageRouter router)
    {
        _router = router;
        _adapters = BuildAdapters(router);
        _adaptersByUnqualifiedPriority = _adapters.Values.OrderBy(a => a.UnqualifiedPriority).ToArray();
        _adaptersByBenchmarkPriority = _adapters.Values.OrderBy(a => a.BenchmarkPriority).ToArray();
    }

    public string DataDir { get; }
    public string ModelsRoot { get; }
    public PiperVoiceStore PiperVoices { get; }
    public KokoroVoiceStore KokoroVoices { get; }
    public PhononVoiceStore PhononVoices { get; }
    public BlueTtsVoiceStore BlueTtsVoices { get; }
    public string SettingsPath => LinuxDataPaths.SettingsFile(DataDir);
    public string PronunciationsPath => LinuxDataPaths.PronunciationsFile(DataDir);

    internal ConfigState CurrentState => _state;
    public LinuxSettings Settings => _state.Settings;
    public PronunciationsConfig Pronunciations => _state.Pronunciations;
    public IReadOnlyList<Regex?> Compiled => _state.Compiled;
    public SpeechSessionOptions SessionOptions => _state.SessionOptions;
    public bool Writable => _state.Writable;
    public IReadOnlyList<string> Notes => _state.Notes;
    public string ConfiguredVoice => ConfiguredVoiceOf(_state.Settings);

    internal static string ConfiguredVoiceOf(LinuxSettings settings) =>
        string.IsNullOrWhiteSpace(settings.VoiceId) ? settings.DefaultVoice : settings.VoiceId.Trim();

    private static int ClampSilence(int ms) => Math.Clamp(ms, 0, MaxInterChunkSilenceMs);

    public bool Reload(bool force = false)
    {
        long s = MtimeTicks(SettingsPath);
        long p = MtimeTicks(PronunciationsPath);
        lock (_gate)
        {
            if (!force && _everLoaded && s == _settingsMtime && p == _pronMtime) return false;

            var notes = new List<string>();
            bool writable = LinuxDataPaths.TryEnsureWritable(DataDir);
            if (!writable) notes.Add($"{DataDir} is not writable — settings load but cannot be saved.");

            var settings = LoadSettings(SettingsPath, notes, out var rawSettings);
            var pronunciations = LoadPronunciations(PronunciationsPath, notes);

            var compiled = new Regex?[pronunciations.Rules.Count];
            for (int i = 0; i < pronunciations.Rules.Count; i++)
            {
                compiled[i] = PronunciationsConfig.Compile(pronunciations.Rules[i]);
                if (compiled[i] is null && pronunciations.Rules[i].Enabled)
                    notes.Add($"pronunciation rule {i + 1} (\"{pronunciations.Rules[i].Match}\") did not compile and is skipped.");
            }

            var (synthSpeed, stretch) = SpeechRate.Compute(settings.EngineSpeed, settings.DspRate, settings.RateClampCeiling);
            float engine = settings.EngineSpeed > 0 ? settings.EngineSpeed : SpeechRate.DefaultEngineSpeed;
            float dsp = settings.DspRate > 0 ? settings.DspRate : 1.0f;

            var sessionOptions = new SpeechSessionOptions(
                Pronunciations: pronunciations.Enabled ? pronunciations : null,
                CompiledPronunciations: pronunciations.Enabled ? compiled : null,
                MaxChunkChars: settings.MaxChunkChars,
                MinChunkChars: settings.MinChunkChars,
                StretchFactor: stretch,
                VolumeScale: SpeechRate.VolumeScale(settings.VolumeTrimDb),
                InterChunkSilenceMs: ClampSilence(settings.InterChunkSilenceMs),
                CutSecondAtClause: true,
                TrimChunkEdges: settings.TrimChunkEdges,
                TrimLeadingSilence: settings.TrimLeadingSilence ?? false,
                PitchSemitones: Math.Clamp(settings.PitchSemitones, PitchShift.MinSemitones, PitchShift.MaxSemitones),
                Language: SupertonicLanguages.Normalize(settings.Language),
                TextCleanup: settings.TextCleanup ?? new TextCleanupOptions());

            _state = new ConfigState(
                settings, rawSettings, new ConcurrentDictionary<string, LinuxSettings>(StringComparer.Ordinal),
                pronunciations, compiled, sessionOptions, synthSpeed, stretch, engine * dsp, writable, notes);
            _settingsMtime = s;
            _pronMtime = p;
            _everLoaded = true;
            return true;
        }
    }

    public LinuxSettings SettingsFor(string? voice) => SettingsFor(_state, voice);

    internal LinuxSettings SettingsFor(ConfigState state, string? voice)
    {
        if (state.RawSettings is null) return state.Settings;
        string effective = string.IsNullOrWhiteSpace(voice) ? ConfiguredVoiceOf(state.Settings) : voice.Trim();
        var id = VoiceId.Parse(effective);
        var resolvedEngine = _router!.ResolveEngine(state, voice);
        string engine = EngineCapabilities.For(resolvedEngine).Key;
        string key = SettingsScope.KeyFor(new VoiceId(resolvedEngine, id.Bare));

        if (!SettingsScope.Has(state.RawSettings, SettingsScopeKind.Engine, engine, key)
            && !SettingsScope.Has(state.RawSettings, SettingsScopeKind.Voice, engine, key))
            return state.Settings;

        return state.Scoped.GetOrAdd(engine + "|" + key, _ =>
        {
            var merged = ScopedSettingsResolver.ResolveFor(
                state.RawSettings, effective, bare => _router.ResolveUnqualifiedEngine(bare) ?? VoiceEngine.Supertonic);
            try { return merged.Deserialize(HostConfigJsonContext.Default.LinuxSettings) ?? state.Settings; }
            catch (JsonException) { return state.Settings; }
        });
    }

    public SpeechSessionOptions SessionOptionsFor(string? voice)
    {
        var state = _state;
        var s = SettingsFor(state, voice);
        var engine = _router!.ResolveEngine(state, voice);
        string activeLang = _router.LanguageForVoice(state, voice, s);
        if (ReferenceEquals(s, state.Settings) && engine == VoiceEngine.Supertonic
            && string.Equals(activeLang, state.SessionOptions.Language, StringComparison.Ordinal))
            return state.SessionOptions;

        var (_, stretch) = EngineCapabilities.For(engine).ComputeRate(s.EngineSpeed, s.DspRate, s.RateClampCeiling);
        return state.SessionOptions with
        {
            MaxChunkChars = s.MaxChunkChars,
            MinChunkChars = s.MinChunkChars,
            StretchFactor = stretch,
            VolumeScale = SpeechRate.VolumeScale(s.VolumeTrimDb),
            InterChunkSilenceMs = ClampSilence(s.InterChunkSilenceMs),
            TrimChunkEdges = s.TrimChunkEdges,
            TrimLeadingSilence = s.TrimLeadingSilence ?? false,
            PitchSemitones = Math.Clamp(s.PitchSemitones, PitchShift.MinSemitones, PitchShift.MaxSemitones),
            Language = activeLang,
        };
    }

    internal EngineRuntimeAdapter? GetAdapterOrNull(VoiceEngine engine)
    {
        if (_adapters.TryGetValue(engine, out var builtIn)) return builtIn;
        var desc = EngineCapabilities.ForOrNull(engine);
        return desc is null ? null : _dynamicAdapters.GetOrAdd(desc, CreateDescriptorAdapter);
    }

    internal EngineRuntimeAdapter GetAdapter(VoiceEngine engine) =>
        GetAdapterOrNull(engine) ?? throw new ArgumentOutOfRangeException(nameof(engine), engine, $"Unsupported engine '{engine}'.");

    internal IReadOnlyList<EngineRuntimeAdapter> GetAdaptersByUnqualifiedPriority() =>
        GetOrderedAdapters(_adaptersByUnqualifiedPriority, static a => a.UnqualifiedPriority);

    internal IReadOnlyList<EngineRuntimeAdapter> GetAdaptersByBenchmarkPriority() =>
        GetOrderedAdapters(_adaptersByBenchmarkPriority, static a => a.BenchmarkPriority);

    private IReadOnlyList<EngineRuntimeAdapter> GetOrderedAdapters(EngineRuntimeAdapter[] cached, Func<EngineRuntimeAdapter, int> priority)
    {
        var all = EngineCapabilities.All;
        if (all.Count == _adapters.Count) return cached;
        var list = new List<EngineRuntimeAdapter>(all.Count);
        foreach (var desc in all) if (GetAdapterOrNull(desc.Engine) is { } a) list.Add(a);
        list.Sort((a, b) => priority(a).CompareTo(priority(b)));
        return list;
    }

    private Dictionary<VoiceEngine, EngineRuntimeAdapter> BuildAdapters(LanguageRouter router)
    {
        var piper = new EngineRuntimeAdapter(
            VoiceEngine.Piper, EngineCapabilities.Piper, UnqualifiedPriority: 10, BenchmarkPriority: 40, IsFallbackOwner: false,
            bare => PiperVoices.ModelPath(bare) is not null, () => PiperVoices.Voices,
            p => EngineCapabilities.Piper.ResolvePrecision(p), _ => false,
            (bare, _) => !string.IsNullOrWhiteSpace(bare) && PiperVoices.ModelPath(bare) is not null,
            (bare, _) => PiperLanguageForVoice(bare),
            bare => PiperVoices.Config(bare)?.SampleRate ?? EngineCapabilities.Piper.DefaultSampleRate,
            PlanPiperUtterance,
            (_, bare, _, effLang, _) => !string.IsNullOrWhiteSpace(bare) && PiperVoices.Config(bare)?.IsPhonikud == true ? "he" : effLang,
            (_, _) => PiperVoices.Voices.Count > 0 ? VoiceId.For(VoiceEngine.Piper, PiperVoices.Voices[0]).ToString() : null,
            (state, bare, voiceOverride, _) => BuildPiperWarmupSteps(router, state, bare, voiceOverride));

        var kokoro = new EngineRuntimeAdapter(
            VoiceEngine.Kokoro, EngineCapabilities.Kokoro, UnqualifiedPriority: 20, BenchmarkPriority: 20, IsFallbackOwner: false,
            bare => KokoroVoices.VoicePath(bare) is not null || KokoroStore.VoicePath(bare) is not null,
            () => KokoroStore.Voices, p => KokoroVoices.ResolvePrecision(p), _ => false,
            (bare, raw) => !string.IsNullOrWhiteSpace(bare)
                && (KokoroVoices.VoicePath(bare) is not null || KokoroStore.VoicePath(bare) is not null)
                && (KokoroVoices.ResolveModel(router.PrecisionFor(raw)) is not null || KokoroStore.HasModel),
            (bare, _) => LanguageRouter.KokoroLanguageForVoice(bare), _ => EngineCapabilities.Kokoro.DefaultSampleRate,
            (voiceId, _, sc, _, scopedDsp, _) =>
            {
                var desc = EngineCapabilities.Kokoro;
                var (speed, stretch) = desc.ComputeRate(sc.EngineSpeed, (float)scopedDsp, sc.RateClampCeiling);
                return new HostConfig.UtterancePlan(new KokoroOptions(voiceId, LanguageRouter.KokoroLanguageForVoice(voiceId), speed, sc.SynthesisSilenceSec), stretch, desc.Key, null);
            },
            (_, bare, _, _, _) => LanguageRouter.KokoroLanguageForVoice(bare ?? ""),
            (_, _) => KokoroStore.Voices.Count > 0 ? VoiceId.For(VoiceEngine.Kokoro, KokoroStore.Voices[0]).ToString() : null,
            (_, bare, _, _) => string.IsNullOrWhiteSpace(bare) ? [] :
                [new PreloadWarmupStep(VoiceSampleText.WarmupWordForLanguage(LanguageRouter.KokoroLanguageForVoice(bare)),
                    new KokoroOptions(bare, LanguageRouter.KokoroLanguageForVoice(bare), Speed: 1.0f, SilenceSeconds: 0f), GpuOnly: true)]);

        var phonon = new EngineRuntimeAdapter(
            VoiceEngine.Phonon, EngineCapabilities.Phonon, UnqualifiedPriority: 30, BenchmarkPriority: 30, IsFallbackOwner: false,
            bare => PhononVoices.HasVoice(bare) || PhononStore.HasVoice(bare), () => PhononStore.Voices,
            p => PhononVoices.ResolveEffectivePrecision(p) ?? EngineCapabilities.Phonon.ResolvePrecision(p), _ => false,
            (bare, raw) => !string.IsNullOrWhiteSpace(bare)
                && (PhononVoices.HasVoice(bare) || PhononStore.HasVoice(bare))
                && (PhononVoices.ResolveModelPaths(router.PrecisionFor(raw)) is not null || PhononStore.HasModel),
            (_, _) => "en", _ => EngineCapabilities.Phonon.DefaultSampleRate,
            (voiceId, _, sc, _, scopedDsp, _) =>
            {
                var desc = EngineCapabilities.Phonon;
                var (_, stretch) = desc.ComputeRate(sc.EngineSpeed, (float)scopedDsp, sc.RateClampCeiling);
                return new HostConfig.UtterancePlan(new PhononOptions(voiceId, SilenceSeconds: sc.SynthesisSilenceSec), stretch, desc.Key, null);
            },
            (_, _, _, _, _) => "en",
            (_, _) => PhononStore.Voices.Count > 0 ? VoiceId.For(VoiceEngine.Phonon, PhononStore.Voices[0]).ToString() : null,
            (_, _, _, _) => []);

        var blueTts = new EngineRuntimeAdapter(
            VoiceEngine.BlueTts, EngineCapabilities.BlueTts, UnqualifiedPriority: 40, BenchmarkPriority: 10, IsFallbackOwner: false,
            bare => BlueTtsVoices.HasVoice(bare) || BlueTtsStore.HasVoice(bare), () => BlueTtsStore.Voices,
            p => BlueTtsVoices.ResolveEffectivePrecision(p) ?? EngineCapabilities.BlueTts.ResolvePrecision(p), _ => true,
            (bare, raw) => !string.IsNullOrWhiteSpace(bare)
                && (BlueTtsVoices.HasVoice(bare) || BlueTtsStore.HasVoice(bare))
                && (BlueTtsVoices.ResolveEffectivePrecision(router.PrecisionFor(raw)) is not null || BlueTtsStore.HasModel),
            (_, sc) => string.IsNullOrWhiteSpace(sc.Language) ? "he" : sc.Language.Trim(),
            _ => EngineCapabilities.BlueTts.DefaultSampleRate,
            PlanBlueTtsUtterance,
            (_, _, planOpt, effLang, _) => planOpt is BlueTtsOptions bOpt ? bOpt.Language : effLang,
            (_, _) => BlueTtsStore.Voices.Count > 0 ? VoiceId.For(VoiceEngine.BlueTts, BlueTtsStore.Voices[0]).ToString() : null,
            (state, bare, _, langOv) => router.BuildBlueTtsWarmupSteps(state, bare, langOv));

        var supertonic = new EngineRuntimeAdapter(
            VoiceEngine.Supertonic, EngineCapabilities.Supertonic, UnqualifiedPriority: 100, BenchmarkPriority: 50, IsFallbackOwner: true,
            bare => { string dir = Path.Combine(ModelsRoot, EngineCapabilities.Supertonic.StoreFolderName); return Directory.Exists(dir) && StorePath.Under(dir, bare + ".json") is { } p && File.Exists(p); },
            () => SupertonicStore.Voices, p => EngineCapabilities.Supertonic.ResolvePrecision(p), _ => true,
            (_, _) => Directory.Exists(Path.Combine(ModelsRoot, EngineCapabilities.Supertonic.OnnxFolderName)),
            (_, sc) => SupertonicLanguages.Normalize(sc.Language), _ => EngineCapabilities.Supertonic.DefaultSampleRate,
            (voiceId, lang, sc, _, scopedDsp, _) =>
            {
                var (synthSpeed, stretch) = SpeechRate.Compute(sc.EngineSpeed, (float)scopedDsp, sc.RateClampCeiling);
                return new HostConfig.UtterancePlan(new SupertonicOptions(voiceId, SupertonicLanguages.Normalize(lang ?? sc.Language), sc.TotalStep, synthSpeed, sc.SynthesisSilenceSec), stretch, EngineCapabilities.Supertonic.Key, null);
            },
            (_, _, planOpt, effLang, _) => planOpt is SupertonicOptions sOpt ? sOpt.Language : effLang,
            (_, voiceOverride) => router.BenchmarkVoiceFor(voiceOverride),
            (state, bare, voiceOv, langOv) => router.BuildSupertonicWarmupSteps(state, bare, voiceOv, langOv));

        return new Dictionary<VoiceEngine, EngineRuntimeAdapter>
        {
            [VoiceEngine.Piper] = piper, [VoiceEngine.Kokoro] = kokoro, [VoiceEngine.Phonon] = phonon,
            [VoiceEngine.BlueTts] = blueTts, [VoiceEngine.Supertonic] = supertonic,
        };
    }

    private string PiperLanguageForVoice(string bare)
    {
        int dash = bare.IndexOf('-');
        if (dash > 0 && LanguageRouter.IsLocalePrefix(bare[..dash])) return bare[..dash];
        if (PiperVoices.Config(bare) is { } pv)
        {
            if (!string.IsNullOrWhiteSpace(pv.LanguageCode)) return pv.LanguageCode;
            if (!string.IsNullOrWhiteSpace(pv.EspeakVoice)) return pv.EspeakVoice;
            if (pv.IsPhonikud) return "he";
        }
        return dash > 0 ? bare[..dash] : "en";
    }

    private HostConfig.UtterancePlan PlanPiperUtterance(
        string voiceId, string? language, LinuxSettings scoped, double rate, double scopedDsp, int? speaker)
    {
        if (PiperVoices.Config(voiceId) is not { } pv)
        {
            var (fbSpeed, fbStretch) = SpeechRate.Compute(scoped.EngineSpeed, (float)scopedDsp, scoped.RateClampCeiling);
            return new(new SupertonicOptions(voiceId, SupertonicLanguages.Normalize(language ?? scoped.Language), scoped.TotalStep, fbSpeed, scoped.SynthesisSilenceSec), fbStretch, EngineCapabilities.Supertonic.Key, null);
        }
        var cal = PiperVoices.Calibration(voiceId);
        var plan = cal?.Plan(rate) ?? PiperRateCalibration.Reciprocal(rate, pv.LengthScale);
        var opts = new PiperOptions(voiceId, plan.LengthScale, pv.NoiseScale, pv.NoiseW, SpeakerId: speaker ?? 0, SilenceSeconds: scoped.SynthesisSilenceSec);
        string? note = cal is null && Math.Abs(rate - 1.0) > 0.01
            ? $"'{voiceId}' has not been measured yet, so {rate:F2}x is approximate — the daemon is measuring it now and the next reading will be exact"
            : null;
        return new(opts, plan.StretchFactor, EngineCapabilities.Piper.Key, note);
    }

    private IReadOnlyList<PreloadWarmupStep> BuildPiperWarmupSteps(LanguageRouter router, ConfigState state, string? bareVoice, string? voiceOverride)
    {
        if (string.IsNullOrWhiteSpace(bareVoice) || PiperVoices.Config(bareVoice) is not { } cfg) return [];
        string qualified = VoiceId.For(VoiceEngine.Piper, bareVoice).ToString();
        string piperLang = cfg.IsPhonikud ? "he" : router.LanguageForVoice(state, qualified, state.Settings);
        int speakerId = 0;
        string startupRaw = string.IsNullOrWhiteSpace(voiceOverride) ? ConfiguredVoiceOf(state.Settings) : voiceOverride.Trim();
        if (VoiceId.TryParse(startupRaw, out var parsed)
            && string.Equals(parsed.Bare, bareVoice, StringComparison.OrdinalIgnoreCase)
            && parsed.Speaker is > 0 and var spk)
            speakerId = cfg.NumSpeakers > 1 ? Math.Clamp(spk, 0, cfg.NumSpeakers - 1) : 0;
        return [new PreloadWarmupStep(VoiceSampleText.WarmupWordForLanguage(piperLang),
            new PiperOptions(bareVoice, cfg.LengthScale, cfg.NoiseScale, cfg.NoiseW, SpeakerId: speakerId, SilenceSeconds: 0f), GpuOnly: true)];
    }

    private static HostConfig.UtterancePlan PlanBlueTtsUtterance(
        string voiceId, string? language, LinuxSettings scoped, double rate, double scopedDsp, int? speaker)
    {
        var desc = EngineCapabilities.BlueTts;
        var (speed, stretch) = desc.ComputeRate(scoped.EngineSpeed, (float)scopedDsp, scoped.RateClampCeiling);
        string lang = !string.IsNullOrWhiteSpace(language) ? language.Trim() : (string.IsNullOrWhiteSpace(scoped.Language) ? "he" : scoped.Language.Trim());
        var opts = new BlueTtsOptions(
            voiceId, lang, Math.Clamp(scoped.TotalStep, 1, 64), speed,
            Math.Clamp(scoped.CfgScale, (float)KnobRanges.CfgScaleMin, (float)KnobRanges.CfgScaleMax),
            AllowInlineCodeSwitch: string.Equals(BlueTtsAssets.NormalizeModelLanguage(lang), "he", StringComparison.OrdinalIgnoreCase),
            SilenceSeconds: scoped.SynthesisSilenceSec);
        return new(opts, stretch, desc.Key, null);
    }

    private EngineRuntimeAdapter CreateDescriptorAdapter(EngineDescriptor desc)
    {
        var store = new StampCachedVoiceStore(ModelsRoot, desc);
        string defaultLang = desc.SupportedLanguages.FirstOrDefault() ?? "en";
        return new EngineRuntimeAdapter(
            desc.Engine, desc, UnqualifiedPriority: 35, BenchmarkPriority: 25, IsFallbackOwner: false,
            bare => store.HasVoice(bare), () => store.Voices, p => desc.ResolvePrecision(p),
            lang => desc.SupportedLanguages.Any(l => PronunciationRule.MatchesLanguage(lang, l)),
            (bare, _) => !string.IsNullOrWhiteSpace(bare) && store.HasVoice(bare),
            (_, sc) => !string.IsNullOrWhiteSpace(sc.Language) && desc.SupportsPerUtteranceLanguage ? sc.Language.Trim() : defaultLang,
            _ => desc.DefaultSampleRate,
            (voiceId, language, sc, _, scopedDsp, _) =>
            {
                var (synthSpeed, stretch) = desc.ComputeRate(sc.EngineSpeed, (float)scopedDsp, sc.RateClampCeiling);
                string effLang = !string.IsNullOrWhiteSpace(language) ? language.Trim()
                    : (!string.IsNullOrWhiteSpace(sc.Language) && desc.SupportsPerUtteranceLanguage ? sc.Language.Trim() : defaultLang);
                string qv = VoiceId.For(desc.Engine, voiceId).ToString();
                SynthesisOptions opts = desc.SupportsDiffusionSteps || desc.SupportsCfgScale
                    ? new BlueTtsOptions(qv, effLang, Math.Clamp(sc.TotalStep, 1, 64), synthSpeed,
                        Math.Clamp(sc.CfgScale, (float)KnobRanges.CfgScaleMin, (float)KnobRanges.CfgScaleMax), SilenceSeconds: sc.SynthesisSilenceSec)
                    : desc.SpeedMode == EngineSpeedMode.DspOnly
                        ? new PhononOptions(qv, SilenceSeconds: sc.SynthesisSilenceSec)
                        : new KokoroOptions(qv, effLang, synthSpeed, sc.SynthesisSilenceSec);
                return new(opts, stretch, desc.Key, null);
            },
            (_, _, _, effLang, _) => effLang,
            (_, _) => store.Voices.Count > 0 ? VoiceId.For(desc.Engine, store.Voices[0]).ToString() : null,
            (_, _, _, _) => []);
    }

    private static long MtimeTicks(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : long.MinValue; }
        catch { return long.MinValue; }
    }

    private static LinuxSettings LoadSettings(string path, List<string> notes, out JsonObject? rawSettings)
    {
        rawSettings = null;
        if (!File.Exists(path)) return new LinuxSettings();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            rawSettings = SettingsDocument.Parse(reader.ReadToEnd());
            return rawSettings.Deserialize(HostConfigJsonContext.Default.LinuxSettings) ?? new LinuxSettings();
        }
        catch (Exception ex) { rawSettings = null; notes.Add($"could not read {path}: {ex.Message} — using defaults."); return new LinuxSettings(); }
    }

    private static PronunciationsConfig LoadPronunciations(string path, List<string> notes)
    {
        if (!File.Exists(path)) return new PronunciationsConfig();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(fs, HostConfigJsonContext.Default.PronunciationsConfig) ?? new PronunciationsConfig();
        }
        catch (Exception ex) { notes.Add($"could not read {path}: {ex.Message} — no pronunciation rules applied."); return new PronunciationsConfig(); }
    }
}
