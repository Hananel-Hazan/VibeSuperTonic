using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Resolves voice-to-engine ownership, multilingual script runs, language-to-voice
/// fallbacks, utterance plans, benchmark targets, and startup warmup steps.
/// </summary>
internal sealed class LanguageRouter(SettingsStore store)
{
    private static readonly HashSet<string> StandardSupertonicStyles = new(StringComparer.OrdinalIgnoreCase)
        { "M1", "M2", "M3", "M4", "M5", "F1", "F2", "F3", "F4", "F5" };

    private static readonly string[] BlueTtsLanguages = ["he", "en", "es", "it", "de", "ru", "yi"];

    private readonly SettingsStore _store = store;

    public VoiceEngine ResolveEngine(string? voice) => ResolveEngine(_store.CurrentState, voice);

    internal VoiceEngine ResolveEngine(ConfigState state, string? voice)
    {
        string configured = SettingsStore.ConfiguredVoiceOf(state.Settings);
        var id = VoiceId.Parse(string.IsNullOrWhiteSpace(voice) ? configured : voice);
        return id.Engine != VoiceEngine.Unspecified ? id.Engine : (ResolveUnqualifiedEngine(id.Bare) ?? VoiceEngine.Supertonic);
    }

    internal VoiceEngine? ResolveUnqualifiedEngine(string bareVoice)
    {
        if (string.IsNullOrWhiteSpace(bareVoice)) return null;
        var ordered = _store.GetAdaptersByUnqualifiedPriority();
        foreach (var adapter in ordered)
            if (!adapter.IsFallbackOwner && adapter.IsVoiceInstalled(bareVoice)) return adapter.Engine;
        foreach (var adapter in ordered)
            if (adapter.IsFallbackOwner && adapter.IsVoiceInstalled(bareVoice)) return adapter.Engine;
        return null;
    }

    public string PrecisionFor(string? voice)
    {
        var state = _store.CurrentState;
        var engine = ResolveEngine(state, voice);
        return EngineCapabilities.For(engine).ResolvePrecision(_store.SettingsFor(state, voice).Precision);
    }

    public bool HasAnyInstalledEngine() => EngineInstallState.HasAnyInstalledEngine(_store.ModelsRoot);

    private bool HasLegacySyntheticBlueTtsOnnx()
    {
        try
        {
            string dir = BlueTtsAssets.DirectoryFor(_store.ModelsRoot);
            if (!Directory.Exists(dir)) return false;
            if (BlueTtsAssets.IsCoreInstalled(_store.ModelsRoot, BlueTtsAssets.PrecisionInt8)
                || BlueTtsAssets.IsCoreInstalled(_store.ModelsRoot, BlueTtsAssets.PrecisionFp32))
                return false;
            return Directory.EnumerateFiles(dir, "*.onnx", SearchOption.TopDirectoryOnly).Any();
        }
        catch { return false; }
    }

