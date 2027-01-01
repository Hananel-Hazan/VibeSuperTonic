using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Ui.Services;

namespace VibeSuperTonic.Ui.ViewModels;

/// <summary>
/// ViewModel for <see cref="PronunciationsTab"/>: rule description/filtering,
/// preview compilation &amp; execution, and serialized file I/O via <see cref="SettingsStore"/>.
/// </summary>
public sealed class PronunciationsViewModel : ViewModelBase, IDisposable
{
    private readonly AsyncOperationGate _gate = new();

    public AsyncOperationGate Gate => _gate;

    public static List<PickerRow> BuildRuleLanguageRows(IEnumerable<string>? extraCodes = null)
    {
        var rows = new List<PickerRow> { new("", "All languages") };
        foreach (var l in ScriptDetector.Languages)
            rows.Add(new PickerRow(l.Code, $"{l.DisplayName} ({l.Code})"));
        if (extraCodes is not null)
        {
            foreach (string code in extraCodes)
            {
                if (code.Length > 0 && rows.All(r => !string.Equals(r.Value, code, StringComparison.OrdinalIgnoreCase)))
                    rows.Add(new PickerRow(code, code));
            }
        }
        return rows;
    }

    public static List<PickerRow> BuildFilterRows(IEnumerable<string>? extraCodes = null)
    {
        var rows = new List<PickerRow>
        {
            new("", "All rules"),
            new("*", "Universal rules only"),
        };
        foreach (var l in ScriptDetector.Languages)
            rows.Add(new PickerRow(l.Code, $"{l.DisplayName} ({l.Code})"));
        if (extraCodes is not null)
        {
            foreach (string code in extraCodes)
            {
                if (code.Length > 0 && rows.All(r => !string.Equals(r.Value, code, StringComparison.OrdinalIgnoreCase)))
                    rows.Add(new PickerRow(code, code));
            }
        }
        return rows;
    }

    public static bool MatchesFilter(JsonObject rule, string filter)
    {
        if (string.IsNullOrEmpty(filter)) return true;
        string ruleLang = PronunciationRuleImport.SafeLanguage(rule);
        if (filter == "*") return ruleLang.Length == 0;
        if (ruleLang.Length == 0) return false;
        return string.Equals(
            ScriptDetector.PrimarySubtag(ruleLang),
            ScriptDetector.PrimarySubtag(filter),
            StringComparison.OrdinalIgnoreCase);
    }

    public static string Describe(JsonObject rule)
    {
        string match = PronunciationRuleImport.SafeString(rule, "Match");
        string replace = PronunciationRuleImport.SafeString(rule, "Replace");
        string lang = PronunciationRuleImport.SafeLanguage(rule);
        bool enabled = PronunciationRuleImport.SafeBool(rule, "Enabled", true);
        bool isRegex = PronunciationRuleImport.SafeBool(rule, "IsRegex", false);

        string body = match.Length == 0 ? "(new rule)" : $"{match}  →  {replace}";
        if (isRegex && match.Length > 0) body = $"{body}  [regex]";
        if (lang.Length > 0) body = $"{body}  [{lang}]";
        return enabled ? body : $"{body}   (off)";
    }

    public static PronunciationRule ToRule(JsonObject rule) => new()
    {
        Enabled = PronunciationRuleImport.SafeBool(rule, "Enabled", true),
        Match = PronunciationRuleImport.SafeString(rule, "Match"),
        Replace = PronunciationRuleImport.SafeString(rule, "Replace"),
        WholeWord = PronunciationRuleImport.SafeBool(rule, "WholeWord", true),
        CaseSensitive = PronunciationRuleImport.SafeBool(rule, "CaseSensitive", true),
        IsRegex = PronunciationRuleImport.SafeBool(rule, "IsRegex", false),
        Language = PronunciationRuleImport.SafeLanguage(rule) is { Length: > 0 } lang ? lang : null,
        Notes = PronunciationRuleImport.SafeString(rule, "Notes"),
    };

    public static async Task<TextCleanupOptions?> LoadTextCleanupFromSiblingSettingsAsync(
        string pronunciationsPath,
        CancellationToken ct = default)
    {
        try
        {
            string? dir = Path.GetDirectoryName(pronunciationsPath);
            if (string.IsNullOrEmpty(dir)) return null;
            string settingsPath = Path.Combine(dir, "settings.json");
            if (!File.Exists(settingsPath)) return null;
            var root = await SettingsStore.ReadAsync(settingsPath, ct).ConfigureAwait(false);
            if (root[SettingsSchema.TextCleanupKey] is not JsonObject tc) return null;
            return new TextCleanupOptions
            {
                Enabled = tc.Bool("Enabled") ?? true,
                CodeBlocks = tc.String("CodeBlocks") ?? "label",
                CodeBlockLabel = tc.String("CodeBlockLabel") ?? "code block",
                TimestampsAndQuotes = tc.Bool("TimestampsAndQuotes") ?? false,
                Markdown = tc.Bool("Markdown") ?? true,
                Urls = tc.String("Urls") ?? "label",
                UrlLabel = tc.String("UrlLabel") ?? "URL link",
                Emails = tc.String("Emails") ?? "label",
                EmailLabel = tc.String("EmailLabel") ?? "email address",
                Dividers = tc.Bool("Dividers") ?? true,
                HashesAndPaths = tc.String("HashesAndPaths") ?? "short",
                UuidLabel = tc.String("UuidLabel") ?? "ID",
                HashLabel = tc.String("HashLabel") ?? "hash",
                Citations = tc.Bool("Citations") ?? false,
                EmojisAndLigatures = tc.Bool("EmojisAndLigatures") ?? true,
                SplitIdentifiers = tc.Bool("SplitIdentifiers") ?? false,
            };
        }
        catch
        {
            return null;
        }
    }

    public static string ComputePreview(
        PronunciationsConfig config,
        IReadOnlyList<Regex?> compiledRules,
        string sampleText,
        string? previewLang,
        TextCleanupOptions? textCleanup)
    {
        string cleaned = textCleanup is { Enabled: true }
            ? SpeechTextCleaner.Clean(sampleText, textCleanup, out _)
            : sampleText;
        var ruleErrors = new List<string>();
        string after = config.Apply(cleaned, compiledRules, previewLang, out _, ruleErrors);
        string body = sampleText == after ? "no rule changes this text." : after;
        return ruleErrors.Count > 0 ? $"{body}\n({string.Join(" ", ruleErrors)})" : body;
    }

    public void Dispose() => _gate.Dispose();
}
