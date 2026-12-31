using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Ui;

/// <summary>
/// The rewrite table applied to every fragment before it reaches the model.
///
/// <para><b>The preview runs the product's own code.</b> Rules are compiled with
/// <see cref="PronunciationsConfig.Compile"/> and applied with
/// <see cref="PronunciationsConfig.Apply"/> — the same methods the daemon calls
/// — so the sample cannot disagree with what will be spoken. That is the reason
/// these types live in Core rather than once here and once there, and it is the
/// mistake the Windows side made and then fixed.</para>
///
/// <para>Each rule keeps the JSON object it was read from and only the fields
/// this editor owns are written back, so a key from a later release survives a
/// save here — the same discipline as <see cref="SettingsFile"/>, for the same
/// reason: the file crosses platforms.</para>
/// </summary>
public sealed class PronunciationsTab : UserControl
{
    private const long MaxImportBytes = 2 * 1024 * 1024;

    private readonly DaemonClient _client;

    private readonly ListBox _list = new() { Height = 220 };
    private readonly ComboBox _languageFilter = new() { Width = 220 };
    private readonly CheckBox _enabledAll = new() { Content = "Apply pronunciation rules" };
    private readonly TextBox _match = new();
    private readonly TextBox _replace = new();
    private readonly TextBox _notes = new();
    private readonly ComboBox _ruleLanguage = new() { Width = 220 };
    private readonly CheckBox _wholeWord = new() { Content = "Whole word" };
    private readonly CheckBox _caseSensitive = new() { Content = "Case sensitive" };
    private readonly CheckBox _ruleEnabled = new() { Content = "Enabled" };

    private readonly TextBox _sample = new()
    {
        Text = "Dr. Tcl weighs 40 kg, i.e. not much.",
        AcceptsReturn = true,
        Height = 60,
    };
    private readonly ComboBox _previewLanguage = new() { Width = 220 };

    private readonly TextBlock _preview = Ui.Body();
    private readonly TextBlock _status = Ui.Label("");

    private readonly List<JsonObject> _rules = [];
    private readonly List<int> _visibleRuleIndices = [];
    private readonly ObservableCollection<string> _listLabels = new();

    /// <summary>
    /// Whether a reload may replace these rules.
    ///
    /// <para><b>This tab re-reads on every visit, and a tab switch IS a
    /// visit.</b> So writing three rules, glancing at the Voices tab and coming
    /// back used to discard all three — no warning, no dialog, and nothing a
    /// user would connect to the thing they did. It is the same defect as the
    /// Tune tab's reverting rate, in the one tab that was never given the
    /// guard.</para>
    /// </summary>
    private readonly PendingEdits _edits = new();
    private JsonObject _root = new();
    private string? _path;
    private TextCleanupOptions? _textCleanup;
    private int _selectedIndex = -1;
    private int _refreshSeq;
    private int _pendingForceSeq;
    private int _statusSeq;
    private bool _loading;
    private bool _rebuilding;
    private PronunciationsConfig? _cachedPreviewConfig;
    private List<Regex?>? _cachedCompiledRules;
    private string? _cachedCompileError;
    private bool _previewDirty = true;

    public PronunciationsTab(DaemonClient client)
    {
        _client = client;

        _list.ItemsSource = _listLabels;
        _list.SelectionChanged += (_, _) =>
        {
            if (_rebuilding) return;
            int outgoingRule = _selectedIndex;
            int nextRule = RuleIndexFromVisible(_list.SelectedIndex);
            if (outgoingRule >= 0 && outgoingRule < _rules.Count && outgoingRule != nextRule)
            {
                WriteBack(outgoingRule);
                int outgoingVis = _visibleRuleIndices.IndexOf(outgoingRule);
                if (outgoingVis >= 0 && outgoingVis < _listLabels.Count && _listLabels[outgoingVis] != Describe(_rules[outgoingRule]))
                    Dispatcher.UIThread.Post(() => UpdateLabelAtRule(outgoingRule));
            }
            _selectedIndex = nextRule;
            ShowSelected();
        };
        AutomationProperties.SetName(_list, "Pronunciation rules");
        AutomationProperties.SetName(_languageFilter, "Filter rules by language");
        AutomationProperties.SetName(_match, "Match: the text to replace");
        AutomationProperties.SetName(_replace, "Replace with");
        AutomationProperties.SetName(_notes, "Notes");
        AutomationProperties.SetName(_ruleLanguage, "Rule language");
        AutomationProperties.SetName(_sample, "Sample text to preview the rules on");
        AutomationProperties.SetName(_previewLanguage, "Preview language");

        _languageFilter.ItemsSource = BuildFilterRows();
        _languageFilter.SelectedIndex = 0;
        _languageFilter.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            WriteBack();
            RebuildList(selectRule: _selectedIndex);
        };

