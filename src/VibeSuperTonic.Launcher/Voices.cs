using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;

namespace VibeSuperTonic.Launcher;

internal sealed record VoiceLanguage(string HexLcid, string DisplayName, string IsoCode);

internal sealed record Voice(
    string Id,
    string DisplayName,
    string Gender,
    VoiceEngine Engine = VoiceEngine.Supertonic,
    string? QualifiedIdOverride = null,
    string? TokenNameOverride = null,
    IReadOnlyList<VoiceLanguage>? LanguagesOverride = null,
    int SampleRate = 44_100)
{
    public string QualifiedId =>
        QualifiedIdOverride ?? (Engine == VoiceEngine.Supertonic ? Id : new VoiceId(Engine, Id).ToString());

    public string TokenName =>
        TokenNameOverride ?? Voices.TokenNameFor(Engine, Id);

    public IReadOnlyList<VoiceLanguage> Languages =>
        LanguagesOverride ?? Voices.SupertonicVoiceLanguages;

    public string PrimaryHexLcid =>
        Languages.Count > 0 ? Languages[0].HexLcid : Voices.LanguageHexLcid;

    public string PrimaryIsoCode =>
        Languages.Count > 0 ? Languages[0].IsoCode : "en";

    public string LanguageSemicolonList =>
        string.Join(';', Languages.Select(l => l.HexLcid).Distinct(StringComparer.OrdinalIgnoreCase));
}

internal static class Voices
{
    public const string EngineClsid = "{F2A8C7B1-1234-5678-9ABC-DEF012345678}";
    public const string LanguageHexLcid = "409"; // en-US — primary fallback LCID
    public const string TokenPrefix = "VibeSuperTonic_";

    // Bumped to 6 for Stage 5 multi-engine dynamic voice registration: tokens now
    // carry VibeSuperTonicVoiceId + VibeSuperTonicEngine and accurate per-engine
    // LCIDs (40D Hebrew, 804 Chinese, 411 Japanese, 409 en-US, 809 en-GB, etc.).
    public const string TokenSchemaVersion = "6";

    public static readonly IReadOnlyList<VoiceLanguage> SupertonicVoiceLanguages =
        SupertonicLanguages.All
            .Select(l => new VoiceLanguage(l.HexLcid, l.DisplayName, l.Code))
            .ToArray();

    private static readonly VoiceLanguage LangEnUs = new("409", "English (United States)", "en-us");
    private static readonly VoiceLanguage LangEnGb = new("809", "English (United Kingdom)", "en-gb");
    private static readonly VoiceLanguage LangHeIl = new("40D", "Hebrew (Israel)", "he");
    private static readonly VoiceLanguage LangZhCn = new("804", "Chinese (Simplified)", "zh");
    private static readonly VoiceLanguage LangJaJp = new("411", "Japanese (Japan)", "ja");
    private static readonly VoiceLanguage LangEsEs = new("40A", "Spanish (Spain)", "es");
    private static readonly VoiceLanguage LangItIt = new("410", "Italian (Italy)", "it");
    private static readonly VoiceLanguage LangDeDe = new("407", "German (Germany)", "de");
    private static readonly VoiceLanguage LangRuRu = new("419", "Russian (Russia)", "ru");

    /// <summary>The 10 built-in Supertonic 3 voices (kept for backward compatibility).</summary>
    public static readonly Voice[] All =
    {
        new("M1", "VibeSuperTonic M1", "Male"),
        new("M2", "VibeSuperTonic M2", "Male"),
        new("M3", "VibeSuperTonic M3", "Male"),
        new("M4", "VibeSuperTonic M4", "Male"),
        new("M5", "VibeSuperTonic M5", "Male"),
        new("F1", "VibeSuperTonic F1", "Female"),
        new("F2", "VibeSuperTonic F2", "Female"),
        new("F3", "VibeSuperTonic F3", "Female"),
        new("F4", "VibeSuperTonic F4", "Female"),
        new("F5", "VibeSuperTonic F5", "Female"),
    };

    public static readonly string[] LegacyTokenNames = { "VibeSuperTonic_Spike" };

    public static readonly string[] VoiceTokenRoots =
    {
        @"SOFTWARE\Microsoft\Speech\Voices\Tokens",
        @"SOFTWARE\Microsoft\Speech_OneCore\Voices\Tokens",
    };