    public IReadOnlyList<HostConfig.ResolvedScriptRun> ResolveScriptRuns(
        string text, string? explicitVoice, string? explicitLanguage, double rateScale, out string? fallbackNotice)
    {
        var state = _store.CurrentState;
        fallbackNotice = null;
        string baseVoice = string.IsNullOrWhiteSpace(explicitVoice) ? SettingsStore.ConfiguredVoiceOf(state.Settings) : explicitVoice.Trim();
        var baseScoped = _store.SettingsFor(state, baseVoice);
        string baseLang = !string.IsNullOrWhiteSpace(explicitLanguage) ? explicitLanguage.Trim() : LanguageForVoice(state, baseVoice, baseScoped);

        if (!state.Settings.AutoDetectLanguage || !string.IsNullOrWhiteSpace(explicitLanguage) || string.IsNullOrEmpty(text))
        {
            return [new HostConfig.ResolvedScriptRun(0, text.Length, ScriptDetector.Common, baseLang, baseVoice,
                Utterance(state, explicitVoice, explicitLanguage, rateScale), baseScoped, SampleRateHint(baseVoice))];
        }

        var scriptRuns = ScriptDetector.Split(text);
        var resolved = new List<HostConfig.ResolvedScriptRun>(scriptRuns.Count);
        var notices = new List<string>();
        var seenNoticeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sr in scriptRuns)
        {
            string detectedLang = ScriptDetector.ResolveLanguage(sr.Script, baseLang, state.Settings.ScriptLanguages, text.Substring(sr.Start, sr.Length));
            string chosenVoice;
            if (!string.IsNullOrWhiteSpace(explicitVoice))
            {
                chosenVoice = explicitVoice.Trim();
            }
            else
            {
                string? mapped = ScriptDetector.LookupLanguageVoice(state.Settings.LanguageVoices, detectedLang, sr.Script);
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

            resolved.Add(new HostConfig.ResolvedScriptRun(
                sr.Start, sr.Length, sr.Script, detectedLang, chosenVoice,
                Utterance(state, chosenVoice, detectedLang, rateScale), _store.SettingsFor(state, chosenVoice), SampleRateHint(chosenVoice)));
        }

        if (resolved.Count > 1)
            resolved = CoalesceInlineCodeSwitchRuns(state, resolved, rateScale);

        if (notices.Count > 0)
            fallbackNotice = string.Join(" ", notices);
        return resolved;
    }

    private List<HostConfig.ResolvedScriptRun> CoalesceInlineCodeSwitchRuns(
        ConfigState state, List<HostConfig.ResolvedScriptRun> resolved, double rateScale)
    {
        var coalesced = new List<HostConfig.ResolvedScriptRun>(resolved.Count) { resolved[0] };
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
                string mergedLang = string.Equals(prev.Script, ScriptDetector.Hebr, StringComparison.Ordinal) ? prev.Language
                    : (string.Equals(cur.Script, ScriptDetector.Hebr, StringComparison.Ordinal) ? cur.Language : prev.Language);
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
        return coalesced;
    }

    private static bool IsInlineCodeSwitchScript(string script) =>
        string.Equals(script, ScriptDetector.Hebr, StringComparison.Ordinal)
        || string.Equals(script, ScriptDetector.Latn, StringComparison.Ordinal)
        || string.Equals(script, ScriptDetector.Common, StringComparison.Ordinal);

    public string LanguageForVoice(string? voice)
    {
        var state = _store.CurrentState;
        return LanguageForVoice(state, voice, _store.SettingsFor(state, voice));
    }

    internal string LanguageForVoice(ConfigState state, string? voice, LinuxSettings scoped)
    {
        string effective = string.IsNullOrWhiteSpace(voice) ? SettingsStore.ConfiguredVoiceOf(state.Settings) : voice.Trim();
        var parsed = VoiceId.Parse(effective);
        var engine = ResolveEngine(state, effective);
        return _store.GetAdapterOrNull(engine) is { } adapter
            ? adapter.LanguageForVoice(parsed.Bare, scoped)
            : SupertonicLanguages.Normalize(scoped.Language);
    }

