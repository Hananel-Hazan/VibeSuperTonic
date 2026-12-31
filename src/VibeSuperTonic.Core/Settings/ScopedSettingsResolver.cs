using System.Text.Json.Nodes;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Core.Settings;

/// <summary>
/// Unified scoped settings resolution shared by Linux and Windows hosts:
/// <c>Global -&gt; PerEngine[engine] -&gt; PerVoice[qualifiedKey | bareForSupertonic]</c>,
/// filtering scoped keys through <see cref="SettingsScope.IsScoped"/> and
/// <see cref="SettingsScope.AppliesTo"/>.
/// </summary>
public static class ScopedSettingsResolver
{
    /// <summary>
    /// Resolve effective settings for <paramref name="voice"/> from <paramref name="root"/>.
    /// When <paramref name="voice"/> is unqualified, <paramref name="bareResolver"/> (if supplied)
    /// determines the engine; otherwise unqualified bare IDs resolve to <see cref="VoiceEngine.Supertonic"/>.
    /// </summary>
    public static JsonObject ResolveFor(
        JsonObject root,
        string? voice,
        Func<string, VoiceEngine?>? bareResolver = null)
    {
        ArgumentNullException.ThrowIfNull(root);

        var merged = CloneTopLevel(root);
        if (string.IsNullOrWhiteSpace(voice))
            return merged;

        var parsed = VoiceId.Parse(voice);
        VoiceEngine engine = parsed.Engine != VoiceEngine.Unspecified
            ? parsed.Engine
            : (bareResolver?.Invoke(parsed.Bare) ?? VoiceEngine.Supertonic);

        var descriptor = EngineCapabilities.ForOrNull(engine);
        if (descriptor is null)
            return merged;

        string engineKey = descriptor.Key;
        Overlay(merged, FindSectionCaseInsensitive(root, SettingsScope.PerEngine, engineKey), engineKey);

        string canonicalVoiceKey = SettingsScope.KeyFor(new VoiceId(engine, parsed.Bare, parsed.Speaker));
        string qualifiedVoiceKey = VoiceId.For(engine, parsed.Bare).ToString();

        JsonObject? voiceSection =
            FindSectionCaseInsensitive(root, SettingsScope.PerVoice, canonicalVoiceKey)
            ?? FindSectionCaseInsensitive(root, SettingsScope.PerVoice, qualifiedVoiceKey)
            ?? (descriptor.BareSettingsKey
                ? FindSectionCaseInsensitive(root, SettingsScope.PerVoice, parsed.Bare)
                : null);

        Overlay(merged, voiceSection, engineKey);
        return merged;
    }

    private static JsonObject CloneTopLevel(JsonObject root)
    {
        var copy = new JsonObject();
        foreach (var (name, value) in root)
        {
            if (string.Equals(name, SettingsScope.PerVoice, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, SettingsScope.PerEngine, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            copy[name] = value?.DeepClone();
        }
        return copy;
    }

    private static JsonObject? FindSectionCaseInsensitive(JsonObject root, string section, string name)
    {
        if (root.TryGetPropertyValue(section, out var exactSec) && exactSec is JsonObject secObj)
            return FindEntryCaseInsensitive(secObj, name);

        foreach (var (k, v) in root)
        {
            if (string.Equals(k, section, StringComparison.OrdinalIgnoreCase) && v is JsonObject obj)
                return FindEntryCaseInsensitive(obj, name);
        }

        return null;
    }

    private static JsonObject? FindEntryCaseInsensitive(JsonObject sections, string name)
    {
        if (sections.TryGetPropertyValue(name, out var exact) && exact is JsonObject exactObj)
            return exactObj;

        foreach (var (k, v) in sections)
        {
            if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase) && v is JsonObject obj)
                return obj;
        }

        return null;
    }

    private static void Overlay(JsonObject target, JsonObject? source, string engineKey)
    {
        if (source is null) return;
        foreach (var (name, value) in source)
        {
            string? canonicalKey = CanonicalScopedKey(name);
            if (canonicalKey is null) continue;
            if (!SettingsScope.AppliesTo(canonicalKey, engineKey)) continue;
            RemoveCaseInsensitive(target, canonicalKey);
            target[canonicalKey] = value?.DeepClone();
        }
    }

    private static void RemoveCaseInsensitive(JsonObject obj, string key)
    {
        List<string>? toRemove = null;
        foreach (var (k, _) in obj)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                (toRemove ??= new List<string>(1)).Add(k);
        }

        if (toRemove is null) return;
        foreach (string k in toRemove)
            obj.Remove(k);
    }

    private static string? CanonicalScopedKey(string name)
    {
        foreach (string key in SettingsScope.Keys)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return key;
        }
        return null;
    }
}
