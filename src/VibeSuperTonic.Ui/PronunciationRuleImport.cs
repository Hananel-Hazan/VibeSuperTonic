using System.Text.Json.Nodes;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Ui;

internal static class PronunciationRuleImport
{
    public static string SafeString(JsonObject? obj, string key, string fallback = "") =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out string? s) ? s : fallback;

    public static string SafeLanguage(JsonObject? obj)
    {
        string raw = SafeString(obj, "Language").Trim();
        if (raw.Length == 0 || string.Equals(raw, "all", StringComparison.OrdinalIgnoreCase))
            return "";
        return ScriptDetector.NormalizeTag(raw);
    }

    public static bool SafeBool(JsonObject? obj, string key, bool fallback = true) =>
        obj?[key] is JsonValue v && v.TryGetValue<bool>(out bool b) ? b : fallback;

    public static bool TryValidateRule(JsonObject raw, out JsonObject? normalized)
    {
        normalized = null;

        if (raw["Match"] is not JsonValue mv || !mv.TryGetValue<string>(out string? match) || string.IsNullOrEmpty(match))
            return false;

        if (!TryOptionalString(raw["Replace"], "", out string replace)) return false;
        if (!TryOptionalString(raw["Notes"], "", out string notes)) return false;
        if (!TryOptionalString(raw["Language"], "", out string language)) return false;
        if (!TryOptionalBool(raw["Enabled"], true, out bool enabled)) return false;
        if (!TryOptionalBool(raw["WholeWord"], true, out bool wholeWord)) return false;
        if (!TryOptionalBool(raw["CaseSensitive"], true, out bool caseSensitive)) return false;
        if (!TryOptionalBool(raw["IsRegex"], false, out bool isRegex)) return false;

        normalized = (JsonObject)raw.DeepClone();
        normalized["Match"] = match;
        if (normalized["Replace"] is null) normalized["Replace"] = replace;
        if (normalized["Notes"] is null) normalized["Notes"] = notes;
        if (normalized["Enabled"] is null) normalized["Enabled"] = enabled;
        if (normalized["WholeWord"] is null) normalized["WholeWord"] = wholeWord;
        if (normalized["CaseSensitive"] is null) normalized["CaseSensitive"] = caseSensitive;
        if (isRegex) normalized["IsRegex"] = true;
        else normalized.Remove("IsRegex");

        string normLang = string.IsNullOrWhiteSpace(language) || string.Equals(language.Trim(), "all", StringComparison.OrdinalIgnoreCase)
            ? ""
            : ScriptDetector.NormalizeTag(language);
        if (normLang.Length == 0) normalized.Remove("Language");
        else normalized["Language"] = normLang;

        return true;
    }

    private sealed class RuleKeyComparer : IEqualityComparer<(string Match, string Replace, string Lang, bool IsRegex)>
    {
        public static readonly RuleKeyComparer Instance = new();

        public bool Equals((string Match, string Replace, string Lang, bool IsRegex) x, (string Match, string Replace, string Lang, bool IsRegex) y) =>
            string.Equals(x.Match, y.Match, StringComparison.Ordinal)
            && string.Equals(x.Replace, y.Replace, StringComparison.Ordinal)
            && string.Equals(x.Lang, y.Lang, StringComparison.OrdinalIgnoreCase)
            && x.IsRegex == y.IsRegex;

        public int GetHashCode((string Match, string Replace, string Lang, bool IsRegex) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.Match),
                StringComparer.Ordinal.GetHashCode(obj.Replace),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Lang),
                obj.IsRegex);
    }

    public static (List<JsonObject> Added, int InvalidCount) Merge(
        IReadOnlyList<JsonObject> existing,
        JsonArray incoming,
        string? defaultLanguage = null)
    {
        var added = new List<JsonObject>();
        int invalid = 0;
        string fallbackLang = string.IsNullOrWhiteSpace(defaultLanguage)
                              || string.Equals(defaultLanguage.Trim(), "all", StringComparison.OrdinalIgnoreCase)
                              || defaultLanguage == "*"
            ? ""
            : ScriptDetector.NormalizeTag(defaultLanguage);

        var seen = new HashSet<(string Match, string Replace, string Lang, bool IsRegex)>(existing.Count + incoming.Count, RuleKeyComparer.Instance);
        foreach (var x in existing)
            seen.Add((SafeString(x, "Match"), SafeString(x, "Replace"), SafeLanguage(x), SafeBool(x, "IsRegex", false)));

        foreach (var node in incoming)
        {
            if (node is not JsonObject raw || !TryValidateRule(raw, out var normalized) || normalized is null)
            {
                invalid++;
                continue;
            }

            if (SafeLanguage(normalized).Length == 0 && fallbackLang.Length > 0)
                normalized["Language"] = fallbackLang;

            var key = (SafeString(normalized, "Match"), SafeString(normalized, "Replace"), SafeLanguage(normalized), SafeBool(normalized, "IsRegex", false));
            if (seen.Add(key))
                added.Add(normalized);
        }

        return (added, invalid);
    }

    private static bool TryOptionalString(JsonNode? node, string fallback, out string value)
    {
        if (node is null)
        {
            value = fallback;
            return true;
        }
        if (node is JsonValue v && v.TryGetValue<string>(out string? s))
        {
            value = s;
            return true;
        }
        value = fallback;
        return false;
    }

    private static bool TryOptionalBool(JsonNode? node, bool fallback, out bool value)
    {
        if (node is null)
        {
            value = fallback;
            return true;
        }
        if (node is JsonValue v && v.TryGetValue<bool>(out bool b))
        {
            value = b;
            return true;
        }
        value = fallback;
        return false;
    }
}