        _ruleLanguage.ItemsSource = BuildRuleLanguageRows();
        _ruleLanguage.SelectedIndex = 0;
        _ruleLanguage.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            WriteBack();
            RefreshLabels();
        };

        _previewLanguage.ItemsSource = BuildRuleLanguageRows();
        _previewLanguage.SelectedIndex = 0;
        _previewLanguage.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            Preview();
        };

        foreach (var box in new[] { _match, _replace, _notes })
        {
            box.TextChanged += (_, _) => WriteBack();     // WriteBack marks the edit
            box.LostFocus += (_, _) =>
            {
                WriteBack();
                int rIdx = CurrentRuleIndex();
                if (rIdx >= 0) Dispatcher.UIThread.Post(() => UpdateLabelAtRule(rIdx));
            };
        }

        foreach (var check in new[] { _wholeWord, _caseSensitive, _ruleEnabled })
            check.IsCheckedChanged += (_, _) => { WriteBack(); RefreshLabels(); };

        _enabledAll.IsCheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _edits.Edited();
            _previewDirty = true;
            Preview();
        };
        _sample.TextChanged += (_, _) => Preview();

        var add = new Button { Content = "Add" };
        add.Click += (_, _) => Add();

        var remove = new Button { Content = "Remove" };
        remove.Click += (_, _) => Remove();

        var save = new Button { Content = "Save" };
        save.Click += async (_, _) => await SaveAsync();

        // The one button that is allowed to lose work, because it is the one
        // somebody pressed to lose it.
        var revert = new Button { Content = "Revert" };
        revert.Click += async (_, _) => await RefreshAsync(force: true);

        // Review item 99: share the rules as a file.
        var import = new Button { Content = "Import…" };
        import.Click += async (_, _) => await ImportAsync();
        var export = new Button { Content = "Export…" };
        export.Click += async (_, _) => await ExportAsync();

        Content = new ScrollViewer
        {
            Content = Ui.Page(
                Ui.Label("Saved to data/pronunciations.json and applied from the next utterance, "
                       + "never the one in flight."),
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 12,
                    Children =
                    {
                        _enabledAll,
                        new TextBlock { Text = "Show:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) },
                        _languageFilter,
                    },
                },
                _list,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { add, remove, save, revert, import, export },
                },
                Field("Match", _match, "Literal text match (special characters are matched literally, not as regular expressions); Whole word matches at word boundaries."),
                Field("Replace with", _replace, "What the model should say instead."),
                Field("Language", _ruleLanguage, "All languages by default, or limit this rule to one language."),
                Field("Notes", _notes, "For you, not for the model."),
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 16,
                    Children = { _ruleEnabled, _wholeWord, _caseSensitive },
                },
                _status,
                new Separator(),
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = "Try it", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = "Language:", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 },
                        _previewLanguage,
                    },
                },
                _sample,
                _preview),
        };

        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    private static Control Field(string label, Control field, string hint) => new StackPanel
    {
        Spacing = 2,
        Children =
        {
            new TextBlock { Text = label, Opacity = 0.7 },
            field,
            new TextBlock { Text = hint, Opacity = 0.5, FontSize = 11, TextWrapping = TextWrapping.Wrap },
        },
    };

    // ------------------------------------------------------------------ file

    public Task RefreshAsync() => RefreshAsync(force: false);

    private async Task RefreshAsync(bool force)
    {
        if (!force && _pendingForceSeq != 0) return;

        int seq = ++_refreshSeq;
        int statusSeq = ++_statusSeq;
        if (force) _pendingForceSeq = seq;

        Response? reply;
        try
        {
            reply = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
        }
        finally
        {
            if (force && _pendingForceSeq == seq) _pendingForceSeq = 0;
        }
        if (seq != _refreshSeq) return;

        ConfigPayload? c = reply is { Ok: true, Config: { } cfg } ? cfg : null;
        string path;
        if (c is { DataDir: string dir })
        {
            path = Path.Combine(dir, "pronunciations.json");
        }
        else if (force && _path is not null)
        {
            path = _path;
        }
        else
        {
            if (force || statusSeq == _statusSeq)
            {
                _statusSeq++;
                _status.Text = reply is null
                    ? "no daemon is running, so there is nothing to read or write yet."
                    : (reply.Error ?? "no daemon is running, so there is nothing to read or write yet.");
            }
            return;
        }

        JsonObject loaded;
        try { loaded = SettingsFile.Read(path); }
        catch (Exception ex)
        {
            if (force || statusSeq == _statusSeq)
            {
                _statusSeq++;
                _status.Text = $"{path} could not be read: {ex.Message}. Saving is disabled until it parses.";
            }
            _path = null;
            return;
        }

        _path = path;
        _textCleanup = LoadTextCleanupFromSiblingSettings(path);
        if (force) _edits.Discard(() => { });

        // ONLY WHEN THERE IS NOTHING TO LOSE. This runs on every visit to the
        // tab, which includes switching away and back, and it used to clear the
        // list unconditionally.
        bool filled = _edits.Load(() =>
        {
            _loading = true;
            try
            {
                _root = loaded;
                _rules.Clear();
                if (_root["Rules"] is JsonArray array)
                    foreach (var node in array)
                        if (node is JsonObject rule) _rules.Add(rule);

                _enabledAll.IsChecked = _root.Bool("Enabled") ?? true;
                EnsureLanguageOptionsForLoadedRules();
                RebuildList(selectRule: _rules.Count > 0 ? 0 : -1);
                _previewDirty = true;
            }
            finally
            {
                _loading = false;
            }
        });

        // And SAY which of the two is on screen. A tab that silently ignores the
        // file is as confusing as one that silently discards the edit.
        if (force || statusSeq == _statusSeq)
        {
            _statusSeq++;
            _status.Text = filled
                ? $"{_rules.Count} rule{(_rules.Count == 1 ? "" : "s")} in {_path}"
                  + (c is { DataDirWritable: false } ? " — this data directory is NOT writable, so a save will fail" : "")
                : $"{_rules.Count} rule{(_rules.Count == 1 ? "" : "s")}, and these are YOUR unsaved edits "
                  + $"rather than what is in {_path}. Save keeps them; Revert discards them.";
        }
        Preview();
    }

    private async Task SaveAsync()
    {
        WriteBack();
        RefreshLabels();
        int saveSeq = ++_refreshSeq;
        int statusSeq = ++_statusSeq;
        _pendingForceSeq = 0;
        if (_path is null) { _status.Text = "nothing to save to."; return; }

        _root["Enabled"] = JsonValue.Create(_enabledAll.IsChecked == true);
        _root["Rules"] = new JsonArray(_rules.Select(r => (JsonNode)r.DeepClone()).ToArray());

        try { SettingsFile.Write(_path, _root, stampSchema: false); }
        catch (Exception ex) { _status.Text = $"could not write {_path}: {ex.Message}"; return; }

        _edits.Saved();

        // The daemon reloads on mtime by itself; asking makes the answer
        // immediate and gives it somewhere to report a rule that will not
        // compile.
        _pendingForceSeq = saveSeq;
        try
        {
            await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
            if (saveSeq != _refreshSeq) return;

            var config = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
            if (saveSeq != _refreshSeq || statusSeq != _statusSeq) return;
            _status.Text = config?.Config is { } c
                ? $"saved. The daemon loaded {c.RuleCount} rule{(c.RuleCount == 1 ? "" : "s")}, "
                  + (c.RulesEnabled ? "applied." : "currently disabled.")
                  + (c.Notes.Count > 0 ? " " + string.Join(" ", c.Notes) : "")
                : "saved.";
        }
        finally
        {
            if (_pendingForceSeq == saveSeq) _pendingForceSeq = 0;
        }
    }

    // ----------------------------------------------------- import and export

    private static readonly FilePickerFileType JsonType = new("Pronunciation rules") { Patterns = ["*.json"] };

    /// <summary>Write the rules as shown on screen (saved or not) to a file of the user's choosing.</summary>
    private async Task ExportAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export pronunciation rules",
            SuggestedFileName = "pronunciations.json",
            DefaultExtension = "json",
            FileTypeChoices = [JsonType],
        });
        if (file is null) return;
        string? localPath = file.TryGetLocalPath();
        await ExportWithOpenWriteAsync(() => file.OpenWriteAsync(), localPath ?? file.Name, localPath);
    }

    internal async Task ExportWithOpenWriteAsync(Func<Task<Stream>> openWrite, string display, string? localPath = null)
    {
        int statusSeq = ++_statusSeq;
        try
        {
            if (localPath is not null
                && await SnapDocumentGrant.EnsureAccessibleAsync(localPath, write: true) is { } grantError)
            {
                if (statusSeq == _statusSeq)
                    _status.Text = $"could not export to {display}: {grantError}";
                return;
            }
            await using var stream = await openWrite();
            await ExportToStreamCoreAsync(stream, display, statusSeq);
        }
        catch (Exception ex)
        {
            if (statusSeq == _statusSeq)
                _status.Text = $"could not export to {display}: {ex.Message}";
        }
    }

    internal async Task ExportToStreamAsync(Stream stream, string displayName)
    {
        int statusSeq = ++_statusSeq;
        await ExportToStreamCoreAsync(stream, displayName, statusSeq);
    }

    private async Task ExportToStreamCoreAsync(Stream stream, string displayName, int statusSeq)
    {
        WriteBack();
        RefreshLabels();
        var toExport = RulesMatchingCurrentFilter().ToList();
        int exportedCount = toExport.Count;
        var root = new JsonObject
        {
            ["Enabled"] = JsonValue.Create(_enabledAll.IsChecked == true),
            ["Rules"] = new JsonArray(toExport.Select(r => (JsonNode)r.DeepClone()).ToArray()),
        };

        if (stream.CanSeek) stream.SetLength(0);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteAsync(root.ToJsonString(SettingsFile.Pretty) + "\n");
        await writer.FlushAsync();
        if (statusSeq != _statusSeq) return;
        _status.Text = $"exported {exportedCount} rule{(exportedCount == 1 ? "" : "s")} to {displayName}";
    }

    /// <summary>
    /// Add the rules of a file to the list. Nothing is replaced and nothing is saved:
    /// the rules arrive as unsaved edits, so Revert undoes the import and Save keeps it.
    /// A rule already in the list (same Match and Replace) is skipped.
    /// </summary>
    private async Task ImportAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import pronunciation rules",
            AllowMultiple = false,
            FileTypeFilter = [JsonType, FilePickerFileTypes.All],
        });
        if (files.Count == 0) return;

        await ImportFromFileAsync(files[0]);
    }

    internal async Task ImportFromFileAsync(IStorageFile file)
    {
        string? localPath = file.TryGetLocalPath();
        string display = localPath ?? file.Name;
        int seq = ++_refreshSeq;
        int statusSeq = ++_statusSeq;
        _pendingForceSeq = 0;
        try
        {
            if (localPath is not null
                && await SnapDocumentGrant.EnsureAccessibleAsync(localPath, write: false) is { } grantError)
            {
                if (seq == _refreshSeq && statusSeq == _statusSeq)
                    _status.Text = $"{display} could not be read: {grantError}";
                return;
            }
            await using var stream = await file.OpenReadAsync();
            if (seq != _refreshSeq) return;
            await ImportFromStreamCoreAsync(stream, display, seq);
        }
        catch (Exception ex)
        {
            if (seq == _refreshSeq && statusSeq == _statusSeq)
                _status.Text = $"{display} could not be read: {ex.Message}";
        }
    }

    internal async Task ImportFromStreamAsync(Stream stream, string displayName)
    {
        int seq = ++_refreshSeq;
        _statusSeq++;
        _pendingForceSeq = 0;
        await ImportFromStreamCoreAsync(stream, displayName, seq);
    }

    private async Task ImportFromStreamCoreAsync(Stream stream, string displayName, int seq)
    {
        if (stream.CanSeek && stream.Length > MaxImportBytes)
        {
            _status.Text = $"{displayName} could not be read: file is larger than {MaxImportBytes / (1024 * 1024)} MB.";
            return;
        }
        using var bounded = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            total += read;
            if (total > MaxImportBytes)
            {
                if (seq == _refreshSeq)
                    _status.Text = $"{displayName} could not be read: file is larger than {MaxImportBytes / (1024 * 1024)} MB.";
                return;
            }
            bounded.Write(buffer, 0, read);
        }
        if (seq != _refreshSeq) return;
        bounded.Position = 0;
        using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string text = await reader.ReadToEndAsync();
        if (seq != _refreshSeq) return;
        ImportFromJsonText(text, displayName);
    }

    internal void ImportFrom(string path)
    {
        ++_refreshSeq;
        _statusSeq++;
        _pendingForceSeq = 0;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > MaxImportBytes)
            {
                _status.Text = $"{path} could not be read: file is larger than {MaxImportBytes / (1024 * 1024)} MB.";
                return;
            }
            string text = File.ReadAllText(path);
            ImportFromJsonText(text, path);
        }
        catch (Exception ex) { _status.Text = $"{path} could not be read: {ex.Message}"; }
    }

    private void ImportFromJsonText(string text, string displayName)
    {
        ++_refreshSeq;
        _statusSeq++;
        _pendingForceSeq = 0;
        JsonArray? incoming;
        try
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                _status.Text = $"{displayName} has no \"Rules\" list, so nothing was imported.";
                return;
            }
            var parsed = JsonNode.Parse(text, documentOptions: SettingsFile.Lenient) as JsonObject
                ?? throw new InvalidDataException($"{displayName} is not a JSON object.");
            incoming = parsed["Rules"] as JsonArray;
        }
        catch (Exception ex) { _status.Text = $"{displayName} could not be read: {ex.Message}"; return; }

        if (incoming is null) { _status.Text = $"{displayName} has no \"Rules\" list, so nothing was imported."; return; }

        WriteBack();
        RefreshLabels();
        string filter = SelectedFilter();
        string? defaultLang = filter is "" or "*" ? null : filter;
        var (fresh, bad) = PronunciationRuleImport.Merge(_rules, incoming, defaultLang);

        if (fresh.Count > 0)
        {
            _edits.Edited();
            _rules.AddRange(fresh);
            _loading = true;
            try { EnsureLanguageOptionsForLoadedRules(); }
            finally { _loading = false; }
            _previewDirty = true;
            RebuildList(selectRule: _rules.Count - fresh.Count);
            Preview();
        }
        _status.Text = $"imported {fresh.Count} rule{(fresh.Count == 1 ? "" : "s")} from {displayName}"
            + (bad > 0 ? $"; skipped {bad} invalid rule{(bad == 1 ? "" : "s")}" : "")
            + (fresh.Count > 0 ? ". Not saved yet: Save keeps them, Revert drops them." : ".");
    }

    // ------------------------------------------------------------------ rules

    private static List<PickerRow> BuildRuleLanguageRows(IEnumerable<string>? extraCodes = null)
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

    private static List<PickerRow> BuildFilterRows(IEnumerable<string>? extraCodes = null)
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

    private void EnsureLanguageOptionsForLoadedRules()
    {
        var extras = _rules
            .Select(PronunciationRuleImport.SafeLanguage)
            .Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        string curFilter = SelectedFilter();
        var filterRows = BuildFilterRows(extras);
        _languageFilter.ItemsSource = filterRows;
        _languageFilter.SelectedItem = filterRows.FirstOrDefault(r =>
            string.Equals(r.Value, curFilter, StringComparison.OrdinalIgnoreCase)) ?? filterRows[0];

        string curRuleLang = (_ruleLanguage.SelectedItem as PickerRow)?.Value ?? "";
        var ruleRows = BuildRuleLanguageRows(extras);
        _ruleLanguage.ItemsSource = ruleRows;
        _ruleLanguage.SelectedItem = ruleRows.FirstOrDefault(r =>
            string.Equals(r.Value, curRuleLang, StringComparison.OrdinalIgnoreCase)) ?? ruleRows[0];

        string curPreview = (_previewLanguage.SelectedItem as PickerRow)?.Value ?? "";
        var previewRows = BuildRuleLanguageRows(extras);
        _previewLanguage.ItemsSource = previewRows;
        _previewLanguage.SelectedItem = previewRows.FirstOrDefault(r =>
            string.Equals(r.Value, curPreview, StringComparison.OrdinalIgnoreCase)) ?? previewRows[0];
    }

    private string SelectedFilter() => (_languageFilter.SelectedItem as PickerRow)?.Value ?? "";

    private bool MatchesFilter(JsonObject rule, string filter)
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

    private IEnumerable<JsonObject> RulesMatchingCurrentFilter()
    {
        string filter = SelectedFilter();
        return _rules.Where(r => MatchesFilter(r, filter));
    }

    private int RuleIndexFromVisible(int visibleIndex) =>
        visibleIndex >= 0 && visibleIndex < _visibleRuleIndices.Count
            ? _visibleRuleIndices[visibleIndex]
            : -1;

    private int CurrentRuleIndex() =>
        _selectedIndex >= 0 && _selectedIndex < _rules.Count
            ? _selectedIndex
            : RuleIndexFromVisible(_list.SelectedIndex);

    private void Add()
    {
        WriteBack();
        RefreshLabels();
        var newRule = new JsonObject
        {
            ["Enabled"] = true,
            ["Match"] = "",
            ["Replace"] = "",
            ["WholeWord"] = true,
            ["CaseSensitive"] = true,
            ["Notes"] = "",
        };
        string filter = SelectedFilter();
        if (filter.Length > 0 && filter != "*")
            newRule["Language"] = filter;

        _rules.Add(newRule);

        _edits.Edited();
        _previewDirty = true;
        RebuildList(selectRule: _rules.Count - 1);
        _match.Focus();
    }

    private void Remove()
    {
        WriteBack();
        int ruleIndex = CurrentRuleIndex();
        if (ruleIndex < 0 || ruleIndex >= _rules.Count) return;

        int visPos = _visibleRuleIndices.IndexOf(ruleIndex);
        _edits.Edited();
        _rules.RemoveAt(ruleIndex);
        _previewDirty = true;
        RebuildList(selectVisibleFallback: visPos);
        Preview();
    }

    /// <summary>Redraw the current rule's label in place without replacing ItemsSource.</summary>
    private void RefreshLabels()
    {
        if (_rebuilding) return;
        UpdateLabelAtRule(CurrentRuleIndex());
    }

    private void UpdateLabelAtRule(int ruleIdx)
    {
        if (_rebuilding) return;
        if (ruleIdx < 0 || ruleIdx >= _rules.Count) return;
        int visIdx = _visibleRuleIndices.IndexOf(ruleIdx);
        if (visIdx < 0 || visIdx >= _listLabels.Count) return;
        string label = Describe(_rules[ruleIdx]);
        if (_listLabels[visIdx] == label) return;

        // ObservableCollection Replace on a selected index clears ListBox.SelectedIndex
        // transiently; guard with _rebuilding and restore selection so we don't clear the
        // active editor boxes or disturb another selected item.
        _rebuilding = true;
        try
        {
            int selectedVis = _list.SelectedIndex;
            _listLabels[visIdx] = label;
            if (_list.SelectedIndex != selectedVis) _list.SelectedIndex = selectedVis;
            _selectedIndex = RuleIndexFromVisible(_list.SelectedIndex);
        }
        finally
        {
            _rebuilding = false;
        }
    }

    private void RebuildList(int selectRule = -1, int selectVisibleFallback = -1)
    {
        // Modifying _listLabels clears SelectedIndex during Reset, and the
        // SelectionChanged that comes with it must not be mistaken for the user
        // choosing a different rule.
        string filter = SelectedFilter();
        _rebuilding = true;
        try
        {
            _listLabels.Clear();
            _visibleRuleIndices.Clear();
            for (int i = 0; i < _rules.Count; i++)
            {
                if (!MatchesFilter(_rules[i], filter)) continue;
                _visibleRuleIndices.Add(i);
                _listLabels.Add(Describe(_rules[i]));
            }

            int targetVis = -1;
            if (selectRule >= 0)
            {
                targetVis = _visibleRuleIndices.IndexOf(selectRule);
            }
            if (targetVis < 0 && selectVisibleFallback >= 0 && _visibleRuleIndices.Count > 0)
            {
                targetVis = Math.Min(selectVisibleFallback, _visibleRuleIndices.Count - 1);
            }
            if (targetVis < 0 && selectRule >= 0 && _visibleRuleIndices.Count > 0)
            {
                targetVis = 0;
            }

            _list.SelectedIndex = targetVis;
            _selectedIndex = RuleIndexFromVisible(_list.SelectedIndex);
        }
        finally
        {
            _rebuilding = false;
        }
        ShowSelected();
    }

    private static string Describe(JsonObject rule)
    {
        string match = PronunciationRuleImport.SafeString(rule, "Match");
        string replace = PronunciationRuleImport.SafeString(rule, "Replace");
        string lang = PronunciationRuleImport.SafeLanguage(rule);
        bool enabled = PronunciationRuleImport.SafeBool(rule, "Enabled", true);

        string body = match.Length == 0 ? "(new rule)" : $"{match}  →  {replace}";
        if (lang.Length > 0) body = $"{body}  [{lang}]";
        return enabled ? body : $"{body}   (off)";
    }

    private void ShowSelected()
    {
        if (_rebuilding) return;

        int ruleIndex = RuleIndexFromVisible(_list.SelectedIndex);
        bool has = ruleIndex >= 0 && ruleIndex < _rules.Count;

        _loading = true;
        try
        {
            var rule = has ? _rules[ruleIndex] : null;

            _match.Text = PronunciationRuleImport.SafeString(rule, "Match");
            _replace.Text = PronunciationRuleImport.SafeString(rule, "Replace");
            _notes.Text = PronunciationRuleImport.SafeString(rule, "Notes");
            _ruleEnabled.IsChecked = PronunciationRuleImport.SafeBool(rule, "Enabled", true);
            _wholeWord.IsChecked = PronunciationRuleImport.SafeBool(rule, "WholeWord", true);
            _caseSensitive.IsChecked = PronunciationRuleImport.SafeBool(rule, "CaseSensitive", true);

            string ruleLang = PronunciationRuleImport.SafeLanguage(rule);
            if (_ruleLanguage.ItemsSource is IReadOnlyList<PickerRow> langRows)
            {
                _ruleLanguage.SelectedItem = langRows.FirstOrDefault(r =>
                    string.Equals(r.Value, ruleLang, StringComparison.OrdinalIgnoreCase)) ?? langRows[0];
            }

            foreach (var control in new Control[] { _match, _replace, _notes, _ruleLanguage, _ruleEnabled, _wholeWord, _caseSensitive })
                control.IsEnabled = has;
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>
    /// Edits land in the rule's own JSON object as they are typed. Only the
    /// fields this editor owns are touched, so anything else in the object
    /// survives the round trip.
    /// </summary>
    private void WriteBack(int? targetIndex = null)
    {
        if (_loading) return;

        int index = targetIndex ?? CurrentRuleIndex();
        if (index < 0 || index >= _rules.Count) return;

        var rule = _rules[index];
        string match = _match.Text ?? "";
        string replace = _replace.Text ?? "";
        string notes = _notes.Text ?? "";
        string ruleLang = (_ruleLanguage.SelectedItem as PickerRow)?.Value ?? "";
        bool enabled = _ruleEnabled.IsChecked != false;
        bool wholeWord = _wholeWord.IsChecked != false;
        bool caseSensitive = _caseSensitive.IsChecked != false;

        bool speechFieldsChanged =
            match != PronunciationRuleImport.SafeString(rule, "Match")
            || replace != PronunciationRuleImport.SafeString(rule, "Replace")
            || !string.Equals(ruleLang, PronunciationRuleImport.SafeLanguage(rule), StringComparison.OrdinalIgnoreCase)
            || enabled != PronunciationRuleImport.SafeBool(rule, "Enabled", true)
            || wholeWord != PronunciationRuleImport.SafeBool(rule, "WholeWord", true)
            || caseSensitive != PronunciationRuleImport.SafeBool(rule, "CaseSensitive", true);
        bool notesChanged = notes != PronunciationRuleImport.SafeString(rule, "Notes");

        if (!speechFieldsChanged && !notesChanged)
            return;

        _edits.Edited();

        rule["Match"] = match;
        rule["Replace"] = replace;
        rule["Notes"] = notes;
        if (ruleLang.Length == 0) rule.Remove("Language");
        else rule["Language"] = ruleLang;
        rule["Enabled"] = enabled;
        rule["WholeWord"] = wholeWord;
        rule["CaseSensitive"] = caseSensitive;

        // The label is refreshed when the field loses focus, NOT here. Replacing
        // ItemsSource resets SelectedIndex to -1 on the way through, which fires
        // SelectionChanged, which clears and disables the very box being typed
        // into — so a rebuild per keystroke ate every keystroke after the first.
        if (speechFieldsChanged)
        {
            _previewDirty = true;
            Preview();
        }
    }

    private void Preview()
    {
        if (_previewDirty || _cachedPreviewConfig is null)
        {
            _previewDirty = false;
            var config = new PronunciationsConfig
            {
                Enabled = _enabledAll.IsChecked == true,
                Rules = [.. _rules.Select(ToRule)],
            };
            _cachedPreviewConfig = config;
            try
            {
                _cachedCompiledRules = config.Rules.Select(PronunciationsConfig.Compile).ToList();
                _cachedCompileError = null;
            }
            catch (Exception ex)
            {
                _cachedCompiledRules = null;
                _cachedCompileError = ex.Message;
            }
        }

        if (_cachedCompileError is not null || _cachedCompiledRules is null)
        {
            // A half-typed regular expression is the ordinary state of this
            // control, not an error worth a dialog.
            _preview.Text = $"cannot apply yet: {_cachedCompileError}";
            return;
        }

        try
        {
            string before = _sample.Text ?? "";
            string? previewLang = (_previewLanguage.SelectedItem as PickerRow)?.Value is { Length: > 0 } pl ? pl : null;
            string cleaned = _textCleanup is { Enabled: true }
                ? SpeechTextCleaner.Clean(before, _textCleanup, out _)
                : before;
            string after = _cachedPreviewConfig.Apply(cleaned, _cachedCompiledRules, previewLang, out _);

            _preview.Text = before == after ? "no rule changes this text." : after;
        }
        catch (Exception ex)
        {
            _preview.Text = $"cannot apply yet: {ex.Message}";
        }
    }

    private static TextCleanupOptions? LoadTextCleanupFromSiblingSettings(string pronunciationsPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(pronunciationsPath);
            if (string.IsNullOrEmpty(dir)) return null;
            string settingsPath = Path.Combine(dir, "settings.json");
            if (!File.Exists(settingsPath)) return null;
            var root = SettingsFile.Read(settingsPath);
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

    private static PronunciationRule ToRule(JsonObject rule) => new()
    {
        Enabled = PronunciationRuleImport.SafeBool(rule, "Enabled", true),
        Match = PronunciationRuleImport.SafeString(rule, "Match"),
        Replace = PronunciationRuleImport.SafeString(rule, "Replace"),
        WholeWord = PronunciationRuleImport.SafeBool(rule, "WholeWord", true),
        CaseSensitive = PronunciationRuleImport.SafeBool(rule, "CaseSensitive", true),
        Language = PronunciationRuleImport.SafeLanguage(rule) is { Length: > 0 } lang ? lang : null,
        Notes = PronunciationRuleImport.SafeString(rule, "Notes"),
    };
}