    internal static bool IsLocalePrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return false;
        int sep = prefix.IndexOf('_');
        if (sep < 0) return prefix.Length is 2 or 3 && prefix.All(char.IsAsciiLetter);
        string lang = prefix[..sep], region = prefix[(sep + 1)..];
        return lang.Length is 2 or 3 && lang.All(char.IsAsciiLetter)
               && region.Length is >= 2 and <= 4 && region.All(char.IsAsciiLetterOrDigit);
    }

    internal static string KokoroLanguageForVoice(string bareVoice)
    {
        if (string.IsNullOrWhiteSpace(bareVoice)) return "en-US";
        return char.ToLowerInvariant(bareVoice[0]) switch
        {
            'a' => "en-US", 'b' => "en-GB", 'e' => "es", 'f' => "fr", 'h' => "hi",
            'i' => "it", 'j' => "ja", 'p' => "pt", 'z' => "zh", _ => "en-US",
        };
    }

    public int SampleRateHint(string voice)
    {
        var parsed = VoiceId.Parse(voice);
        var engine = ResolveEngine(voice);
        return _store.GetAdapterOrNull(engine) is { } adapter
            ? adapter.SampleRateHint(parsed.Bare)
            : (EngineCapabilities.ForOrNull(engine)?.DefaultSampleRate ?? EngineCapabilities.Supertonic.DefaultSampleRate);
    }

    public bool IsVoiceInstalled(string voice)
    {
        if (!VoiceId.TryParse(voice, out var parsed) || !StorePath.IsSafeVoiceId(parsed.Bare)) return false;
        if (parsed.Engine != VoiceEngine.Unspecified)
            return _store.GetAdapterOrNull(parsed.Engine) is { } adapter && adapter.IsVoiceInstalled(parsed.Bare);
        return ResolveUnqualifiedEngine(parsed.Bare) is not null;
    }

    internal bool IsMappedVoiceAvailable(ConfigState state, string baseVoice, string mapped)
    {
        if (IsVoiceInstalled(mapped)) return true;
        if (!VoiceId.TryParse(mapped, out var parsed) || !StorePath.IsSafeVoiceId(parsed.Bare)) return false;
        return parsed.Engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified
               && ResolveEngine(state, baseVoice) == VoiceEngine.Supertonic
               && !Directory.Exists(Path.Combine(_store.ModelsRoot, "voice_styles"))
               && StandardSupertonicStyles.Contains(parsed.Bare);
    }

    internal string? FindInstalledVoiceForLanguage(string langCode)
    {
        foreach (var adapter in _store.GetAdaptersByUnqualifiedPriority())
        {
            if (adapter.IsFallbackOwner) continue;
            var voices = adapter.InstalledVoices();
            if (voices.Count == 0) continue;
            foreach (string bare in voices)
                if (VoiceMatchesLanguage(adapter.Engine, bare, langCode))
                    return VoiceId.For(adapter.Engine, bare).ToString();
        }
        return null;
    }

    internal bool VoiceMatchesLanguage(VoiceEngine engine, string bare, string langCode)
    {
        if (engine == VoiceEngine.BlueTts)
        {
            if (!BlueTtsSpeaksLanguage(langCode)) return false;
            bool needsHebrew = PronunciationRule.MatchesLanguage(langCode, "he") || PronunciationRule.MatchesLanguage(langCode, "yi");
            return !needsHebrew || _store.BlueTtsVoices.HasHebrewPack || HasLegacySyntheticBlueTtsOnnx();
        }
        if (engine == VoiceEngine.Piper)
        {
            int dash = bare.IndexOf('-');
            string prefix = dash > 0 ? bare[..dash] : "";
            var cfg = _store.PiperVoices.Config(bare);
            string? espeak = cfg?.EspeakVoice, langTag = cfg?.LanguageCode;
            return (prefix.Length > 0 && PronunciationRule.MatchesLanguage(langCode, prefix))
                   || (!string.IsNullOrWhiteSpace(langTag) && PronunciationRule.MatchesLanguage(langCode, langTag))
                   || (!string.IsNullOrWhiteSpace(espeak) && PronunciationRule.MatchesLanguage(langCode, espeak))
                   || (cfg?.IsPhonikud == true && PronunciationRule.MatchesLanguage(langCode, "he"));
        }
        var adapter = _store.GetAdapter(engine);
        return adapter.SupportsLanguage(langCode) || PronunciationRule.MatchesLanguage(langCode, adapter.LanguageForVoice(bare, _store.Settings));
    }

    private static bool BlueTtsSpeaksLanguage(string langCode)
    {
        foreach (string lang in BlueTtsLanguages)
            if (PronunciationRule.MatchesLanguage(langCode, lang)) return true;
        return false;
    }

    internal string ResolveFallbackVoice(ConfigState state, string baseVoice, string detectedLang)
    {
        if (FindInstalledVoiceForLanguage(detectedLang) is { } matching) return matching;
        if (IsVoiceInstalled(baseVoice)) return baseVoice;
        string defaultStyle = string.IsNullOrWhiteSpace(state.Settings.DefaultVoice) ? "M1" : state.Settings.DefaultVoice.Trim();
        string stCandidate = VoiceId.ForSupertonic(VoiceId.Parse(defaultStyle).Bare).ToString();
        return IsVoiceInstalled(stCandidate) ? stCandidate : baseVoice;
    }

    internal string ChooseUnmappedVoice(
        ConfigState state, string baseVoice, string detectedLang, HashSet<string> seenNoticeKeys, List<string> notices)
    {
        var baseEngine = ResolveEngine(state, baseVoice);
        if (baseEngine == VoiceEngine.Supertonic)
        {
            if (SupertonicLanguages.FromTag(detectedLang) is not null) return baseVoice;
            if (FindInstalledVoiceForLanguage(detectedLang) is { } installedOther) return installedOther;
            if (seenNoticeKeys.Add("unmapped:" + detectedLang))
                notices.Add($"no installed voice speaks '{detectedLang}'; using '{baseVoice}' instead.");
            return baseVoice;
        }
        if (baseEngine == VoiceEngine.BlueTts)
        {
            if (BlueTtsSpeaksLanguage(detectedLang))
            {
                bool needsHebrew = PronunciationRule.MatchesLanguage(detectedLang, "he") || PronunciationRule.MatchesLanguage(detectedLang, "yi");
                if (!needsHebrew || _store.BlueTtsVoices.HasHebrewPack || HasLegacySyntheticBlueTtsOnnx()) return baseVoice;
            }
        }
        else if (PronunciationRule.MatchesLanguage(detectedLang, LanguageForVoice(state, baseVoice, state.Settings)))
        {
            return baseVoice;
        }

        if (FindInstalledVoiceForLanguage(detectedLang) is { } otherVoice) return otherVoice;
        if (SupertonicLanguages.FromTag(detectedLang) is not null)
        {
            string style = string.IsNullOrWhiteSpace(state.Settings.DefaultVoice) ? "M1" : state.Settings.DefaultVoice.Trim();
            string stFallback = VoiceId.ForSupertonic(ResolveEngine(state, style) == VoiceEngine.Supertonic ? VoiceId.Parse(style).Bare : "M1").ToString();
            if (IsVoiceInstalled(stFallback)) return stFallback;
        }
        if (seenNoticeKeys.Add("unmapped:" + detectedLang))
            notices.Add($"no installed voice speaks '{detectedLang}'; using '{baseVoice}' instead.");
        return baseVoice;
    }

    public HostConfig.UtterancePlan Utterance(string? voice, string? language, double rateScale = 1.0) =>
        Utterance(_store.CurrentState, voice, language, rateScale);

    private HostConfig.UtterancePlan Utterance(ConfigState state, string? voice, string? language, double rateScale)
    {
        string configured = SettingsStore.ConfiguredVoiceOf(state.Settings);
        var requested = VoiceId.Parse(voice ?? configured);
        if (double.IsNaN(rateScale) || rateScale <= 0) rateScale = 1.0;
        rateScale = Math.Clamp(rateScale, 0.1, 10.0);

        var scoped = _store.SettingsFor(state, voice);
        double rate = (ReferenceEquals(scoped, state.Settings)
            ? state.RequestedRate
            : (scoped.EngineSpeed > 0 ? scoped.EngineSpeed : SpeechRate.DefaultEngineSpeed)
              * (scoped.DspRate > 0 ? scoped.DspRate : 1.0f)) * rateScale;

        var resolvedEngine = ResolveEngine(state, voice);
        float scopedDsp = (float)((scoped.DspRate > 0 ? scoped.DspRate : 1.0f) * rateScale);
        if (resolvedEngine == VoiceEngine.Supertonic && ReferenceEquals(scoped, state.Settings) && rateScale == 1.0)
            return new(Synthesis(state, requested.Bare, language), state.SupertonicStretch, EngineCapabilities.Supertonic.Key, null);

        return _store.GetAdapter(resolvedEngine).PlanUtterance(requested.Bare, language, scoped, rate, scopedDsp, requested.Speaker);
    }

    public string BenchmarkVoiceFor(string? voice)
    {
        var state = _store.CurrentState;
        string effective = string.IsNullOrWhiteSpace(voice) ? SettingsStore.ConfiguredVoiceOf(state.Settings) : voice.Trim();
        if (ResolveEngine(state, effective) == VoiceEngine.Supertonic) return effective;
        string style = string.IsNullOrWhiteSpace(state.Settings.DefaultVoice) ? SettingsSchema.DefaultVoice : state.Settings.DefaultVoice.Trim();
        return new VoiceId(VoiceEngine.Supertonic,
            ResolveEngine(state, style) == VoiceEngine.Supertonic ? VoiceId.Parse(style).Bare : SettingsSchema.DefaultVoice).ToString();
    }

    public HostConfig.BenchmarkTarget? ResolveBenchmarkTarget(string? voiceOverride = null, string? languageOverride = null)
    {
        var state = _store.CurrentState;
        bool hasExplicit = !string.IsNullOrWhiteSpace(voiceOverride);
        string candidate = hasExplicit ? voiceOverride!.Trim() : SettingsStore.ConfiguredVoiceOf(state.Settings);
        var resolved = TryResolveInstalledBenchmarkVoice(ResolveEngine(state, candidate), candidate, VoiceId.Parse(candidate).Bare);
        if (resolved is null)
        {
            if (hasExplicit) return null;
            resolved = FindFirstInstalledBenchmarkVoice(state);
            if (resolved is null) return null;
        }

        var (engine, qualifiedVoice, bareVoice) = resolved.Value;
        string requestedPrecision = PrecisionFor(qualifiedVoice);
        var adapter = _store.GetAdapter(engine);
        string effectivePrecision = adapter.ResolvePrecision(requestedPrecision) ?? adapter.Descriptor.ResolvePrecision(requestedPrecision);
        var scoped = _store.SettingsFor(state, qualifiedVoice);
        string effectiveLang = !string.IsNullOrWhiteSpace(languageOverride) ? languageOverride.Trim() : LanguageForVoice(state, qualifiedVoice, scoped);
        var plan = Utterance(state, qualifiedVoice, effectiveLang, rateScale: 1.0);
        string sampleLang = adapter.ResolveBenchmarkSampleLang(state, bareVoice, plan.Synthesis, effectiveLang, qualifiedVoice) ?? effectiveLang;
        return new HostConfig.BenchmarkTarget(
            engine, qualifiedVoice, bareVoice, effectivePrecision, _store.SettingsFor(state, qualifiedVoice).TotalStep,
            sampleLang, plan.Synthesis, BenchmarkSweep.SampleTextForLanguage(sampleLang));
    }

    public string ResolveVoiceForEngine(VoiceEngine engine, string? voiceOverride = null)
    {
        var state = _store.CurrentState;
        string candidate = string.IsNullOrWhiteSpace(voiceOverride) ? SettingsStore.ConfiguredVoiceOf(state.Settings) : voiceOverride.Trim();
        if (ResolveEngine(state, candidate) == engine) return candidate;
        return _store.GetAdapterOrNull(engine)?.ResolveRepresentativeVoice(state, voiceOverride) ?? candidate;
    }

    private (VoiceEngine Engine, string QualifiedVoice, string BareVoice)? TryResolveInstalledBenchmarkVoice(
        VoiceEngine engine, string rawVoice, string bareVoice)
    {
        if (_store.GetAdapterOrNull(engine) is not { } adapter || !adapter.HasAssetsForPrecision(bareVoice, rawVoice)) return null;
        if (engine == VoiceEngine.Supertonic)
        {
            var styles = adapter.InstalledVoices();
            string chosen = styles.Count == 0
                ? (string.IsNullOrWhiteSpace(bareVoice) ? SettingsSchema.DefaultVoice : bareVoice)
                : (styles.FirstOrDefault(s => string.Equals(s, bareVoice, StringComparison.OrdinalIgnoreCase)) ?? styles[0]);
            return (engine, VoiceId.For(engine, chosen).ToString(), chosen);
        }
        if (string.IsNullOrWhiteSpace(bareVoice)) return null;
        return (engine, rawVoice.Contains(':') ? rawVoice : VoiceId.For(engine, bareVoice).ToString(), bareVoice);
    }

    private (VoiceEngine Engine, string QualifiedVoice, string BareVoice)? FindFirstInstalledBenchmarkVoice(ConfigState state)
    {
        foreach (var adapter in _store.GetAdaptersByBenchmarkPriority())
        {
            var voices = adapter.InstalledVoices();
            if (voices.Count > 0)
            {
                string bare = voices[0];
                if (TryResolveInstalledBenchmarkVoice(adapter.Engine, VoiceId.For(adapter.Engine, bare).ToString(), bare) is { } found) return found;
            }
            else if (adapter.IsFallbackOwner && Directory.Exists(Path.Combine(_store.ModelsRoot, adapter.Descriptor.OnnxFolderName)))
            {
                string def = string.IsNullOrWhiteSpace(state.Settings.DefaultVoice) ? SettingsSchema.DefaultVoice : state.Settings.DefaultVoice.Trim();
                string bare = VoiceId.Parse(def).Bare;
                if (TryResolveInstalledBenchmarkVoice(adapter.Engine, VoiceId.For(adapter.Engine, bare).ToString(), bare) is { } found) return found;
            }
        }
        return null;
    }

    public SynthesisOptions Synthesis(string? voice, string? language) => Synthesis(_store.CurrentState, voice, language);

    internal SynthesisOptions Synthesis(ConfigState state, string? voice, string? language)
    {
        var s = _store.SettingsFor(state, voice);
        float synthSpeed = ReferenceEquals(s, state.Settings)
            ? state.SynthSpeed
            : SpeechRate.Compute(s.EngineSpeed, s.DspRate, s.RateClampCeiling).SynthSpeed;
        return new SupertonicOptions(
            VoiceId.Parse(voice ?? SettingsStore.ConfiguredVoiceOf(state.Settings)).Bare,
            SupertonicLanguages.Normalize(language ?? s.Language),
            s.TotalStep, synthSpeed, s.SynthesisSilenceSec);
    }

    public IReadOnlyList<PreloadWarmupStep> BuildStartupWarmupSteps(
        VoiceEngine activeEngine, string? activeVoiceBare, string? voiceOverride = null, string? languageOverride = null) =>
        _store.GetAdapterOrNull(activeEngine) is { } adapter
            ? adapter.BuildWarmupSteps(_store.CurrentState, activeVoiceBare, voiceOverride, languageOverride)
            : [];

    internal IReadOnlyList<PreloadWarmupStep> BuildBlueTtsWarmupSteps(
        ConfigState state, string? bareVoice, string? languageOverride)
    {
        if (string.IsNullOrWhiteSpace(bareVoice)) return [];
        string qualified = VoiceId.For(VoiceEngine.BlueTts, bareVoice).ToString();
        var scoped = _store.SettingsFor(state, qualified);
        string rawLang = !string.IsNullOrWhiteSpace(languageOverride) ? languageOverride.Trim() : LanguageForVoice(state, qualified, scoped);
        string activeLang = BlueTtsAssets.NormalizeModelLanguage(rawLang);
        float cfgScale = Math.Clamp(scoped.CfgScale, (float)KnobRanges.CfgScaleMin, (float)KnobRanges.CfgScaleMax);

        bool warmHebrew = _store.BlueTtsVoices.HasHebrewPack && IsHebrewConfiguredForBlueTts(state, qualified, activeLang);
        string? nonHebrewLang = activeLang != "he" ? activeLang : (IsNonHebrewConfiguredForBlueTts(state, qualified) ? "en" : null);

        PreloadWarmupStep StepFor(string lang) => new(
            VoiceSampleText.WarmupWordForLanguage(lang),
            new BlueTtsOptions(bareVoice, lang, TotalStep: 1, Speed: 1.0f, CfgScale: cfgScale, AllowInlineCodeSwitch: false, SilenceSeconds: 0f),
            GpuOnly: false);

        var steps = new List<PreloadWarmupStep>(2);
        if (activeLang == "he") { if (warmHebrew) steps.Add(StepFor("he")); if (nonHebrewLang is not null) steps.Add(StepFor(nonHebrewLang)); if (steps.Count == 0) steps.Add(StepFor("en")); }
        else { steps.Add(StepFor(nonHebrewLang ?? "en")); if (warmHebrew) steps.Add(StepFor("he")); }
        return steps;
    }

    internal IReadOnlyList<PreloadWarmupStep> BuildSupertonicWarmupSteps(
        ConfigState state, string? bareVoice, string? voiceOverride, string? languageOverride)
    {
        string? bare = ResolveInstalledSupertonicWarmupVoice(state, voiceOverride, bareVoice);
        if (bare is null) return [];
        var scoped = _store.SettingsFor(state, VoiceId.For(VoiceEngine.Supertonic, bare).ToString());
        string lang = SupertonicLanguages.Normalize(!string.IsNullOrWhiteSpace(languageOverride) ? languageOverride : scoped.Language);
        return [new PreloadWarmupStep(VoiceSampleText.WarmupWordForLanguage(lang), new SupertonicOptions(bare, lang, TotalStep: 1, Speed: 1.0f, SilenceSeconds: 0f), GpuOnly: true)];
    }

    private bool IsHebrewConfiguredForBlueTts(ConfigState state, string activeBlueTtsVoice, string activeLang)
    {
        if (string.Equals(activeLang, "he", StringComparison.OrdinalIgnoreCase)) return true;
        if (!state.Settings.AutoDetectLanguage) return false;
        string? mapped = ScriptDetector.LookupLanguageVoice(state.Settings.LanguageVoices, "he", ScriptDetector.Hebr);
        if (!string.IsNullOrWhiteSpace(mapped))
        {
            string target = IsMappedVoiceAvailable(state, activeBlueTtsVoice, mapped) ? mapped.Trim() : ResolveFallbackVoice(state, activeBlueTtsVoice, "he");
            return ResolveEngine(state, target) == VoiceEngine.BlueTts;
        }
        return true;
    }

    private bool IsNonHebrewConfiguredForBlueTts(ConfigState state, string activeBlueTtsVoice)
    {
        if (!state.Settings.AutoDetectLanguage) return false;
        string? mapped = ScriptDetector.LookupLanguageVoice(state.Settings.LanguageVoices, "en", ScriptDetector.Latn);
        if (!string.IsNullOrWhiteSpace(mapped))
        {
            string target = IsMappedVoiceAvailable(state, activeBlueTtsVoice, mapped) ? mapped.Trim() : ResolveFallbackVoice(state, activeBlueTtsVoice, "en");
            return ResolveEngine(state, target) == VoiceEngine.BlueTts;
        }
        return true;
    }

    private string? ResolveInstalledSupertonicWarmupVoice(ConfigState state, string? voiceOverride, string? activeBare = null)
    {
        string stylesDir = Path.Combine(_store.ModelsRoot, EngineCapabilities.Supertonic.StoreFolderName);
        if (!Directory.Exists(stylesDir)) return null;

        string? TryCandidate(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || !VoiceId.TryParse(raw, out var parsed)) return null;
            if (parsed.Engine is not (VoiceEngine.Supertonic or VoiceEngine.Unspecified)) return null;
            if (!StorePath.IsSafeVoiceId(parsed.Bare)) return null;
            return StorePath.Under(stylesDir, parsed.Bare + ".json") is { } stylePath && File.Exists(stylePath) ? parsed.Bare : null;
        }

        string startup = string.IsNullOrWhiteSpace(voiceOverride) ? SettingsStore.ConfiguredVoiceOf(state.Settings) : voiceOverride.Trim();
        return TryCandidate(activeBare) ?? TryCandidate(startup) ?? TryCandidate(state.Settings.DefaultVoice) ?? TryCandidate(SettingsSchema.DefaultVoice);
    }
}
