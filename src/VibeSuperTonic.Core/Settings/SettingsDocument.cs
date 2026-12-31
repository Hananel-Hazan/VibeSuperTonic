using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using VibeSuperTonic.Core.IO;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Core.Settings;

/// <summary>
/// Crash-safe, lenient JSON reader/writer and canonical voice-key helpers for
/// <c>settings.json</c>, shared across Linux UI, Linux Daemon, Windows Engine,
/// and Windows Launcher.
/// </summary>
public static class SettingsDocument
{
    private static readonly object WriteGate = new();

    public static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
    };

    public static readonly JsonDocumentOptions LenientOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Read <paramref name="path"/> into a mutable <see cref="JsonObject"/>, or return an empty
    /// <see cref="JsonObject"/> when the file does not exist or is whitespace. Throws
    /// <see cref="InvalidDataException"/> if the root JSON value is not an object, and
    /// <see cref="JsonException"/> on malformed JSON so callers never overwrite damaged settings.
    /// </summary>
    public static JsonObject Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path)) return new JsonObject();

        string text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();

        return JsonNode.Parse(text, documentOptions: LenientOptions) as JsonObject
               ?? throw new InvalidDataException($"{path} is not a JSON object.");
    }

    /// <summary>
    /// Parse <paramref name="json"/> leniently into a <see cref="JsonObject"/>.
    /// </summary>
    public static JsonObject Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        return JsonNode.Parse(json, documentOptions: LenientOptions) as JsonObject
               ?? throw new InvalidDataException("settings JSON root is not a JSON object.");
    }

    /// <summary>
    /// Atomically write <paramref name="root"/> to <paramref name="path"/> with pretty indentation
    /// and a trailing newline, stamping <c>SchemaVersion = 10</c> (without downgrading higher versions)
    /// when <paramref name="stampSchema"/> is <c>true</c>.
    /// </summary>
    public static void Write(string path, JsonObject root, bool stampSchema = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(root);

        if (stampSchema)
            SettingsSchema.StampSchemaVersion(root);

        string json = root.ToJsonString(PrettyOptions) + "\n";
        lock (WriteGate)
            AtomicFile.WriteAllText(path, json);
    }

    /// <summary>
    /// Resolve the effective configured voice from <paramref name="root"/>,
    /// preferring <c>VoiceId</c> over legacy <c>DefaultVoice</c>, or <c>null</c>
    /// when neither is present/non-whitespace.
    /// </summary>
    public static string? GetEffectiveVoice(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);

        string? voiceId = GetStringCaseInsensitive(root, "VoiceId");
        if (!string.IsNullOrWhiteSpace(voiceId))
            return voiceId.Trim();

        string? defaultVoice = GetStringCaseInsensitive(root, "DefaultVoice");
        if (!string.IsNullOrWhiteSpace(defaultVoice))
            return defaultVoice.Trim();

        return null;
    }

    /// <summary>
    /// Record the chosen voice in <paramref name="root"/>: always writes <c>VoiceId</c>,
    /// and synchronises legacy <c>DefaultVoice</c> to the bare style when the voice is
    /// Supertonic (leaving <c>DefaultVoice</c> untouched for other engines so older Windows
    /// builds keep a valid Supertonic fallback).
    /// </summary>
    public static void SetVoice(JsonObject root, string qualifiedId)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(qualifiedId);

        string trimmed = qualifiedId.Trim();
        var voice = VoiceId.Parse(trimmed);
        RemoveCaseInsensitive(root, "VoiceId");
        root["VoiceId"] = trimmed;

        if (voice.Engine == VoiceEngine.Supertonic)
        {
            RemoveCaseInsensitive(root, "DefaultVoice");
            root["DefaultVoice"] = voice.Bare;
        }
    }

    private static void RemoveCaseInsensitive(JsonObject root, string key)
    {
        List<string>? toRemove = null;
        foreach (var (k, _) in root)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                (toRemove ??= new List<string>(1)).Add(k);
        }

        if (toRemove is null) return;
        foreach (string k in toRemove)
            root.Remove(k);
    }

    public static void Set(JsonObject root, string key, JsonNode? value)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (value is null) root.Remove(key);
        else root[key] = value;
    }

    public static string? GetString(JsonObject root, string key)
    {
        ArgumentNullException.ThrowIfNull(root);
        var node = root[key];
        if (node is null) return null;

        try { return node.GetValue<string>(); }
        catch (InvalidOperationException) { return null; }
    }

    public static double? GetNumber(JsonObject root, string key)
    {
        ArgumentNullException.ThrowIfNull(root);
        var node = root[key];
        if (node is null) return null;

        try
        {
            double value = node.GetValue<double>();
            return double.IsFinite(value) ? value : null;
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            return double.TryParse(node.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                   && double.IsFinite(parsed)
                ? parsed
                : null;
        }
    }

    public static bool? GetBool(JsonObject root, string key)
    {
        ArgumentNullException.ThrowIfNull(root);
        var node = root[key];
        if (node is null) return null;

        try { return node.GetValue<bool>(); }
        catch (InvalidOperationException) { return null; }
    }

    private static string? GetStringCaseInsensitive(JsonObject root, string key)
    {
        if (root.TryGetPropertyValue(key, out var exact) && exact is not null)
        {
            try { return exact.GetValue<string>(); }
            catch (InvalidOperationException) { return null; }
        }

        foreach (var (k, v) in root)
        {
            if (v is not null && string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                try { return v.GetValue<string>(); }
                catch (InvalidOperationException) { return null; }
            }
        }

        return null;
    }
}