    /// <summary>
    /// Canonical HKLM registry subkey name for a voice token.
    /// Supertonic keeps <c>VibeSuperTonic_M1..F5</c> for full backward compatibility;
    /// other engines use <c>VibeSuperTonic_&lt;engine&gt;_&lt;bare&gt;</c>.
    /// </summary>
    public static string TokenNameFor(VoiceEngine engine, string bareId)
    {
        string safe = SanitizeTokenSegment(bareId);
        return engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified
            ? $"{TokenPrefix}{safe}"
            : $"{TokenPrefix}{EngineTag(engine)}_{safe}";
    }

    public static string TokenNameFor(string qualifiedOrBareVoiceId)
    {
        if (!VoiceId.TryParse(qualifiedOrBareVoiceId, out var parsed))
            return $"{TokenPrefix}{SanitizeTokenSegment(qualifiedOrBareVoiceId)}";
        return TokenNameFor(parsed.Engine, parsed.Bare);
    }

    public static string EngineTag(VoiceEngine engine) => engine switch
    {
        VoiceEngine.Supertonic => "supertonic",
        VoiceEngine.Piper => "piper",
        VoiceEngine.Kokoro => "kokoro",
        VoiceEngine.Phonon => "phonon",
        VoiceEngine.BlueTts => "bluetts",
        _ => "supertonic",
    };

    public static string EngineDisplayName(VoiceEngine engine) => engine switch
    {
        VoiceEngine.Supertonic => "Supertonic 3",
        VoiceEngine.Piper => "Phonikud Hebrew",
        VoiceEngine.Kokoro => "Kokoro 82M",
        VoiceEngine.Phonon => "Phonon 31M",
        VoiceEngine.BlueTts => "BlueTTS V3",
        _ => "Supertonic 3",
    };

