using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Synthesis.Piper;

namespace VibeSuperTonic.Windows.Common;

public sealed record WindowsVoiceLanguage(string HexLcid, string DisplayName, string IsoCode);

public sealed record WindowsVoiceInfo(
    string Id,
    string DisplayName,
    string Gender,
    VoiceEngine Engine,
    string QualifiedId,
    string TokenName,
    IReadOnlyList<WindowsVoiceLanguage> Languages,
    int SampleRate);

/// <summary>
/// Canonical Windows SAPI 5 token naming, descriptor-backed installed voice discovery,
/// and voice ID validation shared across <c>VibeSuperTonic.Launcher</c> and
/// <c>VibeSuperTonic.RenderHost</c>.
/// </summary>
public static class WindowsSapiVoices
{
    public const string EngineClsid = "{F2A8C7B1-1234-5678-9ABC-DEF012345678}";
    public const string LanguageHexLcid = "409";
    public const string TokenPrefix = "VibeSuperTonic_";
    public const string TokenSchemaVersion = "6";

    public static readonly string[] LegacyTokenNames = ["VibeSuperTonic_Spike"];

    public static readonly string[] VoiceTokenRoots =
    [
        @"SOFTWARE\Microsoft\Speech\Voices\Tokens",
        @"SOFTWARE\Microsoft\Speech_OneCore\Voices\Tokens",
    ];

    public static readonly IReadOnlyList<WindowsVoiceLanguage> SupertonicVoiceLanguages =
        SupertonicLanguages.All
            .Select(l => new WindowsVoiceLanguage(l.HexLcid, l.DisplayName, l.Code))
            .ToArray();

    private static readonly WindowsVoiceLanguage LangEnUs = new("409", "English (United States)", "en-us");
    private static readonly WindowsVoiceLanguage LangEnGb = new("809", "English (United Kingdom)", "en-gb");
    private static readonly WindowsVoiceLanguage LangHeIl = new("40D", "Hebrew (Israel)", "he");
    private static readonly WindowsVoiceLanguage LangZhCn = new("804", "Chinese (Simplified)", "zh");
    private static readonly WindowsVoiceLanguage LangJaJp = new("411", "Japanese (Japan)", "ja");
    private static readonly WindowsVoiceLanguage LangEsEs = new("40A", "Spanish (Spain)", "es");
    private static readonly WindowsVoiceLanguage LangItIt = new("410", "Italian (Italy)", "it");
    private static readonly WindowsVoiceLanguage LangDeDe = new("407", "German (Germany)", "de");
    private static readonly WindowsVoiceLanguage LangRuRu = new("419", "Russian (Russia)", "ru");

    public static readonly IReadOnlyList<(string Id, string DisplayName, string Gender)> BuiltInSupertonicStyles =
    [
        ("M1", "VibeSuperTonic M1", "Male"),
        ("M2", "VibeSuperTonic M2", "Male"),
        ("M3", "VibeSuperTonic M3", "Male"),
        ("M4", "VibeSuperTonic M4", "Male"),
        ("M5", "VibeSuperTonic M5", "Male"),
        ("F1", "VibeSuperTonic F1", "Female"),
        ("F2", "VibeSuperTonic F2", "Female"),
        ("F3", "VibeSuperTonic F3", "Female"),
        ("F4", "VibeSuperTonic F4", "Female"),
        ("F5", "VibeSuperTonic F5", "Female"),
    ];

    /// <summary>
    /// Canonical HKLM registry subkey name for a voice token.
    /// Supertonic keeps <c>VibeSuperTonic_M1..F5</c> for full backward compatibility;
    /// other engines use <c>VibeSuperTonic_&lt;engine&gt;_&lt;bare&gt;</c>.
    /// </summary>
    public static string TokenNameFor(VoiceEngine engine, string bareId)
    {
        string safe = SanitizeTokenSegment(bareId);
        if (engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified)
            return $"{TokenPrefix}{safe}";

        string tag = EngineCapabilities.KeyFor(engine);
        return $"{TokenPrefix}{tag}_{safe}";
    }

