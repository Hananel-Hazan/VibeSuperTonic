using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using VibeSuperTonic.Core.Settings;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// The subset of <c>settings.json</c> the Linux daemon can honestly apply.
///
/// <para><b>Why a subset and not the engine's type.</b> <c>EngineSettings</c> is
/// <c>internal</c> to a <c>net10.0-windows</c> project and cannot be referenced
/// from here. Moving it into Core is the right end state and is explicitly
/// <i>not</i> this phase's job: it is a behaviour-affecting change to the
/// shipping platform at the seam that produced R-14, and the plan puts it in
/// "the Windows convergence", on its own branch with a TestHarness run either
/// side. So this is a deliberate, temporary duplication of the field names —
/// and the file is shared, so the names must match the engine's exactly.</para>
///
/// <para><b>Deliberately absent.</b> <c>UseDirectML</c>, <c>DirectMLDeviceId</c>,
/// <c>OnnxThreads</c> are not read and are never written — there is no DirectML
/// on Linux, and Phase 0 measured any manual <c>OnnxThreads</c> value at roughly
/// 2x worse than letting ORT choose, including the setting that was harmless on
/// Windows. (<c>OnnxInterOpThreads</c> used to be on this list and is now read:
/// it is a different knob, harmless at its default of 1, and the Tune tab offers
/// it for parity with the Windows Advanced tab.) <c>MaxCpuPercent</c>
/// below overrides that measurement deliberately, for a cost Phase 0 was not
/// measuring — see its own documentation.</para>
///
/// <para><b>DSP.</b> <c>DspRate</c>, <c>VolumeTrimDb</c> and
/// <c>RateClampCeiling</c> are read and applied — <see cref="SpeechRate"/>
/// splits the requested rate between the model and a pitch-preserving
/// time-stretch exactly as the Windows engine does, so the same settings.json
/// speaks at the same speed on both platforms. This was a real gap rather than
/// a theoretical one: the portable install on the development machine carries
/// <c>DspRate: 1.35</c>, and Linux was ignoring it.</para>
///
/// <para><b><c>InterChunkSilenceMs</c> is read as of this change</b>, and was
/// the last Windows key the daemon ignored. The Windows engine writes explicit
/// silence between chunks through the SAPI site; the Linux session now writes
/// the same gap through its own sink. It was left out originally because it
/// changes chunk timing and therefore boundary scheduling — which is exactly why
/// it landed before Phase 6 rather than during it, so the highlight is verified
/// once against final timing instead of twice.</para>
///
/// <para><b>Unknown keys survive a read/write cycle</b> — see
/// <see cref="Extra"/>. The daemon still never writes this file, but Phase 6's
/// Tune tab does, and the discipline has to exist before the writer does.</para>
/// </summary>
public sealed class LinuxSettings
{
    public string DefaultVoice { get; set; } = SettingsSchema.DefaultVoice;

    /// <summary>
    /// The engine-qualified default voice — <c>piper:de_DE-thorsten-high</c> or
    /// <c>supertonic:M1</c>. Supersedes <see cref="DefaultVoice"/> when present.
    ///
    /// <para><b>Why a second key rather than widening the first.</b> The Windows
    /// engine reads this same <c>settings.json</c> and knows nothing about Piper.
    /// It carries unknown keys through its <c>[JsonExtensionData]</c> untouched —
    /// landed one release before there was a writer, for exactly this — so a
    /// Linux user who picks a Piper voice keeps a file the Windows engine can
    /// still read, and it goes on speaking <c>DefaultVoice</c>. Widening the
    /// existing key would have meant Windows reading <c>piper:de_DE-thorsten-high</c>
    /// as a Supertonic style name and failing to find it.</para>
    ///
    /// <para>Empty means "not set", which is why it is not null: the file is
    /// hand-editable and a key someone blanked should mean the same as a key
    /// they removed.</para>
    /// </summary>
    public string VoiceId { get; set; } = "";
    public string Language { get; set; } = SettingsSchema.DefaultLanguage;
    public int TotalStep { get; set; } = SettingsSchema.DefaultTotalStep;
    public float EngineSpeed { get; set; } = SettingsSchema.DefaultEngineSpeed;
    public float DspRate { get; set; } = SettingsSchema.DefaultDspRate;
    public float VolumeTrimDb { get; set; } = SettingsSchema.DefaultVolumeTrimDb;
    public float RateClampCeiling { get; set; } = SettingsSchema.DefaultRateClampCeiling;
    public float SynthesisSilenceSec { get; set; } = SettingsSchema.DefaultSynthesisSilenceSec;
    public int MaxChunkChars { get; set; } = SettingsSchema.DefaultMaxChunkChars;
    public int MinChunkChars { get; set; } = SettingsSchema.DefaultMinChunkChars;

    /// <summary>
    /// Silence between one chunk and the next, milliseconds. Default 200,
    /// matching the Windows engine, so the same file paces both platforms alike.
    ///
    /// <para>Real audio in the stream rather than a scheduling hint, so it moves
    /// every boundary after it — <see cref="SpeechSession"/> counts it into the
    /// stream position before planning the next chunk. Zero removes the gap
    /// entirely and runs sentences together.</para>
    /// </summary>
    // 0 since 0.3.0 (was 200): chunk edges are now trimmed to the voice's own
    // pause (EdgeSilence), and 200 on top of that was a wait the user heard as
    // one. Still added at a sentence end when set; never at a mid-sentence cut.
    public int InterChunkSilenceMs { get; set; } = SettingsSchema.DefaultInterChunkSilenceMs;

    /// <summary>
    /// Read CLIPBOARD when the selection is provably stale. Off by default.
    ///
    /// <para>For applications that render selectable text and never claim
    /// PRIMARY — Gmail's in-frame attachment viewer in Brave is the one this was
    /// found against — the clipboard is the only place the text can be reached
    /// without synthesising keystrokes. With this on, selecting inside such a
    /// viewer, pressing Ctrl+C and then the hotkey works.</para>
    ///
    /// <para>On Wayland the same holds for PdfCraft (egui), measured 2026-10-23:
    /// highlighting there never changes PRIMARY. Data-control has no TIMESTAMP, so
    /// <see cref="WaylandSelectionSource"/> orders the two by what each held at the
    /// previous press instead.</para>
    ///
    /// <para>Off by default because X11 cannot distinguish "the application did
    /// not publish my selection" from "the user pressed the key twice on the
    /// same selection", and in the second case reading the clipboard is the
    /// wrong answer. See <see cref="VibeSuperTonic.Core.Selection.SelectionFreshness"/>.
    /// The explanatory notice is emitted either way.</para>
    /// </summary>
    public bool ClipboardFallback { get; set; }

    /// <summary>
    /// Press Ctrl+C for the user when the selection has not changed since the last
    /// press. Off by default, Wayland only, and read once at daemon start.
    ///
    /// <para>For applications that never publish a highlight — PdfCraft and the
    /// other egui programs, measured 2026-10-23 — so that selecting and pressing
    /// the hotkey reads the new text with no Ctrl+C by hand. The key is sent
    /// through the desktop's RemoteDesktop portal, which asks permission once
    /// (see <see cref="PortalCopyKey"/>).</para>
    ///
    /// <para><b>The cost, measured 2026-10-30: the copy lands in the clipboard
    /// history.</b> The application makes the copy, not this program, and Klipper
    /// records it at once; the daemon's own tools cannot remove one entry. The
    /// copied text also stays on the clipboard afterwards, exactly as after a
    /// Ctrl+C by hand — restoring the previous contents is not built. Both are
    /// why this is a choice the user makes.</para>
    /// </summary>
    public bool AutoCopy { get; set; }

    /// <summary>
    /// Percentage of logical processors inference may use. Default 20.
    ///
    /// <para>ORT's own choice is every core, which is why the desktop stutters
    /// during a read — reported from daily use on a 20-thread machine, where
    /// speed was never the constraint. The request that prompted this was "no
    /// more than 80%"; the measurement said 20% is both lighter and slightly
    /// faster, so the default satisfies the request with room to spare rather
    /// than sitting on it. 100 restores ORT's pick. See
    /// <see cref="VibeSuperTonic.Core.Synthesis.CpuBudget"/> for the numbers,
    /// which are worth reading before raising this: 40% measured as the slowest
    /// setting of all.</para>
    ///
    /// <para>Read at startup, not per utterance: ORT sizes its thread pool when
    /// the session is created, so changing this needs a daemon restart. The
    /// <c>reload</c> verb will not move it.</para>
    ///
    /// <para><b>Only consulted when there is no usable measurement.</b>
    /// <c>vst-ctl benchmark</c> writes <c>data/benchmark.json</c>, and a profile
    /// that still describes this machine wins over this percentage — see
    /// <see cref="VibeSuperTonic.Core.Synthesis.ExecutionDecision"/>. This
    /// remains the answer for a machine that has never been swept, and the
    /// fallback for one whose profile no longer applies. <c>vst-ctl config</c>
    /// reports which of the two is in force and why.</para>
    /// </summary>
    public int MaxCpuPercent { get; set; } = SettingsSchema.DefaultMaxCpuPercent;

    /// <summary>
    /// Threads ORT may use to run different operators at once. Default 1.
    /// </summary>
    public int OnnxInterOpThreads { get; set; } = SettingsSchema.DefaultOnnxInterOpThreads;

    /// <summary>
    /// Which execution provider to render on: <c>auto</c>, <c>cpu</c> or
    /// <c>gpu</c>. Default <c>auto</c>.
    ///
    /// <para><c>auto</c> means "what the benchmark chose, subject to the battery
    /// rule" — so on a machine that has never been swept, or one with no GPU
    /// provider pack installed, it means CPU. The two explicit values are a
    /// person overriding a measurement, which is allowed: someone permanently
    /// plugged into a dock can set <c>gpu</c> and mean it.</para>
    ///
    /// <para><b>It cannot conjure a GPU.</b> With no provider pack, no driver or
    /// no device, <c>gpu</c> still renders on the CPU — and <c>config</c> says
    /// which of those it was rather than reporting a setting back as if it were
    /// an outcome.</para>
    ///
    /// <para>Read per utterance, unlike <see cref="MaxCpuPercent"/>: the provider
    /// is bound to the ONNX session, and Phase 8b builds a new session between
    /// utterances precisely so this does not need a restart.</para>
    ///
    /// <para><b>Linux-only, and absent from the Windows engine's settings type.</b>
    /// It survives a round trip on Windows through that type's own extension-data
    /// dictionary, the same mechanism <see cref="Extra"/> provides here.</para>
    /// </summary>
    public string Provider { get; set; } = SettingsSchema.DefaultProvider;