    /// <summary>
    /// Discover every voice currently installed under <c>&lt;baseDir&gt;\models</c>
    /// across all 5 pure-MIT/Apache/OpenRAIL-M Windows engines.
    /// </summary>
    public static IReadOnlyList<Voice> DiscoverInstalled(string baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir)) return Array.Empty<Voice>();
        string modelsRoot = Path.Combine(baseDir, "models");
        if (!Directory.Exists(modelsRoot)) return Array.Empty<Voice>();

        var result = new List<Voice>();

        // 1. Supertonic 3
        if (IsSupertonicModelInstalled(modelsRoot))
        {
            string stylesDir = Path.Combine(modelsRoot, "voice_styles");
            foreach (var v in All)
            {
                if (File.Exists(Path.Combine(stylesDir, v.Id + ".json")))
                    result.Add(v);
            }
        }

        // 2. Phonikud-Piper Hebrew (pure C#, zero espeak-ng)
        if (PhonikudAssets.IsInstalled(modelsRoot))
        {
            var piperCatalog = PiperCatalog.TryLoad(baseDir);
            var piperInstaller = new PiperVoiceInstaller(modelsRoot);
            foreach (string bareId in piperInstaller.Installed())
            {
                string? onnxPath = StorePath.Under(Path.Combine(modelsRoot, "piper", bareId), bareId + ".onnx");
                if (onnxPath is null || !File.Exists(onnxPath + ".json")) continue;
                try
                {
                    var cfg = PiperVoiceConfig.Load(onnxPath + ".json");
                    if (!cfg.IsPhonikud) continue; // Windows ZIP is 100% espeak-free

                    var catEntry = piperCatalog?.Find(bareId);
                    string label = catEntry is not null && !string.IsNullOrWhiteSpace(catEntry.Name)
                        ? $"VibeSuperTonic {catEntry.Name} (Hebrew)"
                        : $"VibeSuperTonic {bareId} (Hebrew)";
                    result.Add(new Voice(
                        Id: bareId,
                        DisplayName: label,
                        Gender: "Male",
                        Engine: VoiceEngine.Piper,
                        QualifiedIdOverride: VoiceId.ForPiper(bareId).ToString(),
                        LanguagesOverride: new[] { LangHeIl },
                        SampleRate: cfg.SampleRate > 0 ? cfg.SampleRate : 22_050));
                }
                catch { /* skip malformed config */ }
            }
        }

        // 3. Kokoro 82M (pure-C# Misaki EN + CJK ZH/JA)
        var kokoroInstaller = new KokoroVoiceInstaller(modelsRoot);
        var kokoroCatalog = KokoroCatalog.TryLoad(baseDir);
        foreach (string bareId in kokoroInstaller.Installed())
        {
            var cat = kokoroCatalog?.Find(bareId);
            string kokoroLang = cat?.Language?.Kokoro is { Length: > 0 } kl
                ? kl
                : KokoroVocab.LanguageFromVoiceId(bareId);
            var lang = KokoroLanguageInfo(kokoroLang);
            string gender = NormalizeGender(cat?.Gender, bareId.Length >= 2 && bareId[1] == 'm' ? "Male" : "Female");
            string name = cat is not null && !string.IsNullOrWhiteSpace(cat.Name) ? cat.Name : bareId;
            result.Add(new Voice(
                Id: bareId,
                DisplayName: $"VibeSuperTonic Kokoro {name}",
                Gender: gender,
                Engine: VoiceEngine.Kokoro,
                QualifiedIdOverride: VoiceId.ForKokoro(bareId).ToString(),
                LanguagesOverride: new[] { lang },
                SampleRate: KokoroVocab.SampleRate));
        }

        // 4. Phonon 31M (24 kHz streaming English)
        var phononInstaller = new PhononVoiceInstaller(modelsRoot);
        var phononCatalog = PhononCatalog.TryLoad(baseDir);
        foreach (string bareId in phononInstaller.Installed())
        {
            var cat = phononCatalog?.Find(bareId);
            string name = cat is not null && !string.IsNullOrWhiteSpace(cat.Name) ? cat.Name : bareId;
            string gender = NormalizeGender(cat?.Gender, "Female");
            result.Add(new Voice(
                Id: bareId,
                DisplayName: $"VibeSuperTonic Phonon {name}",
                Gender: gender,
                Engine: VoiceEngine.Phonon,
                QualifiedIdOverride: VoiceId.ForPhonon(bareId).ToString(),
                LanguagesOverride: new[] { LangEnUs },
                SampleRate: PhononConstants.SampleRate));
        }

        // 5. BlueTTS V3 (44.1 kHz multilingual + optional Hebrew RenikudPlus)
        var blueInstaller = new BlueTtsVoiceInstaller(modelsRoot);
        var blueCatalog = BlueTtsCatalog.TryLoad(baseDir);
        bool hasBlueHebrew = BlueTtsAssets.HasHebrewPack(modelsRoot);
        foreach (string bareId in blueInstaller.Installed())
        {
            var cat = blueCatalog?.Find(bareId);
            string name = cat is not null && !string.IsNullOrWhiteSpace(cat.Name) ? cat.Name : bareId;
            string gender = NormalizeGender(cat?.Gender,
                bareId.Contains("male", StringComparison.OrdinalIgnoreCase)
                && !bareId.Contains("female", StringComparison.OrdinalIgnoreCase)
                    ? "Male" : "Female");
            var langs = BlueTtsLanguagesFor(cat?.Language, hasBlueHebrew);
            result.Add(new Voice(
                Id: bareId,
                DisplayName: $"VibeSuperTonic BlueTTS {name}",
                Gender: gender,
                Engine: VoiceEngine.BlueTts,
                QualifiedIdOverride: VoiceId.ForBlueTts(bareId).ToString(),
                LanguagesOverride: langs,
                SampleRate: BlueTtsAssets.SampleRate));
        }

        return result;
    }

    /// <summary>
    /// Voices to register in Windows SAPI 5 + OneCore and offer in Tune/Export/Benchmark:
    /// all currently installed voices across all engines, falling back to the 10 Supertonic
    /// voices on a fresh install before any model weights have been downloaded.
    /// </summary>
    public static IReadOnlyList<Voice> ForRegistration(string baseDir)
    {
        var installed = DiscoverInstalled(baseDir);
        return installed.Count > 0 ? installed : All;
    }

    public static bool IsSupertonicModelInstalled(string modelsRoot)
    {
        string onnxDir = Path.Combine(modelsRoot, "onnx");
        return File.Exists(Path.Combine(onnxDir, "tts.json"))
            && File.Exists(Path.Combine(onnxDir, "text_encoder.onnx"))
            && File.Exists(Path.Combine(onnxDir, "duration_predictor.onnx"))
            && File.Exists(Path.Combine(onnxDir, "vector_estimator.onnx"))
            && File.Exists(Path.Combine(onnxDir, "vocoder.onnx"));
    }

    public static bool HasAnyInstalledEngine(string baseDir) =>
        DiscoverInstalled(baseDir).Count > 0;

    /// <summary>
    /// Validate a voice ID passed to <c>--set defaultvoice=…</c>:
    /// accepts any built-in Supertonic ID (<c>M1..F5</c>), any installed voice, or any
    /// well-formed qualified voice ID (<c>kokoro:…</c>, <c>phonon:…</c>, <c>bluetts:…</c>,
    /// <c>piper:…</c>, <c>supertonic:…</c>) with a safe bare ID, while rejecting unknown
    /// bare IDs like <c>Z9</c>.
    /// </summary>
    public static bool IsKnownOrValidVoiceId(string? value, string? baseDir, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();

        var st = All.FirstOrDefault(v => v.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (st is not null)
        {
            canonical = st.Id;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            var inst = DiscoverInstalled(baseDir).FirstOrDefault(v =>
                v.QualifiedId.Equals(trimmed, StringComparison.OrdinalIgnoreCase)
                || v.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (inst is not null)
            {
                canonical = inst.QualifiedId;
                return true;
            }
        }

        if (VoiceId.TryParse(trimmed, out var parsed)
            && parsed.Engine != VoiceEngine.Unspecified
            && StorePath.IsSafeVoiceId(parsed.Bare))
        {
            if (parsed.Engine == VoiceEngine.Supertonic)
            {
                var stq = All.FirstOrDefault(v => v.Id.Equals(parsed.Bare, StringComparison.OrdinalIgnoreCase));
                if (stq is null) return false;
                canonical = stq.Id;
                return true;
            }
            canonical = parsed.ToString();
            return true;
        }

        return false;
    }

    public static IEnumerable<string> AllTokenNames(string? baseDir = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in All)
            if (seen.Add(v.TokenName)) yield return v.TokenName;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            foreach (var v in DiscoverInstalled(baseDir))
                if (seen.Add(v.TokenName)) yield return v.TokenName;
        }
        foreach (var t in LegacyTokenNames)
            if (seen.Add(t)) yield return t;
    }

    internal static VoiceLanguage KokoroLanguageInfo(string? kokoroLang) =>
        (kokoroLang ?? "").Trim().ToLowerInvariant() switch
        {
            "en-gb" => LangEnGb,
            "zh" or "zh-cn" => LangZhCn,
            "ja" or "ja-jp" => LangJaJp,
            "es" => LangEsEs,
            "it" => LangItIt,
            _ => LangEnUs,
        };

    private static IReadOnlyList<VoiceLanguage> BlueTtsLanguagesFor(string? primaryLang, bool includeHebrew)
    {
        var all = new List<VoiceLanguage> { LangEnUs };
        if (includeHebrew) all.Add(LangHeIl);
        all.Add(LangEsEs);
        all.Add(LangItIt);
        all.Add(LangDeDe);
        all.Add(LangRuRu);

        string norm = BlueTtsAssets.NormalizeModelLanguage(primaryLang);
        int idx = all.FindIndex(l => l.IsoCode.StartsWith(norm, StringComparison.OrdinalIgnoreCase));
        if (idx > 0)
        {
            var primary = all[idx];
            all.RemoveAt(idx);
            all.Insert(0, primary);
        }
        return all;
    }

    private static string NormalizeGender(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Trim();
        if (s.Equals("m", StringComparison.OrdinalIgnoreCase) || s.Equals("male", StringComparison.OrdinalIgnoreCase))
            return "Male";
        if (s.Equals("f", StringComparison.OrdinalIgnoreCase) || s.Equals("female", StringComparison.OrdinalIgnoreCase))
            return "Female";
        return fallback;
    }

    private static string SanitizeTokenSegment(string raw)
    {
        var chars = new char[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            chars[i] = char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '_';
        }
        return new string(chars);
    }
}
