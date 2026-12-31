using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using VibeSuperTonic.Ui.Services;
using VibeSuperTonic.Ui.ViewModels;
using VibeSuperTonic.Ui.Views.Pronunciations;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Editor and live preview for <c>data/pronunciations.json</c> rules.
/// </summary>
public sealed class PronunciationsTab : UserControl
{
    private const long MaxImportBytes = 2 * 1024 * 1024;
    private const int PreviewDebounceMs = 150;

    private readonly DaemonClient _client;
    private readonly PronunciationsViewModel _vm = new();

    private readonly ListBox _list = new() { Height = 220 };
    private readonly ComboBox _languageFilter = new() { MinWidth = 180, MaxWidth = 260 };
    private readonly CheckBox _enabledAll = Controls.Ui.CheckBox("Apply pronunciation rules");
    private readonly TextBox _match = new();
    private readonly TextBox _replace = new();
    private readonly TextBox _notes = new();
    private readonly ComboBox _ruleLanguage = new() { MinWidth = 180, MaxWidth = 260 };
    private readonly CheckBox _wholeWord = Controls.Ui.CheckBox("Whole word");
    private readonly CheckBox _caseSensitive = Controls.Ui.CheckBox("Case sensitive");
    private readonly CheckBox _ruleEnabled = Controls.Ui.CheckBox("Enabled");

    private readonly TextBox _sample = new()
    {
        Text = "Dr. Tcl weighs 40 kg, i.e. not much.",
        AcceptsReturn = true,
        Height = 60,
    };
    private readonly ComboBox _previewLanguage = new() { MinWidth = 180, MaxWidth = 260 };

    private readonly TextBlock _preview = Controls.Ui.Body();
    private readonly TextBlock _status = Controls.Ui.Label("");

    private readonly List<JsonObject> _rules = [];
    private readonly List<int> _visibleRuleIndices = [];
    private readonly ObservableCollection<string> _listLabels = new();
    private readonly PendingEdits _edits = new();
    private readonly DispatcherTimer _previewDebounceTimer;

    private JsonObject _root = new();
    private string? _path;
    private TextCleanupOptions? _textCleanup;
    private int _selectedIndex = -1;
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

