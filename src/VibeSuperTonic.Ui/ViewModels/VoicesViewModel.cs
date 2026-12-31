using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Ui.Services;

namespace VibeSuperTonic.Ui.ViewModels;

/// <summary>
/// Virtualized item union for <see cref="VoicesTab"/> available voice list.
/// </summary>
public sealed record AvailableListItem(bool IsHeader, string? EngineKey, int GroupCount, VoiceEntry? Voice)
{
    public static AvailableListItem Header(string engineKey, int count) =>
        new(true, engineKey, count, null);

    public static AvailableListItem Entry(VoiceEntry voice) =>
        new(false, voice.Engine, 0, voice);
}

/// <summary>
/// ViewModel for <see cref="VoicesTab"/> handling engine/language/quality filtering,
/// sample language resolution, and measurement badge coordination.
/// </summary>
public sealed class VoicesViewModel : ViewModelBase, IDisposable
{
    private static readonly string[] BlueTtsSupportedLanguagePrefixes =
    [
        "English",
        "Hebrew",
        "Spanish",
        "Italian",
        "German",
        "Russian",
    ];

    public VoicesViewModel(DaemonClient client)
    {
        Client = client;
        Store = DaemonStateStore.For(client);
        Measurements = MeasurementCoordinator.For(client);
    }

    public DaemonClient Client { get; }
    public DaemonStateStore Store { get; }
    public MeasurementCoordinator Measurements { get; }
    public AsyncOperationGate Gate { get; } = new();

    public static int EngineOrder(string engineKey)
    {
        for (int i = 0; i < EngineCapabilities.All.Count; i++)
            if (string.Equals(EngineCapabilities.All[i].Key, engineKey, StringComparison.OrdinalIgnoreCase))
                return i;
        return EngineCapabilities.All.Count;
    }

    public static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / (1024 * 1024)} MB"
            : $"{Math.Max(1, (bytes + 512) / 1024)} KB";

    public static bool MatchesLanguageFilter(VoiceEntry v, string selectedLanguage)
    {
        if (selectedLanguage == "all languages") return true;
        if (string.Equals(v.Language, selectedLanguage, StringComparison.CurrentCultureIgnoreCase))
            return true;
        if (string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase)
            && (v.Language ?? "").StartsWith("Multilingual", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string prefix in BlueTtsSupportedLanguagePrefixes)
            {
                if (selectedLanguage.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                    || selectedLanguage.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase)
                    || selectedLanguage.StartsWith(prefix + "(", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        if (string.Equals(v.Engine, EngineCapabilities.Supertonic.Key, StringComparison.OrdinalIgnoreCase)
            && (v.Language ?? "").StartsWith("Multilingual", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var lang in SupertonicLanguages.All)
            {
                if (selectedLanguage.Equals(lang.DisplayName, StringComparison.OrdinalIgnoreCase)
                    || selectedLanguage.StartsWith(lang.DisplayName + " ", StringComparison.OrdinalIgnoreCase)
                    || selectedLanguage.StartsWith(lang.DisplayName + "(", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public static List<AvailableListItem> BuildAvailableItems(
        VoicesPayload payload,
        string search,
        string engineFilter,
        string language,
        string quality)
    {
        var shown = payload.Available.Where(v =>
            (engineFilter == "all engines" || string.Equals(v.Engine, engineFilter, StringComparison.OrdinalIgnoreCase)) &&
            MatchesLanguageFilter(v, language) &&
            (quality == "any tier" || string.Equals(v.Quality, quality, StringComparison.OrdinalIgnoreCase)) &&
            (search.Length == 0
             || v.Id.Contains(search, StringComparison.OrdinalIgnoreCase)
             || (v.Name ?? "").Contains(search, StringComparison.OrdinalIgnoreCase)
             || (v.Language ?? "").Contains(search, StringComparison.OrdinalIgnoreCase)
             || (v.Engine ?? "").Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();

        var groups = shown
            .GroupBy(v => v.Engine ?? "piper", StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => EngineOrder(g.Key))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var items = new List<AvailableListItem>();
        foreach (var group in groups)
        {
            if (groups.Count > 1)
                items.Add(AvailableListItem.Header(group.Key, group.Count()));
            foreach (var v in group)
                items.Add(AvailableListItem.Entry(v));
        }

        return items;
    }

    public static string? SampleLanguage(VoiceEntry v)
    {
        string? lang = v.LanguageCode;
        if (string.IsNullOrWhiteSpace(lang))
        {
            if (string.Equals(v.Engine, EngineCapabilities.BlueTts.Key, StringComparison.OrdinalIgnoreCase))
                lang = "he";
            else if (string.Equals(v.Engine, EngineCapabilities.Phonon.Key, StringComparison.OrdinalIgnoreCase))
                lang = "en";
            else if (string.Equals(v.Engine, EngineCapabilities.Kokoro.Key, StringComparison.OrdinalIgnoreCase))
            {
                string bare = VoiceId.Parse(v.Id).Bare;
                lang = bare.Length > 0 ? char.ToLowerInvariant(bare[0]) switch
                {
                    'a' => "en-US",
                    'b' => "en-GB",
                    'e' => "es",
                    'f' => "fr",
                    'h' => "hi",
                    'i' => "it",
                    'j' => "ja",
                    'p' => "pt",
                    'z' => "zh",
                    _ => "en-US",
                } : "en-US";
            }
            else if (string.Equals(v.Engine, EngineCapabilities.Piper.Key, StringComparison.OrdinalIgnoreCase))
            {
                string bare = VoiceId.Parse(v.Id).Bare;
                int dash = bare.IndexOf('-');
                if (dash > 0) lang = bare[..dash];
            }
        }
        return lang;
    }

    public void Dispose() => Gate.Dispose();
}
