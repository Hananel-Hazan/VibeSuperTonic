using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Ui.Tests;

/// <summary>
/// Headless Avalonia UI tests for Batch 3 controls:
/// VoicesTab Language Voices (#97), TuneTab Pitch &amp; Silence trims (#84),
/// and PronunciationsTab per-language rules, filter, preview &amp; export/import (#99).
/// </summary>
public sealed class Batch3UiTests
{
    private static VoicesPayload MultilingualVoicesPayload() => new(
        [
            TestHelpers.MakeVoice("supertonic", "supertonic", "Supertonic", isDefault: true, language: "en", sampleRate: 44100, speakers: 2, speakerNames: ["M1", "F2"]),
            TestHelpers.MakeVoice("piper:ru_RU-irina-medium", "piper", "irina-medium", languageCode: "ru_RU", language: "ru_RU", quality: "medium"),
        ],
        [],
        "/tmp/store",
        "rev-1",
        null);

    [AvaloniaFact]
    public async Task VoicesTab_LanguageVoices_and_AutoDetectLanguage_round_trip_through_settings_json()
    {
        using var tmp = new TempDirectory();
        string settingsPath = tmp.File("settings.json");
        var sent = new List<Request>();
        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Voices => new Response { Ok = true, Voices = MultilingualVoicesPayload() },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            _ => new Response { Ok = true },
        }, sent);

        var tab = new VoicesTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var autoDetect = TestHelpers.GetPrivateField<CheckBox>(tab, "_autoDetectLanguage");
        var cyrlBox = TestHelpers.GetPrivateField<ComboBox>(tab, "_cyrlLanguage");
        var mapLang = TestHelpers.GetPrivateField<ComboBox>(tab, "_mapLanguage");
        var mapVoice = TestHelpers.GetPrivateField<ComboBox>(tab, "_mapVoice");

        autoDetect.IsChecked = true;
        await TestHelpers.FlushAsync();

        var cyrlRows = (IReadOnlyList<PickerRow>)cyrlBox.ItemsSource!;
        cyrlBox.SelectedItem = cyrlRows.First(r => r.Value == "uk");
        await TestHelpers.FlushAsync();

        var langRows = (IReadOnlyList<PickerRow>)mapLang.ItemsSource!;
        mapLang.SelectedItem = langRows.First(r => r.Value == "ru");
        var voiceRows = (IReadOnlyList<PickerRow>)mapVoice.ItemsSource!;
        mapVoice.SelectedItem = voiceRows.First(r => r.Value == "piper:ru_RU-irina-medium");

        TestHelpers.Click(TestHelpers.FindButton(tab, "Assign voice"));
        await TestHelpers.FlushAsync();

        var saved = SettingsFile.Read(settingsPath);
        Assert.Equal(VibeSuperTonic.Core.Settings.SettingsSchema.CurrentSchemaVersion, (int)saved["SchemaVersion"]!);
        Assert.True(saved.Bool("AutoDetectLanguage"));
        Assert.Equal("uk", saved["ScriptLanguages"]!["Cyrl"]!.ToString());
        Assert.Equal("piper:ru_RU-irina-medium", saved["LanguageVoices"]!["ru"]!.ToString());
        Assert.Contains(sent, r => r.Verb == RequestVerb.Reload);

        // Clear mapping removes LanguageVoices when empty.
        TestHelpers.Click(TestHelpers.FindButton(tab, "Clear mapping"));
        await TestHelpers.FlushAsync();

        var afterClear = SettingsFile.Read(settingsPath);
        Assert.Null(afterClear["LanguageVoices"]);
    }

    [AvaloniaFact]
    public async Task TuneTab_PitchSlider_and_silence_checkboxes_persist_cleanly_without_polluting_untouched_scopes()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");
        SettingsFile.Write(path, new JsonObject());

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            RequestVerb.Voices => new Response { Ok = true, Voices = MultilingualVoicesPayload() },
            _ => new Response { Ok = true },
        });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        // Saving a per-voice override for TotalStep alone must NOT write untouched TrimChunkEdges/TrimLeadingSilence.
        var scope = TestHelpers.GetPrivateField<ComboBox>(tab, "_scope");
        scope.SelectedIndex = 2; // Voice scope (M1)
        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        fields["TotalStep"].Text = "10";

        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();

        var voiceSaved = SettingsFile.Read(path);
        var m1 = (JsonObject)voiceSaved["PerVoice"]!["M1"]!;
        Assert.Equal(10, (int)m1["TotalStep"]!);
        Assert.Null(m1["TrimChunkEdges"]);
        Assert.Null(m1["TrimLeadingSilence"]);

        // Now switch to All voices, adjust _pitchSlider and toggle TrimLeadingSilence.
        scope.SelectedIndex = 0;
        await TestHelpers.FlushAsync();

        var pitchSlider = TestHelpers.GetPrivateField<Slider>(tab, "_pitchSlider");
        var trimLead = TestHelpers.GetPrivateField<CheckBox>(tab, "_trimLeadingSilence");
        pitchSlider.Value = 2.5;
        trimLead.IsChecked = true;
        Assert.Equal("2.5", fields["PitchSemitones"].Text);

        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();

        var globalSaved = SettingsFile.Read(path);
        Assert.Equal(2.5, globalSaved.Number("PitchSemitones")!.Value, 3);
        Assert.True(globalSaved.Bool("TrimLeadingSilence"));
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_per_language_filter_preview_and_export_round_trip()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("pronunciations.json");
        File.WriteAllText(path, """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Language": "en", "Notes": "" },
                { "Enabled": true, "Match": "kg", "Replace": "Kilogramm", "WholeWord": true, "CaseSensitive": true, "Language": "de", "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb == RequestVerb.Config
            ? new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) }
            : new Response { Ok = true });

        var tab = new PronunciationsTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var edits = TestHelpers.GetPrivateField<PendingEdits>(tab, "_edits");
        Assert.False(edits.Touched);

        var preview = TestHelpers.GetPrivateField<TextBlock>(tab, "_preview");
        var previewLang = TestHelpers.GetPrivateField<ComboBox>(tab, "_previewLanguage");
        var langRows = (IReadOnlyList<PickerRow>)previewLang.ItemsSource!;

        previewLang.SelectedItem = langRows.First(r => r.Value == "en");
        await TestHelpers.FlushAsync();
        Assert.Contains("40 kilograms", preview.Text);

        previewLang.SelectedItem = langRows.First(r => r.Value == "de");
        await TestHelpers.FlushAsync();
        Assert.Contains("40 Kilogramm", preview.Text);

        // Filter list to German ("de") and verify Export exports only the German rule.
        var filterBox = TestHelpers.GetPrivateField<ComboBox>(tab, "_languageFilter");
        var filterRows = (IReadOnlyList<PickerRow>)filterBox.ItemsSource!;
        filterBox.SelectedItem = filterRows.First(r => r.Value == "de");
        await TestHelpers.FlushAsync();

        var list = TestHelpers.GetPrivateField<ListBox>(tab, "_list");
        Assert.Equal(1, list.ItemCount);

        using var exported = new MemoryStream();
        await tab.ExportToStreamAsync(exported, "de-rules.json");
        string exportedJson = Encoding.UTF8.GetString(exported.ToArray());
        var exportedRoot = (JsonObject)JsonNode.Parse(exportedJson)!;
        var exportedRules = (JsonArray)exportedRoot["Rules"]!;
        var singleRule = (JsonObject)Assert.Single(exportedRules)!;
        Assert.Equal("Kilogramm", singleRule["Replace"]!.ToString());
        Assert.Equal("de", singleRule["Language"]!.ToString());
    }
}