        _previewDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PreviewDebounceMs) };
        _previewDebounceTimer.Tick += (_, _) =>
        {
            _previewDebounceTimer.Stop();
            PreviewNow();
        };

        ConfigureEllipsisTemplate(_languageFilter);
        ConfigureEllipsisTemplate(_ruleLanguage);
        ConfigureEllipsisTemplate(_previewLanguage);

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
                if (outgoingVis >= 0 && outgoingVis < _listLabels.Count && _listLabels[outgoingVis] != PronunciationsViewModel.Describe(_rules[outgoingRule]))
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

        _languageFilter.ItemsSource = PronunciationsViewModel.BuildFilterRows();
        _languageFilter.SelectedIndex = 0;
        _languageFilter.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            WriteBack();
            RebuildList(selectRule: _selectedIndex);
        };

        _ruleLanguage.ItemsSource = PronunciationsViewModel.BuildRuleLanguageRows();
        _ruleLanguage.SelectedIndex = 0;
        _ruleLanguage.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            WriteBack();
            RefreshLabels();
        };

        _previewLanguage.ItemsSource = PronunciationsViewModel.BuildRuleLanguageRows();
        _previewLanguage.SelectedIndex = 0;
        _previewLanguage.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            // Language switch updates preview immediately without waiting for debounce.
            _previewDebounceTimer.Stop();
            PreviewNow();
        };

        foreach (var box in new[] { _match, _replace, _notes })
        {
            box.TextChanged += (_, _) => WriteBack();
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
            SchedulePreviewDebounced();
        };
        _sample.TextChanged += (_, _) =>
        {
            if (_loading) return;
            SchedulePreviewDebounced();
        };

        var add = new Button { Content = "Add" };
        add.Click += (_, _) => Add();
        var remove = new Button { Content = "Remove" };
        remove.Click += (_, _) => Remove();
        var save = new Button { Content = "Save" };
        save.Click += async (_, _) => await SaveAsync();
        var revert = new Button { Content = "Revert" };
        revert.Click += async (_, _) => await RefreshAsync(force: true);
        var import = new Button { Content = "Import…" };
        import.Click += async (_, _) => await ImportAsync();
        var export = new Button { Content = "Export…" };
        export.Click += async (_, _) => await ExportAsync();

        var filterRow = WrapRow(
            _enabledAll,
            new TextBlock { Text = "Show:", VerticalAlignment = VerticalAlignment.Center },
            _languageFilter);

        var buttonRow = WrapRow(add, remove, save, revert, import, export);

        var tryItRow = WrapRow(
            new TextBlock { Text = "Try it", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = "Language:", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 },
            _previewLanguage);

        var ruleEditor = new PronunciationsRuleEditor(
            _match, _replace, _ruleLanguage, _notes, _ruleEnabled, _wholeWord, _caseSensitive);

        Content = new ScrollViewer
        {
            Content = Controls.Ui.Page(
                Controls.Ui.Label("Saved to data/pronunciations.json and applied from the next utterance, "
                       + "never the one in flight."),
                filterRow,
                _list,
                buttonRow,
                ruleEditor,
                _status,
                new Separator(),
                tryItRow,
                _sample,
                _preview),
        };

        AttachedToVisualTree += async (_, _) => await RefreshAsync();
        DetachedFromVisualTree += (_, _) => _previewDebounceTimer.Stop();
    }

    private static void ConfigureEllipsisTemplate(ComboBox box)
    {
        box.ItemTemplate = new FuncDataTemplate<PickerRow>((r, _) => new TextBlock
        {
            Text = r?.Label ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
    }

    private static WrapPanel WrapRow(params Control[] controls)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var c in controls)
        {
            c.Margin = new Thickness(0, 2, 10, 2);
            wrap.Children.Add(c);
        }
        return wrap;
    }

    public Task RefreshAsync() => RefreshAsync(force: false);

    internal void FlushPreviewDebounceForTest()
    {
        _previewDebounceTimer.Stop();
        PreviewNow();
    }

    private void SchedulePreviewDebounced()
    {
        _previewDebounceTimer.Stop();
        _previewDebounceTimer.Start();
    }

    private async Task RefreshAsync(bool force)
    {
        if (!_vm.Gate.TryBegin(force, out var lease, protect: force))
            return;

        int statusSeq = ++_statusSeq;
        try
        {
            var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Config }, lease.Token);
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return;

            ConfigPayload? c = reply is { Ok: true, Config: { } cfg } ? cfg : null;
            string path;
            if (c is { DataDir: string dir })
                path = Path.Combine(dir, "pronunciations.json");
            else if (force && _path is not null)
                path = _path;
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
            try
            {
                loaded = await SettingsStore.ReadAsync(path, lease.Token);
            }
            catch (OperationCanceledException) { return; }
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

            if (!_vm.Gate.IsCurrent(lease.Sequence)) return;

            _path = path;
            _textCleanup = await PronunciationsViewModel.LoadTextCleanupFromSiblingSettingsAsync(path, lease.Token);
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return;

            if (force) _edits.Discard(() => { });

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

            if (force || statusSeq == _statusSeq)
            {
                _statusSeq++;
                _status.Text = filled
                    ? $"{_rules.Count} rule{(_rules.Count == 1 ? "" : "s")} in {_path}"
                      + (c is { DataDirWritable: false } ? " — this data directory is NOT writable, so a save will fail" : "")
                    : $"{_rules.Count} rule{(_rules.Count == 1 ? "" : "s")}, and these are YOUR unsaved edits "
                      + $"rather than what is in {_path}. Save keeps them; Revert discards them.";
            }

            _previewDebounceTimer.Stop();
            PreviewNow();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (force) _vm.Gate.EndProtected(lease.Sequence);
        }
    }

    private async Task SaveAsync()
    {
        WriteBack();
        RefreshLabels();
        var lease = _vm.Gate.Begin(protect: true);
        int statusSeq = ++_statusSeq;
        if (_path is null)
        {
            _vm.Gate.EndProtected(lease.Sequence);
            _status.Text = "nothing to save to.";
            return;
        }

        bool enabledSnapshot = _enabledAll.IsChecked == true;
        var rulesSnapshot = _rules.Select(r => (JsonNode)r.DeepClone()).ToArray();
        _root["Enabled"] = JsonValue.Create(enabledSnapshot);
        _root["Rules"] = new JsonArray(rulesSnapshot.Select(n => n.DeepClone()).ToArray());

        try
        {
            await SettingsStore.UpdateAsync(_path, diskRoot =>
            {
                diskRoot["Enabled"] = JsonValue.Create(enabledSnapshot);
                diskRoot["Rules"] = new JsonArray(rulesSnapshot);
                return true;
            }, stampSchema: false);
        }
        catch (Exception ex)
        {
            _vm.Gate.EndProtected(lease.Sequence);
            _status.Text = $"could not write {_path}: {ex.Message}";
            return;
        }

        _edits.Saved();
        try
        {
            await _client.SendAsync(new Request { Verb = RequestVerb.Reload }, lease.Token);
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return;

            var config = await _client.SendAsync(new Request { Verb = RequestVerb.Config }, lease.Token);
            if (!_vm.Gate.IsCurrent(lease.Sequence) || statusSeq != _statusSeq) return;
            _status.Text = config?.Config is { } c
                ? $"saved. The daemon loaded {c.RuleCount} rule{(c.RuleCount == 1 ? "" : "s")}, "
                  + (c.RulesEnabled ? "applied." : "currently disabled.")
                  + (c.Notes.Count > 0 ? " " + string.Join(" ", c.Notes) : "")
                : "saved.";
        }
        catch (OperationCanceledException) { }
        finally
        {
            _vm.Gate.EndProtected(lease.Sequence);
        }
    }

    private static readonly FilePickerFileType JsonType = new("Pronunciation rules") { Patterns = ["*.json"] };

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

    internal async Task ExportToStreamAsync(Stream stream, string displayName) =>
        await ExportToStreamCoreAsync(stream, displayName, ++_statusSeq);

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
        var lease = _vm.Gate.Begin();
        int statusSeq = ++_statusSeq;
        try
        {
            if (localPath is not null
                && await SnapDocumentGrant.EnsureAccessibleAsync(localPath, write: false) is { } grantError)
            {
                if (_vm.Gate.IsCurrent(lease.Sequence) && statusSeq == _statusSeq)
                    _status.Text = $"{display} could not be read: {grantError}";
                return;
            }
            await using var stream = await file.OpenReadAsync();
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return;
            await ImportFromStreamCoreAsync(stream, display, lease.Sequence);
        }
        catch (Exception ex)
        {
            if (_vm.Gate.IsCurrent(lease.Sequence) && statusSeq == _statusSeq)
                _status.Text = $"{display} could not be read: {ex.Message}";
        }
    }

    internal async Task ImportFromStreamAsync(Stream stream, string displayName)
    {
        var lease = _vm.Gate.Begin();
        _statusSeq++;
        await ImportFromStreamCoreAsync(stream, displayName, lease.Sequence);
    }

    private async Task ImportFromStreamCoreAsync(Stream stream, string displayName, long seq)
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
                if (_vm.Gate.IsCurrent(seq))
                    _status.Text = $"{displayName} could not be read: file is larger than {MaxImportBytes / (1024 * 1024)} MB.";
                return;
            }
            bounded.Write(buffer, 0, read);
        }
        if (!_vm.Gate.IsCurrent(seq)) return;
        bounded.Position = 0;
        using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string text = await reader.ReadToEndAsync();
        if (!_vm.Gate.IsCurrent(seq)) return;
        ImportFromJsonText(text, displayName);
    }

    internal void ImportFrom(string path)
    {
        _vm.Gate.Begin();
        _statusSeq++;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > MaxImportBytes)
            {
                _status.Text = $"{path} could not be read: file is larger than {MaxImportBytes / (1024 * 1024)} MB.";
                return;
            }
            ImportFromJsonText(File.ReadAllText(path), path);
        }
        catch (Exception ex) { _status.Text = $"{path} could not be read: {ex.Message}"; }
    }

    private void ImportFromJsonText(string text, string displayName)
    {
        _vm.Gate.Begin();
        _statusSeq++;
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
            PreviewNow();
        }
        _status.Text = $"imported {fresh.Count} rule{(fresh.Count == 1 ? "" : "s")} from {displayName}"
            + (bad > 0 ? $"; skipped {bad} invalid rule{(bad == 1 ? "" : "s")}" : "")
            + (fresh.Count > 0 ? ". Not saved yet: Save keeps them, Revert drops them." : ".");
    }

    private void EnsureLanguageOptionsForLoadedRules()
    {
        var extras = _rules
            .Select(PronunciationRuleImport.SafeLanguage)
            .Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        string curFilter = SelectedFilter();
        var filterRows = PronunciationsViewModel.BuildFilterRows(extras);
        _languageFilter.ItemsSource = filterRows;
        _languageFilter.SelectedItem = filterRows.FirstOrDefault(r =>
            string.Equals(r.Value, curFilter, StringComparison.OrdinalIgnoreCase)) ?? filterRows[0];

        string curRuleLang = (_ruleLanguage.SelectedItem as PickerRow)?.Value ?? "";
        var ruleRows = PronunciationsViewModel.BuildRuleLanguageRows(extras);
        _ruleLanguage.ItemsSource = ruleRows;
        _ruleLanguage.SelectedItem = ruleRows.FirstOrDefault(r =>
            string.Equals(r.Value, curRuleLang, StringComparison.OrdinalIgnoreCase)) ?? ruleRows[0];

        string curPreview = (_previewLanguage.SelectedItem as PickerRow)?.Value ?? "";
        var previewRows = PronunciationsViewModel.BuildRuleLanguageRows(extras);
        _previewLanguage.ItemsSource = previewRows;
        _previewLanguage.SelectedItem = previewRows.FirstOrDefault(r =>
            string.Equals(r.Value, curPreview, StringComparison.OrdinalIgnoreCase)) ?? previewRows[0];
    }

    private string SelectedFilter() => (_languageFilter.SelectedItem as PickerRow)?.Value ?? "";

    private IEnumerable<JsonObject> RulesMatchingCurrentFilter()
    {
        string filter = SelectedFilter();
        return _rules.Where(r => PronunciationsViewModel.MatchesFilter(r, filter));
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
        SchedulePreviewDebounced();
    }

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
        string label = PronunciationsViewModel.Describe(_rules[ruleIdx]);
        if (_listLabels[visIdx] == label) return;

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
        string filter = SelectedFilter();
        _rebuilding = true;
        try
        {
            _listLabels.Clear();
            _visibleRuleIndices.Clear();
            for (int i = 0; i < _rules.Count; i++)
            {
                if (!PronunciationsViewModel.MatchesFilter(_rules[i], filter)) continue;
                _visibleRuleIndices.Add(i);
                _listLabels.Add(PronunciationsViewModel.Describe(_rules[i]));
            }

            int targetVis = selectRule >= 0 ? _visibleRuleIndices.IndexOf(selectRule) : -1;
            if (targetVis < 0 && selectVisibleFallback >= 0 && _visibleRuleIndices.Count > 0)
                targetVis = Math.Min(selectVisibleFallback, _visibleRuleIndices.Count - 1);
            if (targetVis < 0 && selectRule >= 0 && _visibleRuleIndices.Count > 0)
                targetVis = 0;

            _list.SelectedIndex = targetVis;
            _selectedIndex = RuleIndexFromVisible(_list.SelectedIndex);
        }
        finally
        {
            _rebuilding = false;
        }
        ShowSelected();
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

        if (speechFieldsChanged)
        {
            _previewDirty = true;
            SchedulePreviewDebounced();
        }
    }

    private void PreviewNow()
    {
        if (_previewDirty || _cachedPreviewConfig is null)
        {
            _previewDirty = false;
            var config = new PronunciationsConfig
            {
                Enabled = _enabledAll.IsChecked == true,
                Rules = [.. _rules.Select(PronunciationsViewModel.ToRule)],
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

        if (_cachedCompileError is not null || _cachedCompiledRules is null || _cachedPreviewConfig is null)
        {
            _preview.Text = $"cannot apply yet: {_cachedCompileError}";
            return;
        }

        try
        {
            string before = _sample.Text ?? "";
            string? previewLang = (_previewLanguage.SelectedItem as PickerRow)?.Value is { Length: > 0 } pl ? pl : null;
            _preview.Text = PronunciationsViewModel.ComputePreview(
                _cachedPreviewConfig, _cachedCompiledRules, before, previewLang, _textCleanup);
        }
        catch (Exception ex)
        {
            _preview.Text = $"cannot apply yet: {ex.Message}";
        }
    }
}
