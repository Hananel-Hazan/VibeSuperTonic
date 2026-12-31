using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Ui.Services;

namespace VibeSuperTonic.Ui.Views.Voices;

/// <summary>
/// Multilingual script-routing and per-language voice mapping panel for <see cref="VoicesTab"/>.
/// </summary>
internal sealed class LanguageRoutingPanel : UserControl
{
    public static readonly PickerRow[] CyrlScriptOptions =
    [
        new("", "Auto (Russian / Ukrainian)"),
        new("ru", "Russian (ru)"),
        new("uk", "Ukrainian (uk)"),
        new("bg", "Bulgarian (bg)"),
    ];

    public static readonly PickerRow[] HaniScriptOptions =
    [
        new("", "Chinese (zh)"),
        new("ja", "Japanese (ja)"),
    ];

    private readonly DaemonClient _client;
    private readonly CheckBox _autoDetectLanguage;
    private readonly ComboBox _cyrlLanguage;
    private readonly ComboBox _haniLanguage;
    private readonly ComboBox _mapLanguage;
    private readonly ComboBox _mapVoice;
    private readonly StackPanel _languageMappings;

    public LanguageRoutingPanel(
        DaemonClient client,
        CheckBox autoDetectLanguage,
        ComboBox cyrlLanguage,
        ComboBox haniLanguage,
        ComboBox mapLanguage,
        ComboBox mapVoice,
        StackPanel languageMappings,
        Func<Task> onSaveRouting,
        Func<Task> onAssignVoice)
    {
        _client = client;
        _autoDetectLanguage = autoDetectLanguage;
        _cyrlLanguage = cyrlLanguage;
        _haniLanguage = haniLanguage;
        _mapLanguage = mapLanguage;
        _mapVoice = mapVoice;
        _languageMappings = languageMappings;

        AutomationProperties.SetName(_autoDetectLanguage, "Automatically switch voice by script");
        AutomationProperties.SetName(_cyrlLanguage, "Cyrillic script default language");
        AutomationProperties.SetName(_haniLanguage, "CJK Han script default language");
        AutomationProperties.SetName(_mapLanguage, "Language for voice mapping");
        AutomationProperties.SetName(_mapVoice, "Installed voice for language mapping");

        ConfigurePickerEllipsis(_cyrlLanguage);
        ConfigurePickerEllipsis(_haniLanguage);
        ConfigurePickerEllipsis(_mapLanguage);
        ConfigurePickerEllipsis(_mapVoice);

        _cyrlLanguage.ItemsSource = CyrlScriptOptions;
        _cyrlLanguage.SelectedIndex = 0;
        _haniLanguage.ItemsSource = HaniScriptOptions;
        _haniLanguage.SelectedIndex = 0;
        _mapLanguage.ItemsSource = ScriptDetector.Languages
            .Select(l => new PickerRow(l.Code, $"{l.DisplayName} ({l.Code})"))
            .ToList();
        _mapLanguage.SelectedIndex = 0;

        var assignVoice = new Button { Content = "Assign voice", Margin = new Thickness(0, 0, 8, 4) };
        assignVoice.Click += async (_, _) => await onAssignVoice();

        var cyrlLabel = new TextBlock { Text = "Cyrillic:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 4) };
        var haniLabel = new TextBlock { Text = "CJK Han:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 4) };
        _cyrlLanguage.Margin = new Thickness(0, 0, 8, 4);
        _haniLanguage.Margin = new Thickness(0, 0, 8, 4);
        _mapLanguage.Margin = new Thickness(0, 0, 8, 4);
        _mapVoice.Margin = new Thickness(0, 0, 8, 4);

        Content = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 12, 0, 0),
            Children =
            {
                new TextBlock { Text = "LANGUAGE VOICES", FontWeight = FontWeight.Bold },
                Controls.Ui.Label("Route each script in multilingual text to its own installed voice (saved to data/settings.json)."),
                _autoDetectLanguage,
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { cyrlLabel, _cyrlLanguage, haniLabel, _haniLanguage },
                },
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { _mapLanguage, _mapVoice, assignVoice },
                },
                _languageMappings,
            },
        };
    }

    public void ApplyLoadedSettings(
        VoicesPayload? payload,
        JsonObject root,
        Func<bool> getLoading,
        Action<bool> setLoading,
        Func<string, Task> onClearLanguageVoice)
    {
        var voiceRows = new List<PickerRow>();
        var installedBareSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasUnexpandedSupertonic = false;
        if (payload is not null)
        {
            foreach (var entry in payload.Installed)
            {
                if (EngineCapabilities.TryGet(entry.Engine, out var entryDesc)
                    && entryDesc.ExpandsStylesAsVoices
                    && entry.SpeakerNames is { Count: > 0 } styles)
                {
                    foreach (string style in styles)
                    {
                        string qualified = VoiceId.For(entryDesc.Engine, style).ToString();
                        voiceRows.Add(new PickerRow(qualified, qualified));
                        installedBareSet.Add(qualified);
                    }
                }
                else
                {
                    if (string.Equals(entry.Engine, EngineCapabilities.Supertonic.Key, StringComparison.OrdinalIgnoreCase))
                        hasUnexpandedSupertonic = true;
                    string cleanId = VoiceId.Parse(entry.Id).WithSpeaker(null).ToString();
                    voiceRows.Add(new PickerRow(entry.Id, entry.Id));
                    installedBareSet.Add(cleanId);
                    installedBareSet.Add(entry.Id);
                }
            }
        }

        string cyrl = (root[SettingsSchema.ScriptLanguagesKey] as JsonObject)?["Cyrl"]?.ToString()?.Trim() ?? "";
        string hani = (root[SettingsSchema.ScriptLanguagesKey] as JsonObject)?["Hani"]?.ToString()?.Trim() ?? "";
        if (string.Equals(hani, "zh", StringComparison.OrdinalIgnoreCase)) hani = "";

        bool wasLoading = getLoading();
        setLoading(true);
        try
        {
            string? priorVoice = (_mapVoice.SelectedItem as PickerRow)?.Value;
            _mapVoice.ItemsSource = voiceRows;
            _mapVoice.SelectedItem = voiceRows.FirstOrDefault(r => r.Value == priorVoice) ?? voiceRows.FirstOrDefault();

            _autoDetectLanguage.IsChecked = root.Bool(SettingsSchema.AutoDetectLanguageKey) ?? false;
            _cyrlLanguage.SelectedItem = CyrlScriptOptions.FirstOrDefault(r =>
                string.Equals(r.Value, cyrl, StringComparison.OrdinalIgnoreCase)) ?? CyrlScriptOptions[0];
            _haniLanguage.SelectedItem = HaniScriptOptions.FirstOrDefault(r =>
                string.Equals(r.Value, hani, StringComparison.OrdinalIgnoreCase)) ?? HaniScriptOptions[0];
        }
        finally
        {
            setLoading(wasLoading);
        }

        _languageMappings.Children.Clear();
        if (root[SettingsSchema.LanguageVoicesKey] is JsonObject mapObj && mapObj.Count > 0)
        {
            foreach (var (langKey, node) in mapObj.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                string voiceVal = node?.ToString()?.Trim() ?? "";
                if (voiceVal.Length == 0) continue;

                string checkId = VoiceId.Parse(voiceVal).WithSpeaker(null).ToString();
                bool present = installedBareSet.Count == 0
                               || installedBareSet.Contains(voiceVal)
                               || installedBareSet.Contains(checkId)
                               || (hasUnexpandedSupertonic
                                   && VoiceId.Parse(voiceVal).Engine == VoiceEngine.Supertonic
                                   && installedBareSet.Any(x => x.StartsWith("supertonic:", StringComparison.OrdinalIgnoreCase)));

                var clearBtn = new Button { Content = "Clear mapping" };
                AutomationProperties.SetName(clearBtn, $"Clear mapping for {langKey}");
                string capturedKey = langKey;
                clearBtn.Click += async (_, _) => await onClearLanguageVoice(capturedKey);

                string label = present
                    ? $"{langKey}  →  {voiceVal}"
                    : $"{langKey}  →  {voiceVal}  (not installed — falls back to default voice)";
                var mappingText = VoiceRowFactory.Cell(label, opacity: present ? 0.9 : 0.7, wrap: true);
                mappingText.Margin = new Thickness(0, 0, 8, 0);
                var mappingRow = new Grid
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ColumnDefinitions =
                    {
                        new ColumnDefinition(1, GridUnitType.Star),
                        new ColumnDefinition(GridLength.Auto),
                    },
                };
                Grid.SetColumn(mappingText, 0);
                Grid.SetColumn(clearBtn, 1);
                mappingRow.Children.Add(mappingText);
                mappingRow.Children.Add(clearBtn);
                _languageMappings.Children.Add(mappingRow);
            }
        }
    }

    private static void ConfigurePickerEllipsis(ComboBox box)
    {
        box.ItemTemplate = new FuncDataTemplate<PickerRow>((r, _) => new TextBlock
        {
            Text = r?.Label ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
    }

    public static async Task<string?> SaveRoutingAsync(string settingsPath, bool autoDetect, string cyrl, string hani)
    {
        try
        {
            await SettingsStore.UpdateAsync(settingsPath, root =>
            {
                root.Set(SettingsSchema.AutoDetectLanguageKey, JsonValue.Create(autoDetect));
                var scripts = root[SettingsSchema.ScriptLanguagesKey] as JsonObject ?? new JsonObject();
                if (cyrl.Length > 0) scripts["Cyrl"] = cyrl;
                else scripts.Remove("Cyrl");
                if (hani.Length > 0) scripts["Hani"] = hani;
                else scripts.Remove("Hani");
                root.Set(SettingsSchema.ScriptLanguagesKey, scripts.Count > 0 ? scripts : null);
                return true;
            });
            return null;
        }
        catch (Exception ex) { return $"could not write {settingsPath}: {ex.Message}"; }
    }

    public static async Task<string?> AssignLanguageVoiceAsync(string settingsPath, string lang, string voice)
    {
        try
        {
            await SettingsStore.UpdateAsync(settingsPath, root =>
            {
                var map = root[SettingsSchema.LanguageVoicesKey] as JsonObject ?? new JsonObject();
                map[lang] = voice;
                root[SettingsSchema.LanguageVoicesKey] = map;
                return true;
            });
            return null;
        }
        catch (Exception ex) { return $"could not write {settingsPath}: {ex.Message}"; }
    }

    public static async Task<string?> ClearLanguageVoiceAsync(string settingsPath, string langKey)
    {
        try
        {
            await SettingsStore.UpdateAsync(settingsPath, root =>
            {
                if (root[SettingsSchema.LanguageVoicesKey] is JsonObject map)
                {
                    map.Remove(langKey);
                    root.Set(SettingsSchema.LanguageVoicesKey, map.Count > 0 ? map : null);
                }
                return true;
            });
            return null;
        }
        catch (Exception ex) { return $"could not write {settingsPath}: {ex.Message}"; }
    }
}
