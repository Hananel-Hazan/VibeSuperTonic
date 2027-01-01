using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui.Views.Pronunciations;

/// <summary>
/// Pure import/export serialization, bounded reading, and status-formatting helpers
/// for <see cref="PronunciationsTab"/>.
/// </summary>
internal static class PronunciationsIoHelper
{
    public static async Task<(string? Text, string? Error)> ReadBoundedStreamTextAsync(
        Stream stream,
        string displayName,
        long maxBytes,
        Func<bool> isCurrent)
    {
        if (stream.CanSeek && stream.Length > maxBytes)
            return (null, $"{displayName} could not be read: file is larger than {maxBytes / (1024 * 1024)} MB.");

        using var bounded = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            total += read;
            if (total > maxBytes)
                return (null, $"{displayName} could not be read: file is larger than {maxBytes / (1024 * 1024)} MB.");
            bounded.Write(buffer, 0, read);
        }
        if (!isCurrent()) return (null, null);

        bounded.Position = 0;
        using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string text = await reader.ReadToEndAsync();
        return isCurrent() ? (text, null) : (null, null);
    }

    public static (JsonArray? Incoming, string? Error) ParseImportedRules(string text, string displayName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(text))
                return (null, $"{displayName} has no \"Rules\" list, so nothing was imported.");
            var parsed = JsonNode.Parse(text, documentOptions: SettingsFile.Lenient) as JsonObject
                ?? throw new InvalidDataException($"{displayName} is not a JSON object.");
            var incoming = parsed["Rules"] as JsonArray;
            if (incoming is null)
                return (null, $"{displayName} has no \"Rules\" list, so nothing was imported.");
            return (incoming, null);
        }
        catch (Exception ex)
        {
            return (null, $"{displayName} could not be read: {ex.Message}");
        }
    }

    public static (string Json, int Count) BuildExportJson(bool enabledAll, IEnumerable<JsonObject> matchingRules)
    {
        var toExport = matchingRules.ToList();
        var root = new JsonObject
        {
            ["Enabled"] = JsonValue.Create(enabledAll),
            ["Rules"] = new JsonArray(toExport.Select(r => (JsonNode)r.DeepClone()).ToArray()),
        };
        return (root.ToJsonString(SettingsFile.Pretty) + "\n", toExport.Count);
    }

    public static async Task WriteExportStreamAsync(Stream stream, string json)
    {
        if (stream.CanSeek) stream.SetLength(0);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteAsync(json);
        await writer.FlushAsync();
    }

    public static string FormatImportStatus(int freshCount, int badCount, string displayName) =>
        $"imported {freshCount} rule{(freshCount == 1 ? "" : "s")} from {displayName}"
        + (badCount > 0 ? $"; skipped {badCount} invalid rule{(badCount == 1 ? "" : "s")}" : "")
        + (freshCount > 0 ? ". Not saved yet: Save keeps them, Revert drops them." : ".");

    public static string FormatLoadedStatus(int ruleCount, string path, ConfigPayload? c, bool filled) =>
        filled
            ? $"{ruleCount} rule{(ruleCount == 1 ? "" : "s")} in {path}"
              + (c is { DataDirWritable: false } ? " — this data directory is NOT writable, so a save will fail" : "")
            : $"{ruleCount} rule{(ruleCount == 1 ? "" : "s")}, and these are YOUR unsaved edits "
              + $"rather than what is in {path}. Save keeps them; Revert discards them.";

    public static string FormatSavedStatus(ConfigPayload? c) =>
        c is not null
            ? $"saved. The daemon loaded {c.RuleCount} rule{(c.RuleCount == 1 ? "" : "s")}, "
              + (c.RulesEnabled ? "applied." : "currently disabled.")
              + (c.Notes.Count > 0 ? " " + string.Join(" ", c.Notes) : "")
            : "saved.";

    public static (PronunciationsConfig Config, List<Regex?>? Compiled, string? Error) CompilePreview(
        bool enabled,
        IReadOnlyList<JsonObject> rules)
    {
        var config = new PronunciationsConfig
        {
            Enabled = enabled,
            Rules = [.. rules.Select(PronunciationsViewModel.ToRule)],
        };
        var compiled = new List<Regex?>(config.Rules.Count);
        string? firstError = null;
        foreach (var rule in config.Rules)
        {
            bool ok = PronunciationsConfig.TryCompile(rule, out var re, out var err);
            compiled.Add(ok ? re : null);
            if (!ok && err is not null && rule.Enabled && !string.IsNullOrEmpty(rule.Match) && firstError is null)
                firstError = $"invalid regex \"{rule.Match}\": {err}";
        }
        return firstError is not null ? (config, null, firstError) : (config, compiled, null);
    }
}
