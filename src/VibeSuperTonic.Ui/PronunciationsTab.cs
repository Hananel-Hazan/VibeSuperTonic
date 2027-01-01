using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia.Controls;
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
    private static readonly FilePickerFileType JsonType = new("Pronunciation rules") { Patterns = ["*.json"] };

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
    private readonly CheckBox _isRegex = Controls.Ui.CheckBox("Regular expression");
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
        _previewDebounceTimer.Tick += (_, _) => { _previewDebounceTimer.Stop(); PreviewNow(); };

        PronunciationsRuleEditor.ConfigureEllipsisTemplate(_languageFilter);
        PronunciationsRuleEditor.ConfigureEllipsisTemplate(_ruleLanguage);
        PronunciationsRuleEditor.ConfigureEllipsisTemplate(_previewLanguage);
        PronunciationsRuleEditor.SetAutomationNames(
            _list, _languageFilter, _match, _replace, _notes, _ruleLanguage, _sample, _previewLanguage,
            _enabledAll, _ruleEnabled, _preview, _status, _isRegex);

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

        _languageFilter.ItemsSource = PronunciationsViewModel.BuildFilterRows();
        _languageFilter.SelectedIndex = 0;
        _languageFilter.SelectionChanged += (_, _) => { if (!_loading) { WriteBack(); RebuildList(selectRule: _selectedIndex); } };

        _ruleLanguage.ItemsSource = PronunciationsViewModel.BuildRuleLanguageRows();
        _ruleLanguage.SelectedIndex = 0;
        _ruleLanguage.SelectionChanged += (_, _) => { if (!_loading) { WriteBack(); RefreshLabels(); } };

        _previewLanguage.ItemsSource = PronunciationsViewModel.BuildRuleLanguageRows();
        _previewLanguage.SelectedIndex = 0;
        _previewLanguage.SelectionChanged += (_, _) => { if (!_loading) { _previewDebounceTimer.Stop(); PreviewNow(); } };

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

        foreach (var check in new[] { _wholeWord, _caseSensitive, _ruleEnabled, _isRegex })
            check.IsCheckedChanged += (_, _) => { WriteBack(); RefreshLabels(); };

        _enabledAll.IsCheckedChanged += (_, _) => { if (!_loading) { _edits.Edited(); _previewDirty = true; SchedulePreviewDebounced(); } };
        _sample.TextChanged += (_, _) => { if (!_loading) SchedulePreviewDebounced(); };

        var add = new Button { Content = "Add" }; add.Click += (_, _) => Add();
        var remove = new Button { Content = "Remove" }; remove.Click += (_, _) => Remove();
        var save = new Button { Content = "Save" }; save.Click += async (_, _) => await SaveAsync();
        var revert = new Button { Content = "Revert" }; revert.Click += async (_, _) => await RefreshAsync(force: true);
        var import = new Button { Content = "Import…" }; import.Click += async (_, _) => await ImportAsync();
        var export = new Button { Content = "Export…" }; export.Click += async (_, _) => await ExportAsync();

        var ruleEditor = new PronunciationsRuleEditor(
            _match, _replace, _ruleLanguage, _notes, _ruleEnabled, _wholeWord, _caseSensitive, _isRegex);
        Content = PronunciationsRuleEditor.BuildPageContent(
            _enabledAll, _languageFilter, _list, ruleEditor, _status, _sample, _previewLanguage, _preview,
            add, remove, save, revert, import, export);

        AttachedToVisualTree += async (_, _) => await RefreshAsync();
        DetachedFromVisualTree += (_, _) => _previewDebounceTimer.Stop();
    }

    public Task RefreshAsync() => RefreshAsync(force: false);

    internal List<JsonObject> RulesForTest => _rules;
    internal PendingEdits PendingEditsForTest => _edits;
    internal bool IsLoadingForTest => _loading;
    internal bool IsRebuildingForTest => _rebuilding;
    internal string? LoadedPathForTest => _path;
    internal void AdvanceStatusSequenceForTest() => _statusSeq++;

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
            try { loaded = await SettingsStore.ReadAsync(path, lease.Token); }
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
                finally { _loading = false; }
            });

            if (force || statusSeq == _statusSeq)
            {
                _statusSeq++;
                _status.Text = PronunciationsIoHelper.FormatLoadedStatus(_rules.Count, _path, c, filled);
            }

            _previewDebounceTimer.Stop();
            PreviewNow();
        }
        catch (OperationCanceledException) { }
        finally { if (force) _vm.Gate.EndProtected(lease.Sequence); }
    }

    private async Task SaveAsync()
    {
        WriteBack();
        RefreshLabels();
        var lease = _vm.Gate.Begin(protect: true);
        int statusSeq = ++_statusSeq;
        if (_path is null) { _vm.Gate.EndProtected(lease.Sequence); _status.Text = "nothing to save to."; return; }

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
        catch (Exception ex) { _vm.Gate.EndProtected(lease.Sequence); _status.Text = $"could not write {_path}: {ex.Message}"; return; }

        _edits.Saved();
        try
        {
            await _client.SendAsync(new Request { Verb = RequestVerb.Reload }, lease.Token);
            if (!_vm.Gate.IsCurrent(lease.Sequence)) return;

            var config = await _client.SendAsync(new Request { Verb = RequestVerb.Config }, lease.Token);
            if (!_vm.Gate.IsCurrent(lease.Sequence) || statusSeq != _statusSeq) return;
            _status.Text = PronunciationsIoHelper.FormatSavedStatus(config?.Config);
        }
        catch (OperationCanceledException) { }
        finally { _vm.Gate.EndProtected(lease.Sequence); }
    }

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
                if (statusSeq == _statusSeq) _status.Text = $"could not export to {display}: {grantError}";
                return;
            }
            await using var stream = await openWrite();
            await ExportToStreamCoreAsync(stream, display, statusSeq);
        }
        catch (Exception ex)
        {
            if (statusSeq == _statusSeq) _status.Text = $"could not export to {display}: {ex.Message}";
        }
    }

    internal async Task ExportToStreamAsync(Stream stream, string displayName) =>
        await ExportToStreamCoreAsync(stream, displayName, ++_statusSeq);

    private async Task ExportToStreamCoreAsync(Stream stream, string displayName, int statusSeq)
    {
        WriteBack();
        RefreshLabels();
        var (json, exportedCount) = PronunciationsIoHelper.BuildExportJson(
            _enabledAll.IsChecked == true, RulesMatchingCurrentFilter());
        await PronunciationsIoHelper.WriteExportStreamAsync(stream, json);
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
        var (text, error) = await PronunciationsIoHelper.ReadBoundedStreamTextAsync(
            stream, displayName, MaxImportBytes, () => _vm.Gate.IsCurrent(seq));
        if (error is not null)
        {
            if (_vm.Gate.IsCurrent(seq)) _status.Text = error;
            return;
        }
        if (text is null || !_vm.Gate.IsCurrent(seq)) return;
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
        var (incoming, parseError) = PronunciationsIoHelper.ParseImportedRules(text, displayName);
        if (incoming is null) { _status.Text = parseError; return; }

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
        _status.Text = PronunciationsIoHelper.FormatImportStatus(fresh.Count, bad, displayName);
    }

    private void EnsureLanguageOptionsForLoadedRules() =>
        PronunciationsRuleEditor.EnsureLanguageOptions(_rules, _languageFilter, _ruleLanguage, _previewLanguage);

    private string SelectedFilter() => (_languageFilter.SelectedItem as PickerRow)?.Value ?? "";

    private IEnumerable<JsonObject> RulesMatchingCurrentFilter()
    {
        string filter = SelectedFilter();
        return _rules.Where(r => PronunciationsViewModel.MatchesFilter(r, filter));
    }

    private int RuleIndexFromVisible(int visibleIndex) =>
        visibleIndex >= 0 && visibleIndex < _visibleRuleIndices.Count ? _visibleRuleIndices[visibleIndex] : -1;

    private int CurrentRuleIndex() =>
        _selectedIndex >= 0 && _selectedIndex < _rules.Count ? _selectedIndex : RuleIndexFromVisible(_list.SelectedIndex);

    private void Add()
    {
        WriteBack();
        RefreshLabels();
        var newRule = new JsonObject
        {
            ["Enabled"] = true, ["Match"] = "", ["Replace"] = "",
            ["WholeWord"] = true, ["CaseSensitive"] = true, ["Notes"] = "",
        };
        string filter = SelectedFilter();
        if (filter.Length > 0 && filter != "*") newRule["Language"] = filter;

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
        if (!_rebuilding) UpdateLabelAtRule(CurrentRuleIndex());
    }

    private void UpdateLabelAtRule(int ruleIdx)
    {
        if (_rebuilding || ruleIdx < 0 || ruleIdx >= _rules.Count) return;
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
        finally { _rebuilding = false; }
    }

    private void RebuildList(int selectRule = -1, int selectVisibleFallback = -1)
    {
        string filter = SelectedFilter();
        _rebuilding = true;
        try
        {
            _list.SelectedIndex = PronunciationsRuleEditor.PopulateVisibleRules(
                _rules, filter, _listLabels, _visibleRuleIndices, selectRule, selectVisibleFallback);
            _selectedIndex = RuleIndexFromVisible(_list.SelectedIndex);
        }
        finally { _rebuilding = false; }
        ShowSelected();
    }

    private void ShowSelected()
    {
        if (_rebuilding) return;
        int ruleIndex = RuleIndexFromVisible(_list.SelectedIndex);
        var rule = ruleIndex >= 0 && ruleIndex < _rules.Count ? _rules[ruleIndex] : null;
        _loading = true;
        try
        {
            PronunciationsRuleEditor.ShowRule(
                rule, _match, _replace, _notes, _ruleLanguage, _ruleEnabled, _wholeWord, _caseSensitive, _isRegex);
        }
        finally { _loading = false; }
    }

    private void WriteBack(int? targetIndex = null)
    {
        if (_loading) return;
        int index = targetIndex ?? CurrentRuleIndex();
        if (index < 0 || index >= _rules.Count) return;

        var (speechFieldsChanged, notesChanged) = PronunciationsRuleEditor.ApplyRuleEdits(
            _rules[index], _match, _replace, _notes, _ruleLanguage, _ruleEnabled, _wholeWord, _caseSensitive, _isRegex);
        if (!speechFieldsChanged && !notesChanged) return;

        _edits.Edited();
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
            (_cachedPreviewConfig, _cachedCompiledRules, _cachedCompileError) =
                PronunciationsIoHelper.CompilePreview(_enabledAll.IsChecked == true, _rules);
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
        catch (Exception ex) { _preview.Text = $"cannot apply yet: {ex.Message}"; }
    }
}