    /// <summary>
    /// Use the GPU while running on battery. Off by default.
    ///
    /// <para><b>Requested explicitly, and it is the right default.</b> A discrete
    /// GPU on a laptop is the difference between a machine that lasts an
    /// afternoon and one that does not, and nothing is lost by switching: the CPU
    /// path renders about five times faster than real time, so the reading does
    /// not stutter — it only starts a little later.</para>
    ///
    /// <para>Checked at the start of an utterance and never during one. Changing
    /// provider means disposing the ONNX session and building another, roughly a
    /// second, and doing that mid-sentence to chase a power event the user did
    /// not notice would be indefensible.</para>
    /// </summary>
    public bool GpuOnBattery { get; set; }

    // --- Schema v9 multilingual, audio parity, controls & text cleanup settings ---
    public bool AutoDetectLanguage { get; set; }
    public Dictionary<string, string>? LanguageVoices { get; set; }
    public Dictionary<string, string>? ScriptLanguages { get; set; }
    public float PitchSemitones { get; set; } = SettingsSchema.DefaultPitchSemitones;
    public bool TrimChunkEdges { get; set; } = SettingsSchema.DefaultTrimChunkEdges;
    public bool? TrimLeadingSilence { get; set; }
    public string ShortcutsMode { get; set; } = "auto";
    public bool MprisEnabled { get; set; } = true;
    public bool MprisShowTextSnippet { get; set; }
    public bool EarconsEnabled { get; set; }
    public TextCleanupOptions? TextCleanup { get; set; }

    // --- Schema v10 multi-engine memory, cache & precision settings ---
    public int MaxResidentModelMb { get; set; } = SettingsSchema.DefaultMaxResidentModelMb;
    public int IdleUnloadSeconds { get; set; } = SettingsSchema.DefaultIdleUnloadSeconds;
    public int MaxOptCacheMb { get; set; } = SettingsSchema.DefaultMaxOptCacheMb;
    public string Precision { get; set; } = SettingsSchema.DefaultPrecision;
    public float CfgScale { get; set; } = SettingsSchema.DefaultCfgScale;
    public UpdateOptions? Updates { get; set; }

    /// <summary>
    /// Every key this type does not declare, carried through unchanged.
    ///
    /// <para><b>Landed before the writer, deliberately.</b> The daemon only
    /// reads, so today this changes nothing — but Phase 6's Tune tab makes the
    /// UI the second writer of a file that crosses platforms, on the one medium
    /// where that matters: a portable folder on a USB stick, a dual-boot mount,
    /// a synced directory. Without this, the first Linux save erases
    /// <c>UseDirectML</c>, <c>DirectMLDeviceId</c>, <c>OnnxThreads</c>,
    /// <c>PerVoice</c> and anything a later Windows release adds — silently, with
    /// every declared property saving perfectly.</para>
    ///
    /// <para>This is mechanic 4 of the port plan, which the Windows side already
    /// carries on <c>EngineSettings</c> in both the engine and the launcher. The
    /// mechanism it depends on can break invisibly under an SDK bump —
    /// <c>[JsonExtensionData]</c> is not supported by the source generator's
    /// fast-serialization path, so the generator must fall back to metadata mode
    /// for any type declaring it — which is why
    /// <c>LinuxSettingsRoundTripTests</c> pins it rather than a comment
    /// mentioning it.</para>
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

[JsonSourceGenerationOptions(ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(LinuxSettings))]
[JsonSerializable(typeof(PronunciationsConfig))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(TextCleanupOptions))]
[JsonSerializable(typeof(UpdateOptions))]
internal partial class HostConfigJsonContext : JsonSerializerContext { }

