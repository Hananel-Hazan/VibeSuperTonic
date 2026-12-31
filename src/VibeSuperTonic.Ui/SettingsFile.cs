using System.Text.Json;
using System.Text.Json.Nodes;
using VibeSuperTonic.Core.Settings;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Thin UI facade over <see cref="SettingsDocument"/> preserving existing
/// extension method call sites across the Avalonia tabs.
/// </summary>
internal static class SettingsFile
{
    public static readonly JsonSerializerOptions Pretty = SettingsDocument.PrettyOptions;

    public static readonly JsonDocumentOptions Lenient = SettingsDocument.LenientOptions;

    public static JsonObject Read(string path) => SettingsDocument.Read(path);

    public static void Write(string path, JsonObject root, bool stampSchema = true) =>
        SettingsDocument.Write(path, root, stampSchema);

    public static void Set(this JsonObject root, string key, JsonNode? value) =>
        SettingsDocument.Set(root, key, value);

    public static void SetVoice(this JsonObject root, string qualifiedId) =>
        SettingsDocument.SetVoice(root, qualifiedId);

    public static string? String(this JsonObject root, string key) =>
        SettingsDocument.GetString(root, key);

    public static double? Number(this JsonObject root, string key) =>
        SettingsDocument.GetNumber(root, key);

    public static bool? Bool(this JsonObject root, string key) =>
        SettingsDocument.GetBool(root, key);
}