    public static string TokenNameFor(string qualifiedOrBareVoiceId)
    {
        if (string.IsNullOrWhiteSpace(qualifiedOrBareVoiceId))
            return TokenPrefix;

        string trimmed = qualifiedOrBareVoiceId.Trim();
        int colon = trimmed.IndexOf(':');
        if (colon > 0 && colon < trimmed.Length - 1)
        {
            string prefix = trimmed[..colon].Trim().ToLowerInvariant();
            string bare = trimmed[(colon + 1)..].Trim();
            int hash = bare.IndexOf(VoiceId.SpeakerSeparator);
            if (hash > 0 && int.TryParse(bare[(hash + 1)..], out int spk) && spk >= 0)
                bare = bare[..hash];

            string safeBare = SanitizeTokenSegment(bare);
            if (prefix is "supertonic" or "st")
                return $"{TokenPrefix}{safeBare}";

            if (EngineCapabilities.TryGet(prefix, out var desc))
                return $"{TokenPrefix}{desc.Key}_{safeBare}";

            return $"{TokenPrefix}{SanitizeTokenSegment(prefix)}_{safeBare}";
        }

        var parsed = VoiceId.Parse(trimmed);
        return TokenNameFor(parsed.Engine, parsed.Bare);
    }

    public static string SanitizeTokenSegment(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var chars = new char[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            chars[i] = char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '_';
        }
        return new string(chars);
    }

