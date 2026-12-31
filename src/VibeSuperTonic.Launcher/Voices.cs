using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Windows.Common;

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
    public const string EngineClsid = WindowsSapiVoices.EngineClsid;
    public const string LanguageHexLcid = WindowsSapiVoices.LanguageHexLcid;
    public const string TokenPrefix = WindowsSapiVoices.TokenPrefix;
    public const string TokenSchemaVersion = WindowsSapiVoices.TokenSchemaVersion;

    public static readonly IReadOnlyList<VoiceLanguage> SupertonicVoiceLanguages =
        WindowsSapiVoices.SupertonicVoiceLanguages
            .Select(l => new VoiceLanguage(l.HexLcid, l.DisplayName, l.IsoCode))
            .ToArray();

    /// <summary>The 10 built-in Supertonic 3 voices (kept for backward compatibility).</summary>
    public static readonly Voice[] All =
        WindowsSapiVoices.BuiltInSupertonicStyles
            .Select(v => new Voice(v.Id, v.DisplayName, v.Gender))
            .ToArray();

    public static readonly string[] LegacyTokenNames = WindowsSapiVoices.LegacyTokenNames;
    public static readonly string[] VoiceTokenRoots = WindowsSapiVoices.VoiceTokenRoots;

    public static string TokenNameFor(VoiceEngine engine, string bareId) =>
        WindowsSapiVoices.TokenNameFor(engine, bareId);

    public static string TokenNameFor(string qualifiedOrBareVoiceId) =>
        WindowsSapiVoices.TokenNameFor(qualifiedOrBareVoiceId);

    public static string EngineTag(VoiceEngine engine) =>
        EngineCapabilities.KeyFor(engine);

    public static string EngineDisplayName(VoiceEngine engine) =>
        EngineCapabilities.ForOrNull(engine)?.DisplayName ?? EngineCapabilities.Supertonic.DisplayName;

    public static IReadOnlyList<Voice> DiscoverInstalled(string baseDir)
    {
        var discovered = WindowsSapiVoices.DiscoverInstalled(baseDir);
        if (discovered.Count == 0) return Array.Empty<Voice>();

        var result = new List<Voice>(discovered.Count);
        foreach (var v in discovered)
        {
            var langs = v.Engine == VoiceEngine.Supertonic
                ? SupertonicVoiceLanguages
                : v.Languages.Select(l => new VoiceLanguage(l.HexLcid, l.DisplayName, l.IsoCode)).ToArray();

            result.Add(new Voice(
                Id: v.Id,
                DisplayName: v.DisplayName,
                Gender: v.Gender,
                Engine: v.Engine,
                QualifiedIdOverride: v.QualifiedId,
                TokenNameOverride: v.TokenName,
                LanguagesOverride: langs,
                SampleRate: v.SampleRate));
        }
        return result;
    }

    public static IReadOnlyList<Voice> ForRegistration(string baseDir) =>
        DiscoverInstalled(baseDir);

    public static bool IsSupertonicModelInstalled(string modelsRoot) =>
        new StampCachedVoiceStore(modelsRoot, EngineCapabilities.Supertonic).Snapshot().HasModel;

    public static bool HasAnyInstalledEngine(string baseDir) =>
        !string.IsNullOrWhiteSpace(baseDir)
        && EngineInstallState.HasAnyInstalledEngine(WindowsDataPaths.ModelsRootFor(baseDir));

    public static bool IsKnownOrValidVoiceId(string? value, string? baseDir, out string canonical) =>
        WindowsSapiVoices.IsKnownOrValidVoiceId(value, baseDir, out canonical);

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

    internal static VoiceLanguage KokoroLanguageInfo(string? kokoroLang)
    {
        var info = WindowsSapiVoices.KokoroLanguageInfo(kokoroLang);
        return new VoiceLanguage(info.HexLcid, info.DisplayName, info.IsoCode);
    }
}
