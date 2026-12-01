using System.Text.Json.Nodes;

namespace VibeSuperTonic.Ui;

internal static class PronunciationRuleImport
{
    public static string SafeString(JsonObject? obj, string key, string fallback = "") =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out string? s) ? s : fallback;

    public static bool SafeBool(JsonObject? obj, string key, bool fallback = true) =>
        obj?[key] is JsonValue v && v.TryGetValue<bool>(out bool b) ? b : fallback;

    public static bool TryValidateRule(JsonObject raw, out JsonObject? normalized)
    {
        normalized = null;

        if (raw["Match"] is not JsonValue mv || !mv.TryGetValue<string>(out string? match) || string.IsNullOrEmpty(match))
            return false;

        if (!TryOptionalString(raw["Replace"], "", out string replace)) return false;
        if (!TryOptionalString(raw["Notes"], "", out string notes)) return false;
        if (!TryOptionalBool(raw["Enabled"], true, out bool enabled)) return false;
        if (!TryOptionalBool(raw["WholeWord"], true, out bool wholeWord)) return false;
        if (!TryOptionalBool(raw["CaseSensitive"], true, out bool caseSensitive)) return false;

        normalized = (JsonObject)raw.DeepClone();
        normalized["Match"] = match;
        if (normalized["Replace"] is null) normalized["Replace"] = replace;
        if (normalized["Notes"] is null) normalized["Notes"] = notes;
        if (normalized["Enabled"] is null) normalized["Enabled"] = enabled;
        if (normalized["WholeWord"] is null) normalized["WholeWord"] = wholeWord;
        if (normalized["CaseSensitive"] is null) normalized["CaseSensitive"] = caseSensitive;
        return true;
    }

    public static (List<JsonObject> Added, int InvalidCount) Merge(
        IReadOnlyList<JsonObject> existing,
        JsonArray incoming)
    {
        var added = new List<JsonObject>();
        int invalid = 0;

        foreach (var node in incoming)
        {
            if (node is not JsonObject raw || !TryValidateRule(raw, out var normalized) || normalized is null)
            {
                invalid++;
                continue;
            }

            string match = SafeString(normalized, "Match");
            string replace = SafeString(normalized, "Replace");
            bool dup = existing.Concat(added).Any(x =>
                SafeString(x, "Match") == match && SafeString(x, "Replace") == replace);

            if (!dup) added.Add(normalized);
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