    /// <summary>
    /// Discover every installed Windows-eligible voice under <c>&lt;baseDir&gt;\models</c>
    /// backed by Core's unified <see cref="EngineInstallState"/> and <see cref="StampCachedVoiceStore"/>.
    /// </summary>
    public static IReadOnlyList<WindowsVoiceInfo> DiscoverInstalled(string baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir)) return Array.Empty<WindowsVoiceInfo>();
        string modelsRoot = WindowsDataPaths.ModelsRootFor(baseDir);
        if (!Directory.Exists(modelsRoot)) return Array.Empty<WindowsVoiceInfo>();

        var discovered = EngineInstallState.DiscoverInstalled(modelsRoot);
        if (discovered.Count == 0) return Array.Empty<WindowsVoiceInfo>();

        PiperCatalog? piperCatalog = null;
        KokoroCatalog? kokoroCatalog = null;
        PhononCatalog? phononCatalog = null;
        BlueTtsCatalog? blueCatalog = null;
        bool hasPhonikud = false;
        bool checkedPhonikud = false;
        bool hasBlueHebrew = false;
        bool checkedBlueHebrew = false;

        var result = new List<WindowsVoiceInfo>();
        foreach (var entry in discovered)
        {
            var desc = entry.Descriptor;
            var snap = entry.Snapshot;
            switch (desc.Engine)
            {
                case VoiceEngine.Supertonic:
                {
                    var installedSet = new HashSet<string>(snap.InstalledVoices, StringComparer.OrdinalIgnoreCase);
                    var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var builtIn in BuiltInSupertonicStyles)
                    {
                        if (!installedSet.Contains(builtIn.Id)) continue;
                        emitted.Add(builtIn.Id);
                        result.Add(new WindowsVoiceInfo(
                            Id: builtIn.Id,
                            DisplayName: builtIn.DisplayName,
                            Gender: builtIn.Gender,
                            Engine: VoiceEngine.Supertonic,
                            QualifiedId: builtIn.Id,
                            TokenName: TokenNameFor(VoiceEngine.Supertonic, builtIn.Id),
                            Languages: SupertonicVoiceLanguages,
                            SampleRate: desc.DefaultSampleRate));
                    }
                    foreach (string bareId in snap.InstalledVoices)
                    {
                        if (!emitted.Add(bareId)) continue;
                        result.Add(new WindowsVoiceInfo(
                            Id: bareId,
                            DisplayName: $"VibeSuperTonic {SupertonicVoiceInstaller.DisplayNameFor(bareId)}",
                            Gender: bareId.StartsWith('F') || bareId.StartsWith('f') ? "Female" : "Male",
                            Engine: VoiceEngine.Supertonic,
                            QualifiedId: bareId,
                            TokenName: TokenNameFor(VoiceEngine.Supertonic, bareId),
                            Languages: SupertonicVoiceLanguages,
                            SampleRate: desc.DefaultSampleRate));
                    }
                    break;
                }

                case VoiceEngine.Piper:
                    if (!checkedPhonikud)
                    {
                        hasPhonikud = PhonikudAssets.IsInstalled(modelsRoot);
                        checkedPhonikud = true;
                    }
                    if (!hasPhonikud) break;
                    piperCatalog ??= PiperCatalog.TryLoad(baseDir);
                    foreach (string bareId in snap.InstalledVoices)
                    {
                        if (!snap.VoicePaths.TryGetValue(bareId, out string? onnxPath)) continue;
                        if (!File.Exists(onnxPath + ".json")) continue;
                        try
                        {
                            var cfg = PiperVoiceConfig.Load(onnxPath + ".json");
                            if (!cfg.IsPhonikud) continue;

                            var catEntry = piperCatalog?.Find(bareId);
                            string label = catEntry is not null && !string.IsNullOrWhiteSpace(catEntry.Name)
                                ? $"VibeSuperTonic {catEntry.Name} (Hebrew)"
                                : $"VibeSuperTonic {bareId} (Hebrew)";
                            result.Add(new WindowsVoiceInfo(
                                Id: bareId,
                                DisplayName: label,
                                Gender: "Male",
                                Engine: VoiceEngine.Piper,
                                QualifiedId: VoiceId.ForPiper(bareId).ToString(),
                                TokenName: TokenNameFor(VoiceEngine.Piper, bareId),
                                Languages: [LangHeIl],
                                SampleRate: cfg.SampleRate > 0 ? cfg.SampleRate : desc.DefaultSampleRate));
                        }
                        catch { /* skip malformed config */ }
                    }
                    break;

                case VoiceEngine.Kokoro:
                    kokoroCatalog ??= KokoroCatalog.TryLoad(baseDir);
                    foreach (string bareId in snap.InstalledVoices)
                    {
                        var cat = kokoroCatalog?.Find(bareId);
                        string kokoroLang = cat?.Language?.Kokoro is { Length: > 0 } kl
                            ? kl
                            : KokoroVocab.LanguageFromVoiceId(bareId);
                        var lang = KokoroLanguageInfo(kokoroLang);
                        string gender = NormalizeGender(cat?.Gender, bareId.Length >= 2 && bareId[1] == 'm' ? "Male" : "Female");
                        string name = cat is not null && !string.IsNullOrWhiteSpace(cat.Name) ? cat.Name : bareId;
                        result.Add(new WindowsVoiceInfo(
                            Id: bareId,
                            DisplayName: $"VibeSuperTonic Kokoro {name}",
                            Gender: gender,
                            Engine: VoiceEngine.Kokoro,
                            QualifiedId: VoiceId.ForKokoro(bareId).ToString(),
                            TokenName: TokenNameFor(VoiceEngine.Kokoro, bareId),
                            Languages: [lang],
                            SampleRate: KokoroVocab.SampleRate));
                    }
                    break;

                case VoiceEngine.Phonon:
                    phononCatalog ??= PhononCatalog.TryLoad(baseDir);
                    foreach (string bareId in snap.InstalledVoices)
                    {
                        var cat = phononCatalog?.Find(bareId);
                        string name = cat is not null && !string.IsNullOrWhiteSpace(cat.Name) ? cat.Name : bareId;
                        string gender = NormalizeGender(cat?.Gender, "Female");
                        result.Add(new WindowsVoiceInfo(
                            Id: bareId,
                            DisplayName: $"VibeSuperTonic Phonon {name}",
                            Gender: gender,
                            Engine: VoiceEngine.Phonon,
                            QualifiedId: VoiceId.ForPhonon(bareId).ToString(),
                            TokenName: TokenNameFor(VoiceEngine.Phonon, bareId),
                            Languages: [LangEnUs],
                            SampleRate: PhononConstants.SampleRate));
                    }
                    break;

                case VoiceEngine.BlueTts:
                    blueCatalog ??= BlueTtsCatalog.TryLoad(baseDir);
                    if (!checkedBlueHebrew)
                    {
                        hasBlueHebrew = BlueTtsAssets.HasHebrewPack(modelsRoot);
                        checkedBlueHebrew = true;
                    }
                    foreach (string bareId in snap.InstalledVoices)
                    {
                        var cat = blueCatalog?.Find(bareId);
                        string name = cat is not null && !string.IsNullOrWhiteSpace(cat.Name) ? cat.Name : bareId;
                        string gender = NormalizeGender(
                            cat?.Gender,
                            bareId.Contains("male", StringComparison.OrdinalIgnoreCase)
                            && !bareId.Contains("female", StringComparison.OrdinalIgnoreCase)
                                ? "Male" : "Female");
                        var langs = BlueTtsLanguagesFor(cat?.Language, hasBlueHebrew);
                        result.Add(new WindowsVoiceInfo(
                            Id: bareId,
                            DisplayName: $"VibeSuperTonic BlueTTS {name}",
                            Gender: gender,
                            Engine: VoiceEngine.BlueTts,
                            QualifiedId: VoiceId.ForBlueTts(bareId).ToString(),
                            TokenName: TokenNameFor(VoiceEngine.BlueTts, bareId),
                            Languages: langs,
                            SampleRate: BlueTtsAssets.SampleRate));
                    }
                    break;

                default:
                    foreach (string bareId in snap.InstalledVoices)
                    {
                        string qualified = VoiceId.For(desc.Engine, bareId).ToString();
                        result.Add(new WindowsVoiceInfo(
                            Id: bareId,
                            DisplayName: $"VibeSuperTonic {desc.DisplayName} {bareId}",
                            Gender: "Female",
                            Engine: desc.Engine,
                            QualifiedId: qualified,
                            TokenName: TokenNameFor(desc.Engine, bareId),
                            Languages: [LangEnUs],
                            SampleRate: desc.DefaultSampleRate));
                    }
                    break;
            }
        }

        return result;
    }

    /// <summary>
    /// Validate a voice ID passed to <c>--set defaultvoice=…</c> or settings:
    /// checks installed voices and known catalog/built-in Supertonic styles so
    /// unknown bare IDs (<c>Z9</c>) and unknown Supertonic styles (<c>supertonic:Z9</c>)
    /// are rejected.
    /// </summary>
    public static bool IsKnownOrValidVoiceId(string? value, string? baseDir, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();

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

        string? catalogSupertonic = FindSupertonicCatalogOrBuiltInStyle(trimmed, baseDir);
        if (catalogSupertonic is not null)
        {
            canonical = catalogSupertonic;
            return true;
        }

        if (VoiceId.TryParse(trimmed, out var parsed)
            && parsed.Engine != VoiceEngine.Unspecified
            && StorePath.IsSafeVoiceId(parsed.Bare))
        {
            if (parsed.Engine == VoiceEngine.Supertonic)
            {
                string? stStyle = FindSupertonicCatalogOrBuiltInStyle(parsed.Bare, baseDir);
                if (stStyle is null) return false;
                canonical = stStyle;
                return true;
            }

            canonical = parsed.ToString();
            return true;
        }

        return false;
    }

    private static string? FindSupertonicCatalogOrBuiltInStyle(string bareId, string? baseDir)
    {
        if (!StorePath.IsSafeVoiceId(bareId)) return null;

        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            string modelsRoot = WindowsDataPaths.ModelsRootFor(baseDir);
            var storeSnap = SupertonicVoiceStore.Snapshot(modelsRoot);
            foreach (string installed in storeSnap.RawVoiceIds)
            {
                if (string.Equals(installed, bareId, StringComparison.OrdinalIgnoreCase))
                    return installed;
            }

            var manifest = Manifest.TryLoad(baseDir);
            if (manifest is not null)
            {
                var cat = SupertonicVoiceInstaller.FindVoice(manifest, bareId);
                if (cat is not null)
                    return cat.Id;
            }
        }

        foreach (var builtIn in BuiltInSupertonicStyles)
        {
            if (string.Equals(builtIn.Id, bareId, StringComparison.OrdinalIgnoreCase))
                return builtIn.Id;
        }

        return null;
    }

    public static WindowsVoiceLanguage KokoroLanguageInfo(string? kokoroLang) =>
        (kokoroLang ?? "").Trim().ToLowerInvariant() switch
        {
            "en-gb" => LangEnGb,
            "zh" or "zh-cn" => LangZhCn,
            "ja" or "ja-jp" => LangJaJp,
            "es" => LangEsEs,
            "it" => LangItIt,
            _ => LangEnUs,
        };

    private static IReadOnlyList<WindowsVoiceLanguage> BlueTtsLanguagesFor(string? primaryLang, bool includeHebrew)
    {
        var all = new List<WindowsVoiceLanguage> { LangEnUs };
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

    public static VoiceEngine ResolveVoiceEngine(string? voiceId, string? baseDir = null)
    {
        if (!VoiceId.TryParse(voiceId, out var parsed))
            return VoiceEngine.Supertonic;

        if (parsed.Engine != VoiceEngine.Unspecified)
            return parsed.Engine;

        string? root = string.IsNullOrWhiteSpace(baseDir)
            ? (WindowsDataPaths.RegisteredBaseDir() ?? WindowsDataPaths.BaseDir)
            : baseDir;

        if (!string.IsNullOrWhiteSpace(root))
        {
            string modelsRoot = WindowsDataPaths.ModelsRootFor(root);
            var piperSnap = new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Piper).Snapshot();
            if (piperSnap.VoicePaths.TryGetValue(parsed.Bare, out string? onnxPath)
                && PhonikudAssets.IsInstalled(modelsRoot)
                && File.Exists(onnxPath + ".json"))
            {
                try
                {
                    if (PiperVoiceConfig.Load(onnxPath + ".json").IsPhonikud)
                        return VoiceEngine.Piper;
                }
                catch { }
            }
        }

        return VoiceEngine.Supertonic;
    }

    public static string ResolveInstalledPrecision(VoiceEngine engine, string modelsRoot, string? requestedPrecision)
    {
        var desc = EngineCapabilities.ForOrNull(engine) ?? EngineCapabilities.Supertonic;
        return engine switch
        {
            VoiceEngine.Kokoro => KokoroAssets.ResolveInstalledModel(modelsRoot, requestedPrecision)?.Precision
                                  ?? desc.ResolvePrecision(requestedPrecision),
            VoiceEngine.Phonon => ResolvePhononPrecision(modelsRoot, desc, requestedPrecision),
            VoiceEngine.BlueTts => BlueTtsAssets.ResolveInstalledPrecision(modelsRoot, requestedPrecision)
                                   ?? desc.ResolvePrecision(requestedPrecision),
            _ => desc.ResolvePrecision(requestedPrecision),
        };
    }

    private static string ResolvePhononPrecision(string modelsRoot, EngineDescriptor desc, string? requestedPrecision)
    {
        string want = desc.ResolvePrecision(requestedPrecision);
        if (PhononAssets.HasPrecisionAssets(modelsRoot, want))
            return want;
        string alt = string.Equals(want, EngineCapabilities.PrecisionFp32, StringComparison.OrdinalIgnoreCase)
            ? EngineCapabilities.PrecisionInt8
            : EngineCapabilities.PrecisionFp32;
        return PhononAssets.HasPrecisionAssets(modelsRoot, alt) ? alt : want;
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
}