/// <summary>
/// The daemon's configuration: <c>settings.json</c> and
/// <c>pronunciations.json</c> from the portable data directory, reloaded when
/// they change.
///
/// <para><b>This is what made Linux apply no pronunciation rules at all.</b>
/// <see cref="SpeechSession"/> has threaded rules through
/// <see cref="SynthTextPipeline"/> since Phase 3 and nothing ever filled them
/// in, so the two platforms spoke the same text differently — and harness step
/// 10's cross-platform boundary agreement held only while the Windows side had
/// no rules either. That is the drift Core exists to prevent, arriving through
/// the one door Core does not cover.</para>
///
/// <para><b>Reload is both automatic and explicit.</b> The Windows engine
/// re-reads on mtime, once per Speak, and costs one <c>stat</c>; matching that
/// means an edit in the UI takes effect on the next utterance on both platforms
/// with no verb involved. The explicit <c>reload</c> verb exists on top of it
/// for scripts, for a UI that wants to force the point, and because "did it
/// pick up my change" should have an answer that is not "speak something and
/// listen".</para>
///
/// <para><b>The daemon does not write these files.</b> The Windows Control
/// Panel writes <c>settings.json</c> and the engine only reads it; Phase 6's
/// app is the same shape, which keeps exactly one writer and leaves the daemon
/// with no concurrency story to get wrong. That is also why there is no
/// <c>config set</c> verb — see the plan's Phase 4b notes.</para>
/// </summary>
public sealed class HostConfig
{
    private sealed record ConfigState(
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

    private readonly object _gate = new();
    private volatile ConfigState _state;
    private long _settingsMtime = long.MinValue;
    private long _pronMtime = long.MinValue;
    private bool _everLoaded;

    private sealed record EngineRuntimeAdapter(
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
        Func<string, string?, LinuxSettings, double, double, int?, UtterancePlan> PlanUtterance,
        Func<ConfigState, string?, object?, string, string?, string?> ResolveBenchmarkSampleLang,
        Func<ConfigState, string?, string?> ResolveRepresentativeVoice,
        Func<ConfigState, string?, string?, string?, IReadOnlyList<PreloadWarmupStep>> BuildWarmupSteps);

    private readonly Dictionary<VoiceEngine, EngineRuntimeAdapter> _adapters;
    private readonly EngineRuntimeAdapter[] _adaptersByUnqualifiedPriority;
    private readonly EngineRuntimeAdapter[] _adaptersByBenchmarkPriority;
    private readonly ConcurrentDictionary<EngineDescriptor, EngineRuntimeAdapter> _dynamicAdapters = new(ReferenceEqualityComparer.Instance);
    private readonly StampCachedVoiceStore _supertonicStore;
    private readonly StampCachedVoiceStore _kokoroStore;
    private readonly StampCachedVoiceStore _phononStore;
    private readonly StampCachedVoiceStore _blueTtsStore;

    public HostConfig(string dataDir, string modelsRoot)
    {
        DataDir = dataDir;
        ModelsRoot = modelsRoot;
        PiperVoices = new PiperVoiceStore(modelsRoot);
        KokoroVoices = new KokoroVoiceStore(modelsRoot);
        PhononVoices = new PhononVoiceStore(modelsRoot);
        BlueTtsVoices = new BlueTtsVoiceStore(modelsRoot);
        _supertonicStore = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Supertonic);
        _kokoroStore = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Kokoro);
        _phononStore = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Phonon);
        _blueTtsStore = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.BlueTts);
        _adapters = BuildAdapters();
        _adaptersByUnqualifiedPriority = _adapters.Values
            .OrderBy(a => a.UnqualifiedPriority)
            .ToArray();
        _adaptersByBenchmarkPriority = _adapters.Values
            .OrderBy(a => a.BenchmarkPriority)
            .ToArray();
        _state = new ConfigState(
            Settings: new LinuxSettings(),
            RawSettings: null,
            Scoped: new ConcurrentDictionary<string, LinuxSettings>(StringComparer.Ordinal),
            Pronunciations: new PronunciationsConfig(),
            Compiled: Array.Empty<Regex?>(),
            SessionOptions: new SpeechSessionOptions(),
            SynthSpeed: SpeechRate.DefaultEngineSpeed,
            SupertonicStretch: 1.0,
            RequestedRate: SpeechRate.DefaultEngineSpeed,
            Writable: false,
            Notes: Array.Empty<string>());
    }

    private Dictionary<VoiceEngine, EngineRuntimeAdapter> BuildAdapters()
    {
        var piper = new EngineRuntimeAdapter(
            Engine: VoiceEngine.Piper,
            Descriptor: EngineCapabilities.Piper,
            UnqualifiedPriority: 10,
            BenchmarkPriority: 40,
            IsFallbackOwner: false,
            IsVoiceInstalled: bare => PiperVoices.ModelPath(bare) is not null,
            InstalledVoices: () => PiperVoices.Voices,
            ResolvePrecision: p => EngineCapabilities.Piper.ResolvePrecision(p),
            SupportsLanguage: _ => false,
            HasAssetsForPrecision: (bare, _) => !string.IsNullOrWhiteSpace(bare) && PiperVoices.ModelPath(bare) is not null,
            LanguageForVoice: (bare, _) =>
            {
                int dash = bare.IndexOf('-');
                if (dash > 0)
                {
                    string prefix = bare[..dash];
                    if (IsLocalePrefix(prefix)) return prefix;
                }
                if (PiperVoices.Config(bare) is { } pv)
                {
                    if (!string.IsNullOrWhiteSpace(pv.LanguageCode)) return pv.LanguageCode;
                    if (!string.IsNullOrWhiteSpace(pv.EspeakVoice)) return pv.EspeakVoice;
                    if (pv.IsPhonikud) return "he";
                }
                return dash > 0 ? bare[..dash] : "en";
            },
            SampleRateHint: bare => PiperVoices.Config(bare)?.SampleRate ?? EngineCapabilities.Piper.DefaultSampleRate,
            PlanUtterance: (voiceId, language, scopedSettings, rate, scopedDsp, speaker) =>
            {
                if (PiperVoices.Config(voiceId) is not { } piperVoice)
                {
                    var (fbSpeed, fbStretch) = SpeechRate.Compute(
                        scopedSettings.EngineSpeed,
                        (float)scopedDsp,
                        scopedSettings.RateClampCeiling);
                    return new UtterancePlan(
                        new SupertonicOptions(
                            voiceId,
                            SupertonicLanguages.Normalize(language ?? scopedSettings.Language),
                            scopedSettings.TotalStep,
                            fbSpeed,
                            scopedSettings.SynthesisSilenceSec),
                        fbStretch,
                        EngineCapabilities.Supertonic.Key,
                        null);
                }
                var calibration = PiperVoices.Calibration(voiceId);
                var plan = calibration?.Plan(rate)
                           ?? PiperRateCalibration.Reciprocal(rate, piperVoice.LengthScale);

                var options = new PiperOptions(
                    voiceId,
                    plan.LengthScale,
                    piperVoice.NoiseScale,
                    piperVoice.NoiseW,
                    SpeakerId: speaker ?? 0,
                    SilenceSeconds: scopedSettings.SynthesisSilenceSec);

                return new UtterancePlan(options, plan.StretchFactor, EngineCapabilities.Piper.Key,
                    calibration is null && Math.Abs(rate - 1.0) > 0.01
                        ? $"'{voiceId}' has not been measured yet, so {rate:F2}x is approximate " +
                          "— the daemon is measuring it now and the next reading will be exact"
                        : null);
            },
            ResolveBenchmarkSampleLang: (_, bare, _, effLang, _) =>
                !string.IsNullOrWhiteSpace(bare) && PiperVoices.Config(bare)?.IsPhonikud == true ? "he" : effLang,
            ResolveRepresentativeVoice: (_, _) =>
                PiperVoices.Voices.Count > 0
                    ? VoiceId.For(VoiceEngine.Piper, PiperVoices.Voices[0]).ToString()
                    : null,
            BuildWarmupSteps: (state, bareVoice, voiceOverride, _) =>
            {
                if (string.IsNullOrWhiteSpace(bareVoice)) return [];
                var cfg = PiperVoices.Config(bareVoice);
                if (cfg is null) return [];
                string qualified = VoiceId.For(VoiceEngine.Piper, bareVoice).ToString();
                string piperLang = cfg.IsPhonikud ? "he" : LanguageForVoice(state, qualified, state.Settings);
                string word = VoiceSampleText.WarmupWordForLanguage(piperLang);
                int speakerId = 0;
                string startupRaw = string.IsNullOrWhiteSpace(voiceOverride)
                    ? ConfiguredVoiceOf(state.Settings)
                    : voiceOverride.Trim();
                if (VoiceId.TryParse(startupRaw, out var parsedStartup)
                    && string.Equals(parsedStartup.Bare, bareVoice, StringComparison.OrdinalIgnoreCase)
                    && parsedStartup.Speaker is > 0 and var spk)
                {
                    speakerId = cfg.NumSpeakers > 1 ? Math.Clamp(spk, 0, cfg.NumSpeakers - 1) : 0;
                }
                return
                [
                    new PreloadWarmupStep(
                        word,
                        new PiperOptions(
                            bareVoice,
                            LengthScale: cfg.LengthScale,
                            NoiseScale: cfg.NoiseScale,
                            NoiseW: cfg.NoiseW,
                            SpeakerId: speakerId,
                            SilenceSeconds: 0f),
                        GpuOnly: true),
                ];
            });

        var kokoro = new EngineRuntimeAdapter(
            Engine: VoiceEngine.Kokoro,
            Descriptor: EngineCapabilities.Kokoro,
            UnqualifiedPriority: 20,
            BenchmarkPriority: 20,
            IsFallbackOwner: false,
            IsVoiceInstalled: bare => KokoroVoices.VoicePath(bare) is not null || _kokoroStore.VoicePath(bare) is not null,
            InstalledVoices: () => _kokoroStore.Voices,
            ResolvePrecision: p => KokoroVoices.ResolvePrecision(p),
            SupportsLanguage: _ => false,
            HasAssetsForPrecision: (bare, rawVoice) =>
                !string.IsNullOrWhiteSpace(bare)
                && (KokoroVoices.VoicePath(bare) is not null || _kokoroStore.VoicePath(bare) is not null)
                && (KokoroVoices.ResolveModel(PrecisionFor(rawVoice)) is not null || _kokoroStore.HasModel),
            LanguageForVoice: (bare, _) => KokoroLanguageForVoice(bare),
            SampleRateHint: _ => EngineCapabilities.Kokoro.DefaultSampleRate,
            PlanUtterance: (voiceId, _, scopedSettings, _, scopedDsp, _) =>
            {
                var desc = EngineCapabilities.Kokoro;
                var (kokoroSpeed, kokoroStretch) = desc.ComputeRate(scopedSettings.EngineSpeed, (float)scopedDsp, scopedSettings.RateClampCeiling);
                string kokoroLang = KokoroLanguageForVoice(voiceId);
                var options = new KokoroOptions(
                    voiceId,
                    Language: kokoroLang,
                    Speed: kokoroSpeed,
                    SilenceSeconds: scopedSettings.SynthesisSilenceSec);
                return new UtterancePlan(options, kokoroStretch, desc.Key, null);
            },
            ResolveBenchmarkSampleLang: (_, bare, _, _, _) => KokoroLanguageForVoice(bare ?? ""),
            ResolveRepresentativeVoice: (_, _) =>
                _kokoroStore.Voices.Count > 0 ? VoiceId.For(VoiceEngine.Kokoro, _kokoroStore.Voices[0]).ToString() : null,
            BuildWarmupSteps: (_, bareVoice, _, _) =>
            {
                if (string.IsNullOrWhiteSpace(bareVoice)) return [];
                string lang = KokoroLanguageForVoice(bareVoice);
                return
                [
                    new PreloadWarmupStep(
                        VoiceSampleText.WarmupWordForLanguage(lang),
                        new KokoroOptions(bareVoice, lang, Speed: 1.0f, SilenceSeconds: 0f),
                        GpuOnly: true),
                ];
            });

        var phonon = new EngineRuntimeAdapter(
            Engine: VoiceEngine.Phonon,
            Descriptor: EngineCapabilities.Phonon,
            UnqualifiedPriority: 30,
            BenchmarkPriority: 30,
            IsFallbackOwner: false,
            IsVoiceInstalled: bare => PhononVoices.HasVoice(bare) || _phononStore.HasVoice(bare),
            InstalledVoices: () => _phononStore.Voices,
            ResolvePrecision: p => PhononVoices.ResolveEffectivePrecision(p) ?? EngineCapabilities.Phonon.ResolvePrecision(p),
            SupportsLanguage: _ => false,
            HasAssetsForPrecision: (bare, rawVoice) =>
                !string.IsNullOrWhiteSpace(bare)
                && (PhononVoices.HasVoice(bare) || _phononStore.HasVoice(bare))
                && (PhononVoices.ResolveModelPaths(PrecisionFor(rawVoice)) is not null || _phononStore.HasModel),
            LanguageForVoice: (_, _) => "en",
            SampleRateHint: _ => EngineCapabilities.Phonon.DefaultSampleRate,
            PlanUtterance: (voiceId, _, scopedSettings, _, scopedDsp, _) =>
            {
                var desc = EngineCapabilities.Phonon;
                var (_, phononStretch) = desc.ComputeRate(scopedSettings.EngineSpeed, (float)scopedDsp, scopedSettings.RateClampCeiling);
                var options = new PhononOptions(
                    voiceId,
                    SilenceSeconds: scopedSettings.SynthesisSilenceSec);
                return new UtterancePlan(options, phononStretch, desc.Key, null);
            },
            ResolveBenchmarkSampleLang: (_, _, _, _, _) => "en",
            ResolveRepresentativeVoice: (_, _) =>
                _phononStore.Voices.Count > 0 ? VoiceId.For(VoiceEngine.Phonon, _phononStore.Voices[0]).ToString() : null,
            BuildWarmupSteps: (_, _, _, _) => []);

        var blueTts = new EngineRuntimeAdapter(
            Engine: VoiceEngine.BlueTts,
            Descriptor: EngineCapabilities.BlueTts,
            UnqualifiedPriority: 40,
            BenchmarkPriority: 10,
            IsFallbackOwner: false,
            IsVoiceInstalled: bare => BlueTtsVoices.HasVoice(bare) || _blueTtsStore.HasVoice(bare),
            InstalledVoices: () => _blueTtsStore.Voices,
            ResolvePrecision: p => BlueTtsVoices.ResolveEffectivePrecision(p) ?? EngineCapabilities.BlueTts.ResolvePrecision(p),
            SupportsLanguage: _ => true,
            HasAssetsForPrecision: (bare, rawVoice) =>
                !string.IsNullOrWhiteSpace(bare)
                && (BlueTtsVoices.HasVoice(bare) || _blueTtsStore.HasVoice(bare))
                && (BlueTtsVoices.ResolveEffectivePrecision(PrecisionFor(rawVoice)) is not null || _blueTtsStore.HasModel),
            LanguageForVoice: (_, scopedSettings) =>
                string.IsNullOrWhiteSpace(scopedSettings.Language) ? "he" : scopedSettings.Language.Trim(),
            SampleRateHint: _ => EngineCapabilities.BlueTts.DefaultSampleRate,
            PlanUtterance: (voiceId, language, scopedSettings, _, scopedDsp, _) =>
            {
                var desc = EngineCapabilities.BlueTts;
                var (blueSpeed, blueStretch) = desc.ComputeRate(scopedSettings.EngineSpeed, (float)scopedDsp, scopedSettings.RateClampCeiling);
                string blueLang = !string.IsNullOrWhiteSpace(language)
                    ? language.Trim()
                    : (string.IsNullOrWhiteSpace(scopedSettings.Language) ? "he" : scopedSettings.Language.Trim());
                var options = new BlueTtsOptions(
                    voiceId,
                    Language: blueLang,
                    TotalStep: Math.Clamp(scopedSettings.TotalStep, 1, 64),
                    Speed: blueSpeed,
                    CfgScale: Math.Clamp(scopedSettings.CfgScale, (float)KnobRanges.CfgScaleMin, (float)KnobRanges.CfgScaleMax),
                    AllowInlineCodeSwitch: string.Equals(BlueTtsAssets.NormalizeModelLanguage(blueLang), "he", StringComparison.OrdinalIgnoreCase),
                    SilenceSeconds: scopedSettings.SynthesisSilenceSec);
                return new UtterancePlan(options, blueStretch, desc.Key, null);
            },
            ResolveBenchmarkSampleLang: (_, _, planOpt, effLang, _) =>
                planOpt is BlueTtsOptions bOpt ? bOpt.Language : effLang,
            ResolveRepresentativeVoice: (_, _) =>
                _blueTtsStore.Voices.Count > 0 ? VoiceId.For(VoiceEngine.BlueTts, _blueTtsStore.Voices[0]).ToString() : null,
            BuildWarmupSteps: (state, bareVoice, _, languageOverride) =>
            {
                if (string.IsNullOrWhiteSpace(bareVoice)) return [];
                string qualified = VoiceId.For(VoiceEngine.BlueTts, bareVoice).ToString();
                var scoped = SettingsFor(state, qualified);
                string rawLang = !string.IsNullOrWhiteSpace(languageOverride)
                    ? languageOverride.Trim()
                    : LanguageForVoice(state, qualified, scoped);
                string activeLang = BlueTtsAssets.NormalizeModelLanguage(rawLang);
                float cfgScale = Math.Clamp(
                    scoped.CfgScale, (float)KnobRanges.CfgScaleMin, (float)KnobRanges.CfgScaleMax);

                bool hasHebrewPack = BlueTtsVoices.HasHebrewPack;
                bool warmHebrew = hasHebrewPack && IsHebrewConfiguredForBlueTts(state, qualified, activeLang);
                string? nonHebrewLang = activeLang != "he"
                    ? activeLang
                    : (IsNonHebrewConfiguredForBlueTts(state, qualified) ? "en" : null);

                PreloadWarmupStep StepFor(string lang) => new(
                    VoiceSampleText.WarmupWordForLanguage(lang),
                    new BlueTtsOptions(
                        bareVoice,
                        Language: lang,
                        TotalStep: 1,
                        Speed: 1.0f,
                        CfgScale: cfgScale,
                        AllowInlineCodeSwitch: false,
                        SilenceSeconds: 0f),
                    GpuOnly: false);

                var steps = new List<PreloadWarmupStep>(2);
                if (activeLang == "he")
                {
                    if (warmHebrew) steps.Add(StepFor("he"));
                    if (nonHebrewLang is not null) steps.Add(StepFor(nonHebrewLang));
                    if (steps.Count == 0) steps.Add(StepFor("en"));
                }
                else
                {
                    steps.Add(StepFor(nonHebrewLang ?? "en"));
                    if (warmHebrew) steps.Add(StepFor("he"));
                }
                return steps;
            });

        var supertonic = new EngineRuntimeAdapter(
            Engine: VoiceEngine.Supertonic,
            Descriptor: EngineCapabilities.Supertonic,
            UnqualifiedPriority: 100,
            BenchmarkPriority: 50,
            IsFallbackOwner: true,
            IsVoiceInstalled: bare =>
            {
                string stylesDir = Path.Combine(ModelsRoot, EngineCapabilities.Supertonic.StoreFolderName);
                if (!Directory.Exists(stylesDir)) return false;
                string? stylePath = StorePath.Under(stylesDir, bare + ".json");
                return stylePath is not null && File.Exists(stylePath);
            },
            InstalledVoices: () => _supertonicStore.Voices,
            ResolvePrecision: p => EngineCapabilities.Supertonic.ResolvePrecision(p),
            SupportsLanguage: _ => true,
            HasAssetsForPrecision: (bare, _) =>
                Directory.Exists(Path.Combine(ModelsRoot, EngineCapabilities.Supertonic.OnnxFolderName)),
            LanguageForVoice: (_, scopedSettings) => SupertonicLanguages.Normalize(scopedSettings.Language),
            SampleRateHint: _ => EngineCapabilities.Supertonic.DefaultSampleRate,
            PlanUtterance: (voiceId, language, scopedSettings, _, scopedDsp, _) =>
            {
                var (synthSpeed, stretch) = SpeechRate.Compute(
                    scopedSettings.EngineSpeed,
                    (float)scopedDsp,
                    scopedSettings.RateClampCeiling);

                return new UtterancePlan(
                    new SupertonicOptions(
                        voiceId,
                        SupertonicLanguages.Normalize(language ?? scopedSettings.Language),
                        scopedSettings.TotalStep,
                        synthSpeed,
                        scopedSettings.SynthesisSilenceSec),
                    stretch,
                    EngineCapabilities.Supertonic.Key,
                    null);
            },
            ResolveBenchmarkSampleLang: (_, _, planOpt, effLang, _) =>
                planOpt is SupertonicOptions sOpt ? sOpt.Language : effLang,
            ResolveRepresentativeVoice: (_, voiceOverride) => BenchmarkVoiceFor(voiceOverride),
            BuildWarmupSteps: (state, bareVoice, voiceOverride, languageOverride) =>
            {
                string? bare = ResolveInstalledSupertonicWarmupVoice(state, voiceOverride, bareVoice);
                if (bare is null) return [];
                var scoped = SettingsFor(state, VoiceId.For(VoiceEngine.Supertonic, bare).ToString());
                string lang = SupertonicLanguages.Normalize(
                    !string.IsNullOrWhiteSpace(languageOverride) ? languageOverride : scoped.Language);
                return
                [
                    new PreloadWarmupStep(
                        VoiceSampleText.WarmupWordForLanguage(lang),
                        new SupertonicOptions(bare, lang, TotalStep: 1, Speed: 1.0f, SilenceSeconds: 0f),
                        GpuOnly: true),
                ];
            });

        return new Dictionary<VoiceEngine, EngineRuntimeAdapter>
        {
            [VoiceEngine.Piper] = piper,
            [VoiceEngine.Kokoro] = kokoro,
            [VoiceEngine.Phonon] = phonon,
            [VoiceEngine.BlueTts] = blueTts,
            [VoiceEngine.Supertonic] = supertonic,
        };
    }

    private EngineRuntimeAdapter? GetAdapterOrNull(VoiceEngine engine)
    {
        if (_adapters.TryGetValue(engine, out var builtIn))
            return builtIn;

        var desc = EngineCapabilities.ForOrNull(engine);
        return desc is null ? null : _dynamicAdapters.GetOrAdd(desc, CreateDescriptorAdapter);
    }

    private EngineRuntimeAdapter GetAdapter(VoiceEngine engine) =>
        GetAdapterOrNull(engine)
        ?? throw new ArgumentOutOfRangeException(nameof(engine), engine, $"Unsupported engine '{engine}'.");

    private IReadOnlyList<EngineRuntimeAdapter> GetAdaptersByUnqualifiedPriority()
    {
        var all = EngineCapabilities.All;
        if (all.Count == _adapters.Count)
            return _adaptersByUnqualifiedPriority;

        var list = new List<EngineRuntimeAdapter>(all.Count);
        foreach (var desc in all)
        {
            if (GetAdapterOrNull(desc.Engine) is { } adapter)
                list.Add(adapter);
        }
        list.Sort((a, b) => a.UnqualifiedPriority.CompareTo(b.UnqualifiedPriority));
        return list;
    }

    private IReadOnlyList<EngineRuntimeAdapter> GetAdaptersByBenchmarkPriority()
    {
        var all = EngineCapabilities.All;
        if (all.Count == _adapters.Count)
            return _adaptersByBenchmarkPriority;

        var list = new List<EngineRuntimeAdapter>(all.Count);
        foreach (var desc in all)
        {
            if (GetAdapterOrNull(desc.Engine) is { } adapter)
                list.Add(adapter);
        }
        list.Sort((a, b) => a.BenchmarkPriority.CompareTo(b.BenchmarkPriority));
        return list;
    }

    private EngineRuntimeAdapter CreateDescriptorAdapter(EngineDescriptor desc)
    {
        var store = new StampCachedVoiceStore(ModelsRoot, desc);
        string defaultLang = desc.SupportedLanguages.FirstOrDefault() ?? "en";

        return new EngineRuntimeAdapter(
            Engine: desc.Engine,
            Descriptor: desc,
            UnqualifiedPriority: 35,
            BenchmarkPriority: 25,
            IsFallbackOwner: false,
            IsVoiceInstalled: bare => store.HasVoice(bare),
            InstalledVoices: () => store.Voices,
            ResolvePrecision: p => desc.ResolvePrecision(p),
            SupportsLanguage: lang => desc.SupportedLanguages.Any(l => PronunciationRule.MatchesLanguage(lang, l)),
            HasAssetsForPrecision: (bare, _) => !string.IsNullOrWhiteSpace(bare) && store.HasVoice(bare),
            LanguageForVoice: (_, scopedSettings) =>
                !string.IsNullOrWhiteSpace(scopedSettings.Language) && desc.SupportsPerUtteranceLanguage
                    ? scopedSettings.Language.Trim()
                    : defaultLang,
            SampleRateHint: _ => desc.DefaultSampleRate,
            PlanUtterance: (voiceId, language, scopedSettings, _, scopedDsp, _) =>
            {
                var (synthSpeed, stretch) = desc.ComputeRate(
                    scopedSettings.EngineSpeed,
                    (float)scopedDsp,
                    scopedSettings.RateClampCeiling);
                string effLang = !string.IsNullOrWhiteSpace(language)
                    ? language.Trim()
                    : (!string.IsNullOrWhiteSpace(scopedSettings.Language) && desc.SupportsPerUtteranceLanguage
                        ? scopedSettings.Language.Trim()
                        : defaultLang);
                string qualifiedVoice = VoiceId.For(desc.Engine, voiceId).ToString();

                SynthesisOptions options = desc.SupportsDiffusionSteps || desc.SupportsCfgScale
                    ? new BlueTtsOptions(
                        qualifiedVoice,
                        Language: effLang,
                        TotalStep: Math.Clamp(scopedSettings.TotalStep, 1, 64),
                        Speed: synthSpeed,
                        CfgScale: Math.Clamp(scopedSettings.CfgScale, (float)KnobRanges.CfgScaleMin, (float)KnobRanges.CfgScaleMax),
                        SilenceSeconds: scopedSettings.SynthesisSilenceSec)
                    : desc.SpeedMode == EngineSpeedMode.DspOnly
                        ? new PhononOptions(qualifiedVoice, SilenceSeconds: scopedSettings.SynthesisSilenceSec)
                        : new KokoroOptions(qualifiedVoice, Language: effLang, Speed: synthSpeed, SilenceSeconds: scopedSettings.SynthesisSilenceSec);

                return new UtterancePlan(options, stretch, desc.Key, null);
            },
            ResolveBenchmarkSampleLang: (_, _, _, effLang, _) => effLang,
            ResolveRepresentativeVoice: (_, _) =>
                store.Voices.Count > 0 ? VoiceId.For(desc.Engine, store.Voices[0]).ToString() : null,
            BuildWarmupSteps: (_, _, _, _) => []);
    }

    public string DataDir { get; }
    public string ModelsRoot { get; }

    /// <summary>
    /// The Piper voices installed beside the Supertonic models. Held here
    /// because this is what turns a voice id into an engine, and the per-utterance
    /// options are built here.
    /// </summary>
    public PiperVoiceStore PiperVoices { get; }

    /// <summary>O(1) mtime-cached Kokoro 82M model and voice store under <c>models/kokoro/</c>.</summary>
    public KokoroVoiceStore KokoroVoices { get; }

    /// <summary>O(1) mtime-cached Phonon 31M model and voice store under <c>models/phonon/</c>.</summary>
    public PhononVoiceStore PhononVoices { get; }

    /// <summary>O(1) stamp-cached BlueTTS V3 model, voice, Hebrew pack, and cloner store under <c>models/bluetts/</c>.</summary>
    public BlueTtsVoiceStore BlueTtsVoices { get; }
    public string SettingsPath => LinuxDataPaths.SettingsFile(DataDir);
    public string PronunciationsPath => LinuxDataPaths.PronunciationsFile(DataDir);

    public LinuxSettings Settings => _state.Settings;
    public PronunciationsConfig Pronunciations => _state.Pronunciations;
    public IReadOnlyList<Regex?> Compiled => _state.Compiled;

    /// <summary>
    /// Built from the two files, ready to hand to
    /// <see cref="SpeechSession.Options"/>. Rebuilt only when something
    /// changed, so the regexes are compiled once per edit rather than once per
    /// utterance — a regex compile inside the press-to-speech budget is exactly
    /// what Phase 4b was told not to do.
    /// </summary>
    public SpeechSessionOptions SessionOptions => _state.SessionOptions;

    /// <summary>True when the data directory exists and can be written to.</summary>
    public bool Writable => _state.Writable;

    /// <summary>Non-fatal problems from the last load, for <c>config</c> to report.</summary>
    public IReadOnlyList<string> Notes => _state.Notes;

    /// <summary>
    /// Re-read if the files have changed, or unconditionally when
    /// <paramref name="force"/> is set.
    /// </summary>
    /// <returns>True if anything was actually re-read.</returns>
    public bool Reload(bool force = false)
    {
        long s = MtimeTicks(SettingsPath);
        long p = MtimeTicks(PronunciationsPath);

        lock (_gate)
        {
            if (!force && _everLoaded && s == _settingsMtime && p == _pronMtime)
                return false;

            var notes = new List<string>();

            bool writable = LinuxDataPaths.TryEnsureWritable(DataDir);
            if (!writable)
                notes.Add($"{DataDir} is not writable — settings load but cannot be saved.");

            var settings = LoadSettings(SettingsPath, notes, out var rawSettings);
            var pronunciations = LoadPronunciations(PronunciationsPath, notes);

            var compiled = new Regex?[pronunciations.Rules.Count];
            for (int i = 0; i < pronunciations.Rules.Count; i++)
            {
                compiled[i] = PronunciationsConfig.Compile(pronunciations.Rules[i]);
                if (compiled[i] is null && pronunciations.Rules[i].Enabled)
                    notes.Add($"pronunciation rule {i + 1} (\"{pronunciations.Rules[i].Match}\") did not compile and is skipped.");
            }

            // Chunk sizes are clamped by SentenceChunker at the point of use —
            // the two sliders' ranges overlap, so min > max has always been
            // selectable, and the settings-file import path range-checks
            // nothing at all.
            // The model takes what it can and the stretch absorbs the rest, so
            // both halves come from one computation and must not drift apart.
            var (synthSpeed, stretch) = SpeechRate.Compute(
                settings.EngineSpeed, settings.DspRate, settings.RateClampCeiling);

            // The SAME number both engines are asked for, and the reason one
            // settings.json speaks at one speed whichever voice is selected.
            // Supertonic splits it between the model and the stretch because it
            // degrades past ~1.3; Piper gives the whole of it to length_scale
            // until the model saturates. See PiperRateCalibration.
            float engine = settings.EngineSpeed > 0 ? settings.EngineSpeed : SpeechRate.DefaultEngineSpeed;
            float dsp = settings.DspRate > 0 ? settings.DspRate : 1.0f;
            double requestedRate = engine * dsp;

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
                Settings: settings,
                RawSettings: rawSettings,
                Scoped: new ConcurrentDictionary<string, LinuxSettings>(StringComparer.Ordinal),
                Pronunciations: pronunciations,
                Compiled: compiled,
                SessionOptions: sessionOptions,
                SynthSpeed: synthSpeed,
                SupertonicStretch: stretch,
                RequestedRate: requestedRate,
                Writable: writable,
                Notes: notes);
            _settingsMtime = s;
            _pronMtime = p;
            _everLoaded = true;
            return true;
        }
    }

    /// <summary>
    /// Everything one utterance needs that depends on which engine speaks it.
    /// </summary>
    /// <param name="Synthesis">For the backend.</param>
    /// <param name="StretchFactor">
    /// For the DSP stage, at the engine's own sample rate. On the Supertonic path
    /// this is the half of the rate the model cannot supply; on the Piper path it
    /// is 1.0 until the model saturates just under 2x, and the remainder past it.
    /// </param>
    /// <param name="Engine">"supertonic" or "piper", for the log and for status.</param>
    /// <param name="Note">
    /// Something the user should know about this utterance, or null. Today: the
    /// voice has not been calibrated yet, so its rate is approximate.
    /// </param>
    public readonly record struct UtterancePlan(
        SynthesisOptions Synthesis, double StretchFactor, string Engine, string? Note);

    /// <summary>
    /// Build one utterance's plan. A value from the request wins over the file,
    /// which wins over the built-in default — an explicit ask is always more
    /// specific than a stored preference.
    ///
    /// <para><b>The voice chooses the engine.</b> There is no Engine setting:
    /// a voice belongs to exactly one engine, so a setting that could disagree
    /// with the voice is a setting that eventually will.</para>
    /// </summary>
    /// <summary>Resolve which <see cref="VoiceEngine"/> owns <paramref name="voice"/>.</summary>
    public VoiceEngine ResolveEngine(string? voice) => ResolveEngine(_state, voice);

    private VoiceEngine ResolveEngine(ConfigState state, string? voice)
    {
        string configured = ConfiguredVoiceOf(state.Settings);
        var id = VoiceId.Parse(string.IsNullOrWhiteSpace(voice) ? configured : voice);
        if (id.Engine != VoiceEngine.Unspecified)
            return id.Engine;
        return ResolveUnqualifiedEngine(id.Bare) ?? VoiceEngine.Supertonic;
    }

    private VoiceEngine? ResolveUnqualifiedEngine(string bareVoice)
    {
        if (string.IsNullOrWhiteSpace(bareVoice)) return null;
        var ordered = GetAdaptersByUnqualifiedPriority();
        foreach (var adapter in ordered)
        {
            if (!adapter.IsFallbackOwner && adapter.IsVoiceInstalled(bareVoice))
                return adapter.Engine;
        }
        foreach (var adapter in ordered)
        {
            if (adapter.IsFallbackOwner && adapter.IsVoiceInstalled(bareVoice))
                return adapter.Engine;
        }
        return null;
    }

    /// <summary>Effective concrete precision (<c>fp32</c> or <c>int8</c>) for <paramref name="voice"/>.</summary>
    public string PrecisionFor(string? voice)
    {
        var state = _state;
        var engine = ResolveEngine(state, voice);
        var scoped = SettingsFor(state, voice);
        var desc = EngineCapabilities.For(engine);
        return desc.ResolvePrecision(scoped.Precision);
    }

    /// <summary>True when any engine has usable model weights (and voices) installed under <see cref="ModelsRoot"/>.</summary>
    public bool HasAnyInstalledEngine() =>
        EngineInstallState.HasAnyInstalledEngine(ModelsRoot);

    private bool HasLegacySyntheticBlueTtsOnnx()
    {
        try
        {
            string dir = BlueTtsAssets.DirectoryFor(ModelsRoot);
            if (!Directory.Exists(dir)) return false;
            bool hasReal = BlueTtsAssets.IsCoreInstalled(ModelsRoot, BlueTtsAssets.PrecisionInt8)
                           || BlueTtsAssets.IsCoreInstalled(ModelsRoot, BlueTtsAssets.PrecisionFp32);
            if (hasReal) return false;
            return Directory.EnumerateFiles(dir, "*.onnx", SearchOption.TopDirectoryOnly).Any();
        }
        catch { return false; }
    }

    public int TotalStepFor(string? voice) => SettingsFor(voice).TotalStep;

    public LinuxSettings SettingsFor(string? voice) => SettingsFor(_state, voice);

    private LinuxSettings SettingsFor(ConfigState state, string? voice)
    {
        if (state.RawSettings is null) return state.Settings;

        string configured = ConfiguredVoiceOf(state.Settings);
        string effective = string.IsNullOrWhiteSpace(voice) ? configured : voice.Trim();
        var id = VoiceId.Parse(effective);
        var resolvedEngine = ResolveEngine(state, voice);
        string engine = EngineCapabilities.For(resolvedEngine).Key;
        string key = SettingsScope.KeyFor(new VoiceId(resolvedEngine, id.Bare));

        if (!SettingsScope.Has(state.RawSettings, SettingsScopeKind.Engine, engine, key)
            && !SettingsScope.Has(state.RawSettings, SettingsScopeKind.Voice, engine, key))
        {
            return state.Settings;
        }

        string cacheKey = engine + "|" + key;
        return state.Scoped.GetOrAdd(cacheKey, _ =>
        {
            var merged = ScopedSettingsResolver.ResolveFor(
                state.RawSettings,
                effective,
                bare => ResolveUnqualifiedEngine(bare) ?? VoiceEngine.Supertonic);
            try
            {
                return merged.Deserialize(HostConfigJsonContext.Default.LinuxSettings) ?? state.Settings;
            }
            catch (JsonException)
            {
                return state.Settings;
            }
        });
    }

    /// <summary>
    /// Ceiling on <c>InterChunkSilenceMs</c>. The Windows control stops at 500;
    /// ten seconds is far past any pause anyone means, and a typo of 50000 is
    /// otherwise a 50-second silence between every pair of sentences — which
    /// reads as the daemon hanging. The session computes the gap in long so a
    /// larger value is no longer an overflow, but it is still never a request.
    /// </summary>
    public const int MaxInterChunkSilenceMs = 10_000;

    private static int ClampSilence(int ms) => Math.Clamp(ms, 0, MaxInterChunkSilenceMs);

    /// <summary>
    /// The session options for one voice — chunking, volume and gaps — resolved
    /// through the same scope rules, with that voice's own stretch factor.
    /// </summary>
    public SpeechSessionOptions SessionOptionsFor(string? voice)
    {
        var state = _state;
        var s = SettingsFor(state, voice);
        var engine = ResolveEngine(state, voice);
        string activeLang = LanguageForVoice(state, voice, s);
        if (ReferenceEquals(s, state.Settings)
            && engine == VoiceEngine.Supertonic
            && string.Equals(activeLang, state.SessionOptions.Language, StringComparison.Ordinal))
            return state.SessionOptions;

        var desc = EngineCapabilities.For(engine);
        var (_, stretch) = desc.ComputeRate(
            s.EngineSpeed, s.DspRate, s.RateClampCeiling);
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

    /// <summary>
    /// One script run resolved against <c>AutoDetectLanguage</c>, <c>LanguageVoices</c>
    /// and <c>ScriptLanguages</c> (review item 97).
    /// </summary>
    public sealed record ResolvedScriptRun(
        int Start,
        int Length,
        string Script,
        string Language,
        string Voice,
        UtterancePlan Plan,
        LinuxSettings ScopedSettings,
        int KnownSampleRate);

    /// <summary>
    /// Split <paramref name="text"/> into script runs when <c>AutoDetectLanguage</c>
    /// is enabled and <paramref name="explicitLanguage"/> is null, resolving each
    /// run's target voice and language and falling back cleanly with a notice when
    /// a mapped voice is missing or uninstalled.
    /// </summary>
    public IReadOnlyList<ResolvedScriptRun> ResolveScriptRuns(
        string text,
        string? explicitVoice,
        string? explicitLanguage,
        double rateScale,
        out string? fallbackNotice)
    {
        var state = _state;
        fallbackNotice = null;
        string baseVoice = string.IsNullOrWhiteSpace(explicitVoice)
            ? ConfiguredVoiceOf(state.Settings)
            : explicitVoice.Trim();
        var baseScoped = SettingsFor(state, baseVoice);
        string baseLang = !string.IsNullOrWhiteSpace(explicitLanguage)
            ? explicitLanguage.Trim()
            : LanguageForVoice(state, baseVoice, baseScoped);

        if (!state.Settings.AutoDetectLanguage || !string.IsNullOrWhiteSpace(explicitLanguage) || string.IsNullOrEmpty(text))
        {
            var singlePlan = Utterance(state, explicitVoice, explicitLanguage, rateScale);
            return
            [
                new ResolvedScriptRun(
                    Start: 0,
                    Length: text.Length,
                    Script: ScriptDetector.Common,
                    Language: baseLang,
                    Voice: baseVoice,
                    Plan: singlePlan,
                    ScopedSettings: baseScoped,
                    KnownSampleRate: SampleRateHint(baseVoice)),
            ];
        }

        var scriptRuns = ScriptDetector.Split(text);
        var resolved = new List<ResolvedScriptRun>(scriptRuns.Count);
        var notices = new List<string>();
        var seenNoticeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sr in scriptRuns)
        {
            string slice = text.Substring(sr.Start, sr.Length);
            string detectedLang = ScriptDetector.ResolveLanguage(
                sr.Script, baseLang, state.Settings.ScriptLanguages, slice);

            string chosenVoice;
            if (!string.IsNullOrWhiteSpace(explicitVoice))
            {
                chosenVoice = explicitVoice.Trim();
            }
            else
            {
                string? mapped = ScriptDetector.LookupLanguageVoice(
                    state.Settings.LanguageVoices, detectedLang, sr.Script);
                if (!string.IsNullOrWhiteSpace(mapped))
                {
                    if (IsMappedVoiceAvailable(state, baseVoice, mapped))
                    {
                        chosenVoice = mapped.Trim();
                    }
                    else
                    {
                        chosenVoice = ResolveFallbackVoice(state, baseVoice, detectedLang);
                        if (seenNoticeKeys.Add("missing:" + mapped))
                            notices.Add($"mapped voice '{mapped}' for '{detectedLang}' is not installed; using '{chosenVoice}' instead.");
                    }
                }
                else
                {
                    chosenVoice = ChooseUnmappedVoice(state, baseVoice, detectedLang, seenNoticeKeys, notices);
                }
            }

            var scoped = SettingsFor(state, chosenVoice);
            var plan = Utterance(state, chosenVoice, detectedLang, rateScale);
            resolved.Add(new ResolvedScriptRun(
                Start: sr.Start,
                Length: sr.Length,
                Script: sr.Script,
                Language: detectedLang,
                Voice: chosenVoice,
                Plan: plan,
                ScopedSettings: scoped,
                KnownSampleRate: SampleRateHint(chosenVoice)));
        }

        // Coalesce adjacent Hebrew + Latin runs routed to the same inline-code-switching
        // voice (BlueTTS handles mixed Hebrew+English natively in a single pass).
        if (resolved.Count > 1)
        {
            var coalesced = new List<ResolvedScriptRun>(resolved.Count) { resolved[0] };
            for (int i = 1; i < resolved.Count; i++)
            {
                var prev = coalesced[^1];
                var cur = resolved[i];
                var prevEngine = ResolveEngine(state, prev.Voice);
                if (EngineCapabilities.ForOrNull(prevEngine)?.SupportsInlineCodeSwitch == true
                    && string.Equals(prev.Voice, cur.Voice, StringComparison.OrdinalIgnoreCase)
                    && prev.Start + prev.Length == cur.Start
                    && IsInlineCodeSwitchScript(prev.Script)
                    && IsInlineCodeSwitchScript(cur.Script))
                {
                    bool hasHebr = string.Equals(prev.Script, ScriptDetector.Hebr, StringComparison.Ordinal)
                                   || string.Equals(cur.Script, ScriptDetector.Hebr, StringComparison.Ordinal);
                    string mergedLang = string.Equals(prev.Script, ScriptDetector.Hebr, StringComparison.Ordinal)
                        ? prev.Language
                        : string.Equals(cur.Script, ScriptDetector.Hebr, StringComparison.Ordinal)
                            ? cur.Language
                            : prev.Language;
                    var mergedPlan = Utterance(state, prev.Voice, mergedLang, rateScale);
                    if (mergedPlan.Synthesis is BlueTtsOptions bto)
                        mergedPlan = mergedPlan with { Synthesis = bto with { AllowInlineCodeSwitch = true } };
                    coalesced[^1] = prev with
                    {
                        Length = (cur.Start + cur.Length) - prev.Start,
                        Script = hasHebr ? ScriptDetector.Hebr : prev.Script,
                        Language = mergedLang,
                        Plan = mergedPlan,
                    };
                    continue;
                }

                coalesced.Add(cur);
            }
            resolved = coalesced;
        }

        if (notices.Count > 0)
            fallbackNotice = string.Join(" ", notices);

        return resolved;
    }

    private static bool IsInlineCodeSwitchScript(string script) =>
        string.Equals(script, ScriptDetector.Hebr, StringComparison.Ordinal)
        || string.Equals(script, ScriptDetector.Latn, StringComparison.Ordinal)
        || string.Equals(script, ScriptDetector.Common, StringComparison.Ordinal);

    /// <summary>Language code associated with <paramref name="voice"/> for pronunciation filtering and script defaults.</summary>
    public string LanguageForVoice(string? voice)
    {
        var state = _state;
        return LanguageForVoice(state, voice, SettingsFor(state, voice));
    }

    private string LanguageForVoice(ConfigState state, string? voice, LinuxSettings scoped)
    {
        string effective = string.IsNullOrWhiteSpace(voice) ? ConfiguredVoiceOf(state.Settings) : voice.Trim();
        var parsed = VoiceId.Parse(effective);
        var engine = ResolveEngine(state, effective);
        return GetAdapterOrNull(engine) is { } adapter
            ? adapter.LanguageForVoice(parsed.Bare, scoped)
            : SupertonicLanguages.Normalize(scoped.Language);
    }

    internal static bool IsLocalePrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return false;
        int sep = prefix.IndexOf('_');
        if (sep < 0)
            return prefix.Length is 2 or 3 && prefix.All(char.IsAsciiLetter);

        string lang = prefix[..sep];
        string region = prefix[(sep + 1)..];
        return lang.Length is 2 or 3 && lang.All(char.IsAsciiLetter)
               && region.Length is >= 2 and <= 4 && region.All(char.IsAsciiLetterOrDigit);
    }

    internal static string KokoroLanguageForVoice(string bareVoice)
    {
        if (string.IsNullOrWhiteSpace(bareVoice)) return "en-US";
        return char.ToLowerInvariant(bareVoice[0]) switch
        {
            'a' => "en-US",
            'b' => "en-GB",
            'e' => "es",
            'f' => "fr",
            'h' => "hi",
            'i' => "it",
            'j' => "ja",
            'p' => "pt",
            'z' => "zh",
            _ => "en-US",
        };
    }

    /// <summary>Known native sample rate in Hz for <paramref name="voice"/> without loading weights.</summary>
    public int SampleRateHint(string voice)
    {
        var parsed = VoiceId.Parse(voice);
        var engine = ResolveEngine(voice);
        return GetAdapterOrNull(engine) is { } adapter
            ? adapter.SampleRateHint(parsed.Bare)
            : (EngineCapabilities.ForOrNull(engine)?.DefaultSampleRate ?? EngineCapabilities.Supertonic.DefaultSampleRate);
    }

    private static readonly HashSet<string> StandardSupertonicStyles = new(StringComparer.OrdinalIgnoreCase)
    {
        "M1", "M2", "M3", "M4", "M5", "F1", "F2", "F3", "F4", "F5",
    };

    private static readonly string[] BlueTtsLanguages = ["he", "en", "es", "it", "de", "ru", "yi"];

    /// <summary>True when <paramref name="voice"/> has its required model/voice files on disk.</summary>
    public bool IsVoiceInstalled(string voice)
    {
        if (!VoiceId.TryParse(voice, out var parsed) || !StorePath.IsSafeVoiceId(parsed.Bare))
            return false;

        if (parsed.Engine != VoiceEngine.Unspecified)
        {
            return GetAdapterOrNull(parsed.Engine) is { } adapter
                   && adapter.IsVoiceInstalled(parsed.Bare);
        }

        return ResolveUnqualifiedEngine(parsed.Bare) is not null;
    }

    /// <summary>
    /// Like <see cref="IsVoiceInstalled"/>, plus synthetic test-environment tolerance
    /// for explicitly mapped Supertonic styles (<c>M1..F5</c>) ONLY when the active
    /// base voice is itself Supertonic and no <c>voice_styles/</c> directory exists.
    /// Non-Supertonic installs never treat absent Supertonic models as installed.
    /// </summary>
    private bool IsMappedVoiceAvailable(ConfigState state, string baseVoice, string mapped)
    {
        if (IsVoiceInstalled(mapped)) return true;
        if (!VoiceId.TryParse(mapped, out var parsed) || !StorePath.IsSafeVoiceId(parsed.Bare))
            return false;

        if (parsed.Engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified
            && ResolveEngine(state, baseVoice) == VoiceEngine.Supertonic
            && !Directory.Exists(Path.Combine(ModelsRoot, "voice_styles")))
        {
            return StandardSupertonicStyles.Contains(parsed.Bare);
        }

        return false;
    }

    private string? FindInstalledVoiceForLanguage(string langCode)
    {
        foreach (var adapter in GetAdaptersByUnqualifiedPriority())
        {
            if (adapter.IsFallbackOwner) continue;
            var voices = adapter.InstalledVoices();
            if (voices.Count == 0) continue;

            foreach (string bare in voices)
            {
                if (VoiceMatchesLanguage(adapter.Engine, bare, langCode))
                    return VoiceId.For(adapter.Engine, bare).ToString();
            }
        }

        return null;
    }

    private bool VoiceMatchesLanguage(VoiceEngine engine, string bare, string langCode)
    {
        if (engine == VoiceEngine.BlueTts)
        {
            if (!BlueTtsSpeaksLanguage(langCode)) return false;
            bool needsHebrew = PronunciationRule.MatchesLanguage(langCode, "he")
                               || PronunciationRule.MatchesLanguage(langCode, "yi");
            return !needsHebrew || BlueTtsVoices.HasHebrewPack || HasLegacySyntheticBlueTtsOnnx();
        }

        if (engine == VoiceEngine.Piper)
        {
            int dash = bare.IndexOf('-');
            string prefix = dash > 0 ? bare[..dash] : "";
            var cfg = PiperVoices.Config(bare);
            string? espeak = cfg?.EspeakVoice;
            string? langTag = cfg?.LanguageCode;
            return (prefix.Length > 0 && PronunciationRule.MatchesLanguage(langCode, prefix))
                   || (!string.IsNullOrWhiteSpace(langTag) && PronunciationRule.MatchesLanguage(langCode, langTag))
                   || (!string.IsNullOrWhiteSpace(espeak) && PronunciationRule.MatchesLanguage(langCode, espeak))
                   || (cfg?.IsPhonikud == true && PronunciationRule.MatchesLanguage(langCode, "he"));
        }

        var adapter = GetAdapter(engine);
        if (adapter.SupportsLanguage(langCode))
            return true;
        string voiceLang = adapter.LanguageForVoice(bare, _state.Settings);
        return PronunciationRule.MatchesLanguage(langCode, voiceLang);
    }

    private static bool BlueTtsSpeaksLanguage(string langCode)
    {
        foreach (string lang in BlueTtsLanguages)
            if (PronunciationRule.MatchesLanguage(langCode, lang))
                return true;
        return false;
    }

    private string ResolveFallbackVoice(ConfigState state, string baseVoice, string detectedLang)
    {
        if (FindInstalledVoiceForLanguage(detectedLang) is { } matchingVoice)
            return matchingVoice;
        if (IsVoiceInstalled(baseVoice))
            return baseVoice;

        string defaultStyle = string.IsNullOrWhiteSpace(state.Settings.DefaultVoice) ? "M1" : state.Settings.DefaultVoice.Trim();
        string supertonicCandidate = VoiceId.ForSupertonic(VoiceId.Parse(defaultStyle).Bare).ToString();
        if (IsVoiceInstalled(supertonicCandidate))
            return supertonicCandidate;

        return baseVoice;
    }

    private string ChooseUnmappedVoice(
        ConfigState state,
        string baseVoice,
        string detectedLang,
        HashSet<string> seenNoticeKeys,
        List<string> notices)
    {
        var baseEngine = ResolveEngine(state, baseVoice);
        if (baseEngine == VoiceEngine.Supertonic)
        {
            // Base voice is Supertonic, which speaks 31 languages natively.
            if (SupertonicLanguages.FromTag(detectedLang) is not null)
                return baseVoice;

            if (FindInstalledVoiceForLanguage(detectedLang) is { } installedOther)
                return installedOther;

            if (seenNoticeKeys.Add("unmapped:" + detectedLang))
                notices.Add($"no installed voice speaks '{detectedLang}'; using '{baseVoice}' instead.");
            return baseVoice;
        }

        if (baseEngine == VoiceEngine.BlueTts)
        {
            if (BlueTtsSpeaksLanguage(detectedLang))
            {
                bool needsHebrew = PronunciationRule.MatchesLanguage(detectedLang, "he")
                                   || PronunciationRule.MatchesLanguage(detectedLang, "yi");
                if (!needsHebrew || BlueTtsVoices.HasHebrewPack || HasLegacySyntheticBlueTtsOnnx())
                    return baseVoice;
            }
        }
        else
        {
            // Base voice is single-language (Piper, Kokoro, Phonon) or another non-Supertonic engine.
            string baseLang = LanguageForVoice(state, baseVoice, state.Settings);
            if (PronunciationRule.MatchesLanguage(detectedLang, baseLang))
                return baseVoice;
        }

        if (FindInstalledVoiceForLanguage(detectedLang) is { } otherVoice)
            return otherVoice;

        if (SupertonicLanguages.FromTag(detectedLang) is not null)
        {
            string style = string.IsNullOrWhiteSpace(state.Settings.DefaultVoice) ? "M1" : state.Settings.DefaultVoice.Trim();
            string supertonicFallback = VoiceId.ForSupertonic(
                ResolveEngine(state, style) == VoiceEngine.Supertonic ? VoiceId.Parse(style).Bare : "M1").ToString();
            if (IsVoiceInstalled(supertonicFallback))
                return supertonicFallback;
        }

        if (seenNoticeKeys.Add("unmapped:" + detectedLang))
            notices.Add($"no installed voice speaks '{detectedLang}'; using '{baseVoice}' instead.");
        return baseVoice;
    }

    /// <param name="rateScale">
    /// A caller's adjustment ON the configured rate, 1.0 for none.
    ///
    /// <para>Exists for the Speech Dispatcher path, where the rate is the screen
    /// reader's and arrives per utterance — see
    /// <see cref="SpeechRate.SpeechdRateScale"/>. It MULTIPLIES rather than
    /// replaces, so a person who set 1.2x in the Tune tab and never moved Orca's
    /// slider still hears 1.2x.</para>
    /// </param>
    public UtterancePlan Utterance(string? voice, string? language, double rateScale = 1.0) =>
        Utterance(_state, voice, language, rateScale);

    private UtterancePlan Utterance(ConfigState state, string? voice, string? language, double rateScale)
    {
        string configured = ConfiguredVoiceOf(state.Settings);
        // The one place the qualified form is unwrapped. Everything downstream —
        // the options record, the store, the calibration file, the engine router
        // — works in bare ids, because a bare id is what names a directory.
        var requested = VoiceId.Parse(voice ?? configured);
        string voiceId = requested.Bare;

        // A caller that sends nonsense must not be able to ask for a rate the
        // arithmetic below cannot answer. Bounded well outside anything the
        // speechd map produces (0.457 to 2.571), so it is a guard rather than a
        // second policy.
        if (double.IsNaN(rateScale) || rateScale <= 0) rateScale = 1.0;
        rateScale = Math.Clamp(rateScale, 0.1, 10.0);

        // THE SETTINGS THIS VOICE ACTUALLY RUNS ON. Identical to the global ones
        // unless somebody has scoped something to this engine or this voice, and
        // reference-equal in that case, so the rate below is the same arithmetic
        // it always was for every install that has no overrides.
        var scoped = SettingsFor(state, voice);
        double rate = (ReferenceEquals(scoped, state.Settings)
            ? state.RequestedRate
            : (scoped.EngineSpeed > 0 ? scoped.EngineSpeed : SpeechRate.DefaultEngineSpeed)
              * (scoped.DspRate > 0 ? scoped.DspRate : 1.0f)) * rateScale;

        var resolvedEngine = ResolveEngine(state, voice);
        float scopedDsp = (float)((scoped.DspRate > 0 ? scoped.DspRate : 1.0f) * rateScale);

        if (resolvedEngine == VoiceEngine.Supertonic
            && ReferenceEquals(scoped, state.Settings)
            && rateScale == 1.0)
        {
            return new UtterancePlan(Synthesis(state, voiceId, language), state.SupertonicStretch, EngineCapabilities.Supertonic.Key, null);
        }

        return GetAdapter(resolvedEngine).PlanUtterance(voiceId, language, scoped, rate, scopedDsp, requested.Speaker);
    }

    private static string ConfiguredVoiceOf(LinuxSettings settings) =>
        string.IsNullOrWhiteSpace(settings.VoiceId) ? settings.DefaultVoice : settings.VoiceId.Trim();

    /// <summary>
    /// The configured default voice, as written — the engine-qualified
    /// <c>VoiceId</c> when the file sets one, otherwise <c>DefaultVoice</c>.
    ///
    /// <para>Two keys and one answer, so that everything reading "the default
    /// voice" reads the same thing. A blank <c>VoiceId</c> means unset rather
    /// than empty: the file is hand-edited, and a key someone cleared should
    /// behave like a key they deleted.</para>
    /// </summary>
    public string ConfiguredVoice => ConfiguredVoiceOf(_state.Settings);

    /// <summary>
    /// The Supertonic voice the BENCHMARK measures — which is not always the
    /// voice that is speaking.
    ///
    /// <para><b>The sweep is a Supertonic measurement and always has been.</b>
    /// <c>MachineFacts.Current</c> stamps every profile <c>Engine:
    /// "supertonic"</c> and there is no Piper sweep, so its voice, its step count
    /// and its speed have to come from a Supertonic voice or the profile
    /// describes something that was never run.</para>
    ///
    /// <para><b>Reported 2026-09-06, and it made a warning nothing could
    /// clear.</b> The sweep took its voice from whatever was in force, so with a
    /// Piper voice selected it asked for a Supertonic style named after a Piper
    /// voice — <c>Voice style not found for 'en_US-hfc_male-medium'</c>, every
    /// row, three sweeps in the user's log — while the staleness guard beside it
    /// compared the stored profile's <c>TotalStep</c> against a Piper scope's.
    /// The banner said re-measure, the button could not, and both halves were the
    /// same mistake.</para>
    ///
    /// <para><c>DefaultVoice</c> is the fallback because it is only ever written
    /// for a Supertonic voice (see <c>SettingsFile.SetVoice</c>) and defaults to
    /// a style — so it is the last Supertonic voice this install used, and on an
    /// install that has never chosen one it is still a style the sweep can name.
    /// </para>
    /// </summary>
    /// <param name="voice">
    /// The voice in force — a <c>--voice</c> override, or null for the
    /// configured one. It is USED when it is Supertonic, so a machine swept
    /// while speaking M4 records M4.
    /// </param>
    public string BenchmarkVoiceFor(string? voice)
    {
        var state = _state;
        string effective = string.IsNullOrWhiteSpace(voice) ? ConfiguredVoiceOf(state.Settings) : voice.Trim();
        if (ResolveEngine(state, effective) == VoiceEngine.Supertonic) return effective;

        string style = string.IsNullOrWhiteSpace(state.Settings.DefaultVoice)
            ? SettingsSchema.DefaultVoice
            : state.Settings.DefaultVoice.Trim();

        return new VoiceId(VoiceEngine.Supertonic,
            ResolveEngine(state, style) == VoiceEngine.Supertonic ? VoiceId.Parse(style).Bare : SettingsSchema.DefaultVoice).ToString();
    }

    /// <summary>The configured voice's answer. See <see cref="BenchmarkVoiceFor"/>.</summary>
    public string BenchmarkVoice => BenchmarkVoiceFor(null);

    /// <summary>
    /// Concrete engine, voice, precision, options, and sample text for a Linux machine
    /// benchmark sweep across any installed engine (Supertonic, BlueTTS, Kokoro, Phonon, Piper).
    /// </summary>
    public sealed record BenchmarkTarget(
        VoiceEngine Engine,
        string VoiceId,
        string BareVoice,
        string Precision,
        int TotalStep,
        string Language,
        SynthesisOptions Options,
        string SampleText);

    /// <summary>
    /// Resolve which installed engine and voice should be benchmarked (or checked for
    /// benchmark staleness). Uses <paramref name="voiceOverride"/> when explicitly supplied
    /// (returning null if that explicit voice is not installed), otherwise uses the active
    /// configured voice when its engine is installed, falling back to the first installed
    /// engine so installs that removed Supertonic can still measure their active engines.
    /// </summary>
    public BenchmarkTarget? ResolveBenchmarkTarget(string? voiceOverride = null, string? languageOverride = null)
    {
        var state = _state;
        bool hasExplicit = !string.IsNullOrWhiteSpace(voiceOverride);
        string candidate = hasExplicit ? voiceOverride!.Trim() : ConfiguredVoiceOf(state.Settings);
        VoiceEngine candidateEngine = ResolveEngine(state, candidate);
        string candidateBare = VoiceId.Parse(candidate).Bare;

        (VoiceEngine Engine, string QualifiedVoice, string BareVoice)? resolved =
            TryResolveInstalledBenchmarkVoice(candidateEngine, candidate, candidateBare);

        if (resolved is null)
        {
            if (hasExplicit) return null;
            resolved = FindFirstInstalledBenchmarkVoice(state);
            if (resolved is null) return null;
        }

        var (engine, qualifiedVoice, bareVoice) = resolved.Value;
        string requestedPrecision = PrecisionFor(qualifiedVoice);
        var adapter = GetAdapter(engine);
        string effectivePrecision = adapter.ResolvePrecision(requestedPrecision)
            ?? adapter.Descriptor.ResolvePrecision(requestedPrecision);

        var scoped = SettingsFor(state, qualifiedVoice);
        string effectiveLang = !string.IsNullOrWhiteSpace(languageOverride)
            ? languageOverride.Trim()
            : LanguageForVoice(state, qualifiedVoice, scoped);

        var plan = Utterance(state, qualifiedVoice, effectiveLang, rateScale: 1.0);
        int totalStep = TotalStepFor(qualifiedVoice);

        string sampleLang = adapter.ResolveBenchmarkSampleLang(state, bareVoice, plan.Synthesis, effectiveLang, qualifiedVoice)
            ?? effectiveLang;

        string sampleText = BenchmarkSweep.SampleTextForLanguage(sampleLang);
        return new BenchmarkTarget(
            engine,
            qualifiedVoice,
            bareVoice,
            effectivePrecision,
            totalStep,
            sampleLang,
            plan.Synthesis,
            sampleText);
    }

    public string ResolveVoiceForEngine(VoiceEngine engine, string? voiceOverride = null)
    {
        var state = _state;
        string candidate = string.IsNullOrWhiteSpace(voiceOverride) ? ConfiguredVoiceOf(state.Settings) : voiceOverride.Trim();
        if (ResolveEngine(state, candidate) == engine)
            return candidate;

        return GetAdapterOrNull(engine) is { } adapter
            ? adapter.ResolveRepresentativeVoice(state, voiceOverride) ?? candidate
            : candidate;
    }

    private (VoiceEngine Engine, string QualifiedVoice, string BareVoice)? TryResolveInstalledBenchmarkVoice(
        VoiceEngine engine, string rawVoice, string bareVoice)
    {
        if (GetAdapterOrNull(engine) is not { } adapter)
            return null;

        if (!adapter.HasAssetsForPrecision(bareVoice, rawVoice))
            return null;

        if (engine == VoiceEngine.Supertonic)
        {
            var styles = adapter.InstalledVoices();
            if (styles.Count == 0)
            {
                string style = string.IsNullOrWhiteSpace(bareVoice) ? SettingsSchema.DefaultVoice : bareVoice;
                return (engine, VoiceId.For(engine, style).ToString(), style);
            }
            string chosen = styles.FirstOrDefault(s => string.Equals(s, bareVoice, StringComparison.OrdinalIgnoreCase))
                ?? styles[0];
            return (engine, VoiceId.For(engine, chosen).ToString(), chosen);
        }

        if (string.IsNullOrWhiteSpace(bareVoice))
            return null;

        string qualified = rawVoice.Contains(':') ? rawVoice : VoiceId.For(engine, bareVoice).ToString();
        return (engine, qualified, bareVoice);
    }

    private (VoiceEngine Engine, string QualifiedVoice, string BareVoice)? FindFirstInstalledBenchmarkVoice(ConfigState state)
    {
        foreach (var adapter in GetAdaptersByBenchmarkPriority())
        {
            var voices = adapter.InstalledVoices();
            if (voices.Count > 0)
            {
                string bare = voices[0];
                var found = TryResolveInstalledBenchmarkVoice(adapter.Engine, VoiceId.For(adapter.Engine, bare).ToString(), bare);
                if (found is not null) return found;
            }
            else if (adapter.IsFallbackOwner && Directory.Exists(Path.Combine(ModelsRoot, adapter.Descriptor.OnnxFolderName)))
            {
                string def = string.IsNullOrWhiteSpace(state.Settings.DefaultVoice) ? SettingsSchema.DefaultVoice : state.Settings.DefaultVoice.Trim();
                string bare = VoiceId.Parse(def).Bare;
                var found = TryResolveInstalledBenchmarkVoice(adapter.Engine, VoiceId.For(adapter.Engine, bare).ToString(), bare);
                if (found is not null) return found;
            }
        }
        return null;
    }

    /// <summary>
    /// The Supertonic half of <see cref="Utterance"/>, kept separate because the
    /// benchmark sweep wants exactly this and has no use for a stretch factor.
    ///
    /// <para><b>Resolved through this voice's scope, not the file's top level.</b>
    /// 0.2.13 changed what the sweep RECORDS to the effective voice's step count
    /// and left what it RUNS reading the global — so on any install with a scoped
    /// <c>TotalStep</c>, the rows measured one configuration and the profile was
    /// stamped with another. Two halves of one answer must come from one place.
    /// </para>
    /// </summary>
    public SynthesisOptions Synthesis(string? voice, string? language) =>
        Synthesis(_state, voice, language);

    private SynthesisOptions Synthesis(ConfigState state, string? voice, string? language)
    {
        var s = SettingsFor(state, voice);
        float synthSpeed = ReferenceEquals(s, state.Settings)
            ? state.SynthSpeed
            : SpeechRate.Compute(s.EngineSpeed, s.DspRate, s.RateClampCeiling).SynthSpeed;

        return new SupertonicOptions(
            // Bare, for the same reason Utterance unwraps: a Supertonic style
            // names models/voice_styles/<style>.json, and "supertonic:M1" is not
            // a filename.
            VoiceId.Parse(voice ?? ConfiguredVoiceOf(state.Settings)).Bare,
            SupertonicLanguages.Normalize(language ?? s.Language),
            s.TotalStep,
            // The CLAMPED speed, not EngineSpeed: the model is only well behaved
            // in roughly [0.9, ceiling], and whatever was asked for beyond that
            // is the stretch's job. Handing the raw value here would ask the
            // model for a rate it degrades at and then stretch it again.
            synthSpeed,
            s.SynthesisSilenceSec);
    }

    /// <summary>
    /// Build minimal 1-word / 1-step startup warmup passes for the active engine so
    /// first-press GPU kernel JIT, voice-style loading, and BlueTTS lazy phonemizers
    /// finish during background preload rather than stalling the user's first hotkey press.
    /// </summary>
    public IReadOnlyList<PreloadWarmupStep> BuildStartupWarmupSteps(
        VoiceEngine activeEngine,
        string? activeVoiceBare,
        string? voiceOverride = null,
        string? languageOverride = null)
    {
        var state = _state;
        return GetAdapterOrNull(activeEngine) is { } adapter
            ? adapter.BuildWarmupSteps(state, activeVoiceBare, voiceOverride, languageOverride)
            : [];
    }

    private bool IsHebrewConfiguredForBlueTts(ConfigState state, string activeBlueTtsVoice, string activeLang)
    {
        if (string.Equals(activeLang, "he", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!state.Settings.AutoDetectLanguage)
            return false;

        string? mapped = ScriptDetector.LookupLanguageVoice(
            state.Settings.LanguageVoices, "he", ScriptDetector.Hebr);
        if (!string.IsNullOrWhiteSpace(mapped))
        {
            string target = IsMappedVoiceAvailable(state, activeBlueTtsVoice, mapped)
                ? mapped.Trim()
                : ResolveFallbackVoice(state, activeBlueTtsVoice, "he");
            return ResolveEngine(state, target) == VoiceEngine.BlueTts;
        }

        // Unmapped Hebrew with AutoDetectLanguage + active BlueTTS voice + Hebrew pack installed
        // routes to the active BlueTTS voice in ChooseUnmappedVoice.
        return true;
    }

    private bool IsNonHebrewConfiguredForBlueTts(ConfigState state, string activeBlueTtsVoice)
    {
        if (!state.Settings.AutoDetectLanguage)
            return false;

        string? mapped = ScriptDetector.LookupLanguageVoice(
            state.Settings.LanguageVoices, "en", ScriptDetector.Latn);
        if (!string.IsNullOrWhiteSpace(mapped))
        {
            string target = IsMappedVoiceAvailable(state, activeBlueTtsVoice, mapped)
                ? mapped.Trim()
                : ResolveFallbackVoice(state, activeBlueTtsVoice, "en");
            return ResolveEngine(state, target) == VoiceEngine.BlueTts;
        }

        return true;
    }

    private string? ResolveInstalledSupertonicWarmupVoice(
        ConfigState state, string? voiceOverride, string? activeBare = null)
    {
        string stylesDir = Path.Combine(ModelsRoot, EngineCapabilities.Supertonic.StoreFolderName);
        if (!Directory.Exists(stylesDir)) return null;

        string? TryCandidate(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || !VoiceId.TryParse(raw, out var parsed))
                return null;
            if (parsed.Engine is not (VoiceEngine.Supertonic or VoiceEngine.Unspecified))
                return null;
            if (!StorePath.IsSafeVoiceId(parsed.Bare))
                return null;
            string? stylePath = StorePath.Under(stylesDir, parsed.Bare + ".json");
            return stylePath is not null && File.Exists(stylePath) ? parsed.Bare : null;
        }

        string startup = string.IsNullOrWhiteSpace(voiceOverride)
            ? ConfiguredVoiceOf(state.Settings)
            : voiceOverride.Trim();
        return TryCandidate(activeBare)
            ?? TryCandidate(startup)
            ?? TryCandidate(state.Settings.DefaultVoice)
            ?? TryCandidate(SettingsSchema.DefaultVoice);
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
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            string json = reader.ReadToEnd();
            rawSettings = SettingsDocument.Parse(json);

            return rawSettings.Deserialize(HostConfigJsonContext.Default.LinuxSettings)
                   ?? new LinuxSettings();
        }
        catch (Exception ex)
        {
            rawSettings = null;
            notes.Add($"could not read {path}: {ex.Message} — using defaults.");
            return new LinuxSettings();
        }
    }

    private static PronunciationsConfig LoadPronunciations(string path, List<string> notes)
    {
        if (!File.Exists(path)) return new PronunciationsConfig();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(fs, HostConfigJsonContext.Default.PronunciationsConfig)
                   ?? new PronunciationsConfig();
        }
        catch (Exception ex)
        {
            notes.Add($"could not read {path}: {ex.Message} — no pronunciation rules applied.");
            return new PronunciationsConfig();
        }
    }
}
