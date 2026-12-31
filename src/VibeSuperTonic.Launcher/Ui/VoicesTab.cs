using System.Windows.Forms;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Launcher.Bench;
using VibeSuperTonic.Launcher.Host;
using VibeSuperTonic.Launcher.Integrity;
using VibeSuperTonic.Launcher.Ui.Controls;

namespace VibeSuperTonic.Launcher.Ui;

/// <summary>
/// Multi-engine voice catalog and installer for Windows SAPI 5:
/// Supertonic 3 (OpenRAIL-M), Phonikud Hebrew (MIT + CC BY-NC 4.0, pure C#),
/// Kokoro 82M (Apache-2.0, pure-C# EN/ZH/JA), Phonon 31M (Apache-2.0 streaming),
/// and BlueTTS V3 (MIT + Apache-2.0 polyg2p + optional Apache-2.0 Hebrew RenikudPlus).
///
/// <para>No weights ship inside the ZIP: every download is user-initiated, licence-confirmed,
/// SHA-256 verified, and followed by dynamic SAPI voice token registration.</para>
/// </summary>
internal sealed class VoicesTab : UserControl
{
    private sealed record CatalogRow(
        VoiceEngine Engine,
        string BareId,
        string QualifiedId,
        string DisplayName,
        string LanguageDisplay,
        string PrimaryIsoCode,
        string LicenceName,
        string LicenceUrl,
        bool LicenceRestrictive,
        string SizeSummary,
        bool IsInstalled,
        object? SourceItem);

    private sealed record CatalogLoadResult(
        List<CatalogRow> Rows,
        Manifest? SupertonicManifest,
        PiperCatalog? PiperCatalog,
        KokoroCatalog? KokoroCatalog,
        PhononCatalog? PhononCatalog,
        BlueTtsCatalog? BlueTtsCatalog,
        Dictionary<string, MeasurementStatus> MeasurementStates);

    public event Action? VoicesChanged;

    private readonly GdiResourceTracker _gdi = new();
    private readonly ComboBox _engineFilter;
    private readonly TextBox _searchBox;
    private readonly CheckBox _includeBlueHebrew;
    private readonly ListView _list;
    private readonly Button _install;
    private readonly Button _remove;
    private readonly Button _sample;
    private readonly Button _syncSapi;
    private readonly Button _cancel;
    private readonly Button _refresh;
    private readonly ProgressBar _progress;
    private readonly Label _status;
    private readonly TextBox _log;

    private readonly CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource? _reloadCts;
    private int _reloadSeq;

    private List<CatalogRow> _allRows = [];
    private Dictionary<string, MeasurementStatus> _measurementStates = new(StringComparer.OrdinalIgnoreCase);
    private PiperCatalog? _piperCatalog;
    private KokoroCatalog? _kokoroCatalog;
    private PhononCatalog? _phononCatalog;
    private BlueTtsCatalog? _blueTtsCatalog;
    private Manifest? _supertonicManifest;
    private CancellationTokenSource? _cts;
    private bool _busy;

    public VoicesTab()
    {
        var banner = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(8, 6, 8, 6),
            BackColor = Color.FromArgb(232, 245, 233),
            Text = "Install voices from any engine below (no OpenRAIL-M download required if you prefer Apache-2.0 / MIT voices). " +
                   "Installed voices automatically register into Windows SAPI 5 + OneCore.",
        };

        var filterBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = new Padding(6, 4, 6, 4),
            FlowDirection = FlowDirection.LeftToRight,
        };
        filterBar.Controls.Add(new Label { Text = "Engine:", AutoSize = true, Margin = new Padding(4, 6, 4, 0) });
        _engineFilter = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 175 };
        _engineFilter.Items.AddRange(new object[]
        {
            "All engines",
            "Supertonic 3",
            "Phonikud Hebrew",
            "Kokoro 82M",
            "Phonon 31M",
            "BlueTTS V3",
        });
        _engineFilter.SelectedIndex = 0;
        _engineFilter.SelectedIndexChanged += (_, _) => PopulateList();
        filterBar.Controls.Add(_engineFilter);

        filterBar.Controls.Add(new Label { Text = "Filter:", AutoSize = true, Margin = new Padding(12, 6, 4, 0) });
        _searchBox = new TextBox { Width = 190, PlaceholderText = "name, language, licence…" };
        _searchBox.TextChanged += (_, _) => PopulateList();
        filterBar.Controls.Add(_searchBox);

        _includeBlueHebrew = new CheckBox
        {
            Text = "Include BlueTTS Hebrew pack (RenikudPlus, 297 MB)",
            AutoSize = true,
            Checked = false,
            Margin = new Padding(14, 5, 4, 0),
        };
        filterBar.Controls.Add(_includeBlueHebrew);

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            GridLines = true,
            HideSelection = false,
        };
        _list.Columns.Add("Status", 86);
        _list.Columns.Add("Measurement", 135);
        _list.Columns.Add("Engine", 120);
        _list.Columns.Add("Voice", 210);
        _list.Columns.Add("Language", 165);
        _list.Columns.Add("Licence", 140);
        _list.Columns.Add("Size / Rate", 180);
        _list.SelectedIndexChanged += (_, _) => UpdateButtonStates();

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = new Padding(6, 4, 6, 4),
            FlowDirection = FlowDirection.LeftToRight,
        };
        _install = new Button { Text = "Install", AutoSize = true };
        _install.Click += async (_, _) => await InstallSelectedAsync();
        _remove = new Button { Text = "Remove", AutoSize = true, Margin = new Padding(6, 0, 0, 0) };
        _remove.Click += async (_, _) => await RemoveSelectedAsync();
        _sample = new Button { Text = "Sample", AutoSize = true, Margin = new Padding(6, 0, 0, 0) };
        _sample.Click += async (_, _) => await SampleSelectedAsync();
        _syncSapi = new Button { Text = "Sync SAPI Voices", AutoSize = true, Margin = new Padding(14, 0, 0, 0) };
        _syncSapi.Click += async (_, _) => await SyncSapiAsync();
        _refresh = new Button { Text = "Refresh", AutoSize = true, Margin = new Padding(6, 0, 0, 0) };
        _refresh.Click += (_, _) => _ = ReloadCatalogsAsync();
        _cancel = new Button { Text = "Cancel", AutoSize = true, Enabled = false, Margin = new Padding(6, 0, 0, 0) };
        _cancel.Click += (_, _) => { _cts?.Cancel(); _cancel.Enabled = false; _status!.Text = "Cancelling…"; };
        actions.Controls.AddRange(new Control[] { _install, _remove, _sample, _syncSapi, _refresh, _cancel });

        _progress = new ProgressBar { Dock = DockStyle.Bottom, Height = 16, Style = ProgressBarStyle.Continuous };
        _status = new Label { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8, 3, 8, 3), Text = "Loading catalogs…" };
        _log = new TextBox
        {
            Dock = DockStyle.Bottom,
            Multiline = true,
            Height = 115,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = _gdi.CreateFont(FontFamily.GenericMonospace, 8.25f),
        };

        Controls.Add(_list);
        Controls.Add(actions);
        Controls.Add(filterBar);
        Controls.Add(banner);
        Controls.Add(_status);
        Controls.Add(_progress);
        Controls.Add(_log);

        MeasurementCoordinator.Shared.SnapshotChanged += OnMeasurementSnapshotChanged;

        _ = ReloadCatalogsAsync();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (IsDisposed || Disposing) return;
        if (_allRows.Count == 0)
            _ = ReloadCatalogsAsync();
        else
            ApplyMeasurementSnapshot(MeasurementCoordinator.Shared.CurrentSnapshot);
    }

    private void OnMeasurementSnapshotChanged(MeasurementQueueSnapshot snap)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<MeasurementQueueSnapshot>(ApplyMeasurementSnapshot), snap); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        ApplyMeasurementSnapshot(snap);
    }

    private void ApplyMeasurementSnapshot(MeasurementQueueSnapshot snap)
    {
        if (IsDisposed || Disposing) return;

        var map = new Dictionary<string, MeasurementStatus>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in snap.Voices)
            map[rec.VoiceId] = rec.Status;
        _measurementStates = map;

        _list.BeginUpdate();
        foreach (ListViewItem item in _list.Items)
        {
            if (item.Tag is not CatalogRow row) continue;
            UpdateMeasurementSubItem(item, row);
        }
        _list.EndUpdate();
    }

    public void ReloadCatalogs() => _ = ReloadCatalogsAsync();

    public async Task ReloadCatalogsAsync(CancellationToken ct = default)
    {
        if (IsDisposed || Disposing) return;

        int seq = Interlocked.Increment(ref _reloadSeq);
        CancellationTokenSource? prev = Interlocked.Exchange(
            ref _reloadCts,
            CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, ct));
        try { prev?.Cancel(); } catch { }
        prev?.Dispose();

        var runCt = _reloadCts!.Token;

        CatalogLoadResult result;
        try
        {
            result = await Task.Run(() => BuildCatalogRows(runCt), runCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (IsDisposed || Disposing || !IsHandleCreated || seq != Volatile.Read(ref _reloadSeq))
            return;

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || Disposing || seq != Volatile.Read(ref _reloadSeq)) return;
                    ApplyCatalogLoadResult(result);
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }

        ApplyCatalogLoadResult(result);
    }

    private static CatalogLoadResult BuildCatalogRows(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string baseDir = DataPaths.BaseDir;
        string modelsRoot = Path.Combine(baseDir, "models");

        var supertonicManifest = Manifest.TryLoad(baseDir);
        var piperCatalog = PiperCatalog.TryLoad(baseDir);
        var kokoroCatalog = KokoroCatalog.TryLoad(baseDir);
        var phononCatalog = PhononCatalog.TryLoad(baseDir);
        var blueTtsCatalog = BlueTtsCatalog.TryLoad(baseDir);

        ct.ThrowIfCancellationRequested();

        var rows = new List<CatalogRow>();
        var installedCanonical = new List<string>();

        // 1. Supertonic 3 (10 styles)
        var stInstaller = new SupertonicVoiceInstaller(modelsRoot);
        bool stModelOk = stInstaller.IsModelInstalled();
        var stCatalog = SupertonicVoiceInstaller.CatalogVoices(supertonicManifest);
        if (stCatalog.Count > 0)
        {
            foreach (var sv in stCatalog)
            {
                bool installed = stInstaller.IsInstalled(sv.Id);
                if (installed) installedCanonical.Add(MeasurementStateStore.NormalizeVoiceId(sv.Id));
                long estBytes = stInstaller.EstimatedDownloadBytes(supertonicManifest!, sv);
                string size = installed
                    ? "44.1 kHz · installed"
                    : (stModelOk
                        ? $"44.1 kHz · ~{Math.Max(1, estBytes / 1024)} KB style"
                        : $"44.1 kHz · ~{Math.Max(1, estBytes / (1024 * 1024))} MB pack");
                var legacy = Voices.All.FirstOrDefault(v => string.Equals(v.Id, sv.Id, StringComparison.OrdinalIgnoreCase));
                string display = legacy is not null ? $"{legacy.DisplayName} ({legacy.Gender})" : $"VibeSuperTonic {sv.Name}";
                rows.Add(new CatalogRow(
                    VoiceEngine.Supertonic,
                    sv.Id,
                    sv.Id,
                    display,
                    "31 languages (multilingual)",
                    "en",
                    SupertonicVoiceInstaller.LicenceName,
                    SupertonicVoiceInstaller.LicenceUrl,
                    LicenceRestrictive: true,
                    size,
                    installed,
                    sv));
            }
        }
        else
        {
            foreach (var v in Voices.All)
            {
                bool installed = stInstaller.IsInstalled(v.Id);
                if (installed) installedCanonical.Add(MeasurementStateStore.NormalizeVoiceId(v.Id));
                rows.Add(new CatalogRow(
                    VoiceEngine.Supertonic,
                    v.Id,
                    v.Id,
                    $"{v.DisplayName} ({v.Gender})",
                    "31 languages (multilingual)",
                    "en",
                    SupertonicVoiceInstaller.LicenceName,
                    SupertonicVoiceInstaller.LicenceUrl,
                    LicenceRestrictive: true,
                    stModelOk ? "44.1 kHz · shared pack installed" : "44.1 kHz · ~260 MB pack",
                    installed,
                    null));
            }
        }

        // 2. Phonikud-Piper Hebrew (pure C#, zero espeak-ng)
        var piperInstaller = new PiperVoiceInstaller(modelsRoot);
        bool phonikudPresent = PhonikudAssets.IsInstalled(modelsRoot);
        if (piperCatalog is not null)
        {
            foreach (var pv in piperCatalog.Voices.Where(v => v.IsPhonikud))
            {
                bool installed = phonikudPresent && piperInstaller.IsInstalled(pv.Id);
                string qualified = VoiceId.ForPiper(pv.Id).ToString();
                if (installed) installedCanonical.Add(MeasurementStateStore.NormalizeVoiceId(qualified));
                rows.Add(new CatalogRow(
                    VoiceEngine.Piper,
                    pv.Id,
                    qualified,
                    $"{pv.Name} ({pv.Id})",
                    pv.Language.Display(),
                    "he",
                    pv.Licence.Name,
                    pv.Licence.Url,
                    LicenceRestrictive: pv.Licence.IsNonCommercial,
                    pv.SizeSummary() + (phonikudPresent ? "" : " + 148 MB Phonikud"),
                    installed,
                    pv));
            }
        }

        bool x86ComHostExists = File.Exists(Registration.X86ComHostPathFor(baseDir));
        string? configuredPrecision = null;
        try { configuredPrecision = EngineSettingsRegistry.Load().Precision; } catch { }

        // 3. Kokoro 82M (pure-C# Misaki EN + CJK ZH/JA)
        var kokoroInstaller = new KokoroVoiceInstaller(modelsRoot);
        bool kokoroModelOk = KokoroAssets.HasModelOnDisk(modelsRoot);
        if (kokoroCatalog is not null)
        {
            string defaultPrec = EngineCapabilities.Kokoro.ResolvePrecision(
                DefaultPrecisionForHost(x86ComHostExists, configuredPrecision));
            foreach (var kv in kokoroCatalog.Voices)
            {
                bool installed = kokoroInstaller.IsInstalled(kv.Id);
                string qualified = kv.Qualified().ToString();
                if (installed) installedCanonical.Add(MeasurementStateStore.NormalizeVoiceId(qualified));
                string size = kokoroModelOk
                    ? "24 kHz · ~0.5 MB voice"
                    : $"24 kHz · ~{(defaultPrec == EngineCapabilities.PrecisionInt8 ? 88 : 311)} MB ({defaultPrec})";
                rows.Add(new CatalogRow(
                    VoiceEngine.Kokoro,
                    kv.Id,
                    qualified,
                    $"{kv.Name} ({kv.Id})",
                    kv.Language.Display(),
                    kv.Language.Kokoro,
                    string.IsNullOrWhiteSpace(kv.Licence.Name) ? "Apache-2.0" : kv.Licence.Name,
                    kv.Licence.Url,
                    LicenceRestrictive: false,
                    size,
                    installed,
                    kv));
            }
        }

        // 4. Phonon 31M (Apache-2.0 streaming 24 kHz English)
        var phononInstaller = new PhononVoiceInstaller(modelsRoot);
        bool phononModelOk = phononInstaller.IsModelInstalled();
        if (phononCatalog is not null)
        {
            foreach (var pv in phononCatalog.Voices)
            {
                bool installed = phononInstaller.IsInstalled(pv.Id);
                string qualified = pv.Qualified().ToString();
                if (installed) installedCanonical.Add(MeasurementStateStore.NormalizeVoiceId(qualified));
                string size = phononModelOk
                    ? pv.SizeSummary()
                    : $"{pv.SizeSummary()} + 79 MB pack";
                rows.Add(new CatalogRow(
                    VoiceEngine.Phonon,
                    pv.Id,
                    qualified,
                    $"{pv.Name} ({pv.Id})",
                    "English (General)",
                    "en",
                    string.IsNullOrWhiteSpace(pv.Licence.Name) ? "Apache-2.0" : pv.Licence.Name,
                    pv.Licence.Url,
                    LicenceRestrictive: false,
                    size,
                    installed,
                    pv));
            }
        }

        // 5. BlueTTS V3 (MIT + Apache-2.0 polyg2p + optional Hebrew RenikudPlus)
        var blueInstaller = new BlueTtsVoiceInstaller(modelsRoot);
        bool blueModelOk = blueInstaller.IsModelInstalled();
        bool blueHebrewOk = blueInstaller.HasHebrewPack;
        if (blueTtsCatalog is not null)
        {
            foreach (var bv in blueTtsCatalog.Voices)
            {
                bool installed = blueInstaller.IsInstalled(bv.Id);
                string qualified = bv.Qualified().ToString();
                if (installed) installedCanonical.Add(MeasurementStateStore.NormalizeVoiceId(qualified));
                string langSummary = blueHebrewOk ? "EN / HE / ES / IT / DE / RU" : "EN / ES / IT / DE / RU (+HE opt.)";
                string size = blueModelOk
                    ? bv.SizeSummary()
                    : $"{bv.SizeSummary()} + ~216 MB pack";
                rows.Add(new CatalogRow(
                    VoiceEngine.BlueTts,
                    bv.Id,
                    qualified,
                    $"{bv.Name} ({bv.Id})",
                    langSummary,
                    bv.Language,
                    string.IsNullOrWhiteSpace(bv.Licence.Name) ? "MIT" : bv.Licence.Name,
                    bv.Licence.Url,
                    LicenceRestrictive: false,
                    size,
                    installed,
                    bv));
            }
        }

        ct.ThrowIfCancellationRequested();

        var measurementMap = new Dictionary<string, MeasurementStatus>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var doc = MeasurementStateStore.Reconcile(
                DataPaths.MeasurementStateFilePath,
                installedCanonical.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                DataPaths.BenchmarkFilePath,
                MeasurementCoordinator.BuildMachineFactsForVoice);
            foreach (var kv in doc.Voices)
                measurementMap[kv.Key] = kv.Value.Status;
        }
        catch { /* non-fatal */ }

        return new CatalogLoadResult(
            rows,
            supertonicManifest,
            piperCatalog,
            kokoroCatalog,
            phononCatalog,
            blueTtsCatalog,
            measurementMap);
    }

    private void ApplyCatalogLoadResult(CatalogLoadResult result)
    {
        if (IsDisposed || Disposing) return;
        _supertonicManifest = result.SupertonicManifest;
        _piperCatalog = result.PiperCatalog;
        _kokoroCatalog = result.KokoroCatalog;
        _phononCatalog = result.PhononCatalog;
        _blueTtsCatalog = result.BlueTtsCatalog;
        _measurementStates = result.MeasurementStates;
        _allRows = result.Rows;
        PopulateList();
    }

    private void PopulateList()
    {
        VoiceEngine? filterEngine = _engineFilter.SelectedIndex switch
        {
            1 => VoiceEngine.Supertonic,
            2 => VoiceEngine.Piper,
            3 => VoiceEngine.Kokoro,
            4 => VoiceEngine.Phonon,
            5 => VoiceEngine.BlueTts,
            _ => null,
        };
        string query = (_searchBox.Text ?? "").Trim();

        _list.BeginUpdate();
        _list.Items.Clear();
        int installedCount = 0;
        int pendingMeasurementCount = 0;
        foreach (var row in _allRows)
        {
            if (row.IsInstalled)
            {
                installedCount++;
                string canonical = MeasurementStateStore.NormalizeVoiceId(row.QualifiedId);
                if (!_measurementStates.TryGetValue(canonical, out var ms) || ms != MeasurementStatus.Measured)
                    pendingMeasurementCount++;
            }
            if (filterEngine is { } fe && row.Engine != fe) continue;
            if (query.Length > 0
                && !row.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.LanguageDisplay.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.LicenceName.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !row.QualifiedId.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var item = new ListViewItem(row.IsInstalled ? "Installed" : "Available")
            {
                ForeColor = row.IsInstalled ? Color.ForestGreen : SystemColors.ControlText,
                UseItemStyleForSubItems = false,
                Tag = row,
            };
            item.SubItems.Add("—");
            item.SubItems.Add(Voices.EngineDisplayName(row.Engine));
            item.SubItems.Add(row.DisplayName);
            item.SubItems.Add(row.LanguageDisplay);
            item.SubItems.Add(row.LicenceName);
            item.SubItems.Add(row.SizeSummary);
            UpdateMeasurementSubItem(item, row);
            _list.Items.Add(item);
        }
        _list.EndUpdate();

        string pendingNote = pendingMeasurementCount > 0
            ? $" · {pendingMeasurementCount} pending measurement"
            : (installedCount > 0 ? " · all measured" : "");
        _status.Text = $"Showing {_list.Items.Count} voice(s) ({installedCount} installed across all engines{pendingNote}).";
        UpdateButtonStates();
    }

    private void UpdateMeasurementSubItem(ListViewItem item, CatalogRow row)
    {
        if (!row.IsInstalled)
        {
            item.SubItems[1].Text = "—";
            item.SubItems[1].ForeColor = SystemColors.GrayText;
            return;
        }

        string canonical = MeasurementStateStore.NormalizeVoiceId(row.QualifiedId);
        if (_measurementStates.TryGetValue(canonical, out var status))
        {
            item.SubItems[1].Text = MeasurementQueuePanel.FormatStatus(status);
            item.SubItems[1].ForeColor = status switch
            {
                MeasurementStatus.Measured => Color.ForestGreen,
                MeasurementStatus.InProgress => Color.RoyalBlue,
                MeasurementStatus.Cancelled => Color.DarkGoldenrod,
                MeasurementStatus.Failed => Color.Firebrick,
                _ => Color.DarkOrange,
            };
        }
        else
        {
            item.SubItems[1].Text = "Needs measurement";
            item.SubItems[1].ForeColor = Color.DarkOrange;
        }
    }

    private CatalogRow? SelectedRow =>
        _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as CatalogRow : null;

    private void UpdateButtonStates()
    {
        var row = SelectedRow;
        _install.Enabled = !_busy && row is not null;
        _remove.Enabled = !_busy && row is { IsInstalled: true };
        _sample.Enabled = !_busy && row is { IsInstalled: true };
        _syncSapi.Enabled = !_busy;
        _refresh.Enabled = !_busy;
        _cancel.Enabled = _busy;
    }

    private bool ConfirmLicence(CatalogRow row)
    {
        string note = row.Engine switch
        {
            VoiceEngine.Supertonic =>
                "Supertonic 3 model weights are distributed by Supertone, Inc. under the OpenRAIL-M licence.",
            VoiceEngine.Piper =>
                $"Phonikud diacritizer is MIT; this voice is licensed under {row.LicenceName}" +
                (row.LicenceRestrictive ? " (non-commercial restriction applies to audio)." : "."),
            VoiceEngine.Kokoro =>
                "Kokoro 82M weights and Misaki English / CJK lexicons are Apache-2.0 / MIT.",
            VoiceEngine.Phonon =>
                "Phonon 31M weights and voice prompts are Apache-2.0.",
            VoiceEngine.BlueTts =>
                "BlueTTS V3 weights are MIT; polyg2p and optional RenikudPlus Hebrew G2P are Apache-2.0.",
            _ => $"Licence: {row.LicenceName}",
        };

        string urlLine = string.IsNullOrWhiteSpace(row.LicenceUrl) ? "" : $"\nSource: {row.LicenceUrl}\n";
        var dr = MessageBox.Show(
            this,
            $"Download and install {row.DisplayName} ({Voices.EngineDisplayName(row.Engine)})?\n\n" +
            $"{note}{urlLine}\n" +
            $"Download / size: {row.SizeSummary}\n" +
            "Every file is verified with SHA-256 before moving into place.",
            "Confirm voice download & licence",
            MessageBoxButtons.YesNo,
            row.LicenceRestrictive ? MessageBoxIcon.Warning : MessageBoxIcon.Question);
        return dr == DialogResult.Yes;
    }

    private async Task InstallSelectedAsync()
    {
        var row = SelectedRow;
        if (row is null) return;
        if (!ConfirmLicence(row)) return;

        string baseDir = DataPaths.BaseDir;
        string modelsRoot = Path.Combine(baseDir, "models");
        bool x86ComHostExists = File.Exists(Registration.X86ComHostPathFor(baseDir));
        string preferredPrecision = DefaultPrecisionForHost(x86ComHostExists, EngineSettingsRegistry.Load().Precision);

        await RunBusyAsync($"Installing {row.DisplayName}…", async (log, bytes, ct) =>
        {
            bool ok = false;
            switch (row.Engine)
            {
                case VoiceEngine.Supertonic:
                {
                    if (_supertonicManifest is null)
                    {
                        log.Report("models-manifest.json not found beside the application.");
                        return;
                    }
                    var catalogVoice = row.SourceItem as SupertonicCatalogVoice
                        ?? SupertonicVoiceInstaller.FindVoice(_supertonicManifest, row.BareId);
                    if (catalogVoice is null)
                    {
                        log.Report($"Voice '{row.BareId}' not found in models-manifest.json.");
                        return;
                    }
                    var installer = new SupertonicVoiceInstaller(
                        modelsRoot,
                        m => new ModelDownloader(modelsRoot, m, DescribeLockHolders, maxConcurrency: 1));
                    var res = await installer.InstallAsync(catalogVoice, _supertonicManifest, log, bytes, ct);
                    log.Report(res.Message);
                    ok = res.Ok;
                    break;
                }
                case VoiceEngine.Piper:
                {
                    if (row.SourceItem is not PiperCatalogVoice pv || _piperCatalog is null) return;
                    var installer = new PiperVoiceInstaller(modelsRoot, m => new ModelDownloader(modelsRoot, m, DescribeLockHolders, maxConcurrency: 1));
                    var res = await installer.InstallAsync(pv, log, bytes, ct, _piperCatalog);
                    log.Report(res.Message);
                    ok = res.Ok;
                    break;
                }
                case VoiceEngine.Kokoro:
                {
                    if (row.SourceItem is not KokoroCatalogVoice kv || _kokoroCatalog is null) return;
                    var installer = new KokoroVoiceInstaller(modelsRoot, m => new ModelDownloader(modelsRoot, m, DescribeLockHolders, maxConcurrency: 1));
                    // Always include Apache-2.0 Misaki Gold EN lexicon on Windows because the Windows ZIP ships zero espeak-ng.
                    var res = await installer.InstallAsync(
                        kv, _kokoroCatalog, precision: preferredPrecision, includeOptionalLexicon: true,
                        log: log, bytes: bytes, ct: ct);
                    log.Report(res.Message);
                    ok = res.Ok;
                    break;
                }
                case VoiceEngine.Phonon:
                {
                    if (row.SourceItem is not PhononCatalogVoice pv || _phononCatalog is null) return;
                    var installer = new PhononVoiceInstaller(modelsRoot, m => new ModelDownloader(modelsRoot, m, DescribeLockHolders, maxConcurrency: 1));
                    var res = await installer.InstallAsync(pv, _phononCatalog, log, bytes, ct, precision: preferredPrecision);
                    log.Report(res.Message);
                    ok = res.Ok;
                    break;
                }
                case VoiceEngine.BlueTts:
                {
                    if (row.SourceItem is not BlueTtsCatalogVoice bv || _blueTtsCatalog is null) return;
                    var installer = new BlueTtsVoiceInstaller(modelsRoot, m => new ModelDownloader(modelsRoot, m, DescribeLockHolders, maxConcurrency: 1));
                    var res = await installer.InstallAsync(
                        bv, _blueTtsCatalog, log, bytes, ct,
                        precision: preferredPrecision, includeHebrew: _includeBlueHebrew.Checked);
                    log.Report(res.Message);
                    ok = res.Ok;
                    break;
                }
            }

            if (ok)
            {
                await MeasurementStateStore.MarkNeedsMeasurementAsync(
                    DataPaths.MeasurementStateFilePath, row.QualifiedId, "downloaded", ct);
                log.Report("Marked voice as needing measurement on this machine.");

                log.Report("Syncing Windows SAPI 5 voice tokens…");
                int rc = await Task.Run(() => Registration.Register(msg => log.Report(msg)), ct);
                log.Report(rc == 0
                    ? "SAPI voice registration updated."
                    : $"SAPI voice registration returned code {rc} (click 'Sync SAPI Voices' to retry).");
            }
        });

        await ReloadCatalogsAsync();
        await MeasurementCoordinator.Shared.RefreshAsync();
        VoicesChanged?.Invoke();
    }

    private async Task RemoveSelectedAsync()
    {
        var row = SelectedRow;
        if (row is null || !row.IsInstalled) return;

        if (MessageBox.Show(
                this,
                $"Remove {row.DisplayName}?\n\nIf this is the last installed voice for {Voices.EngineDisplayName(row.Engine)}, its shared model weights will also be reclaimed.",
                "Remove voice",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning) != DialogResult.Yes)
            return;

        string baseDir = DataPaths.BaseDir;
        string modelsRoot = Path.Combine(baseDir, "models");

        await RunBusyAsync($"Removing {row.DisplayName}…", async (log, _, ct) =>
        {
            await Task.Run(() =>
            {
                try
                {
                    switch (row.Engine)
                    {
                        case VoiceEngine.Supertonic:
                            log.Report(new SupertonicVoiceInstaller(modelsRoot).Remove(row.BareId).Message);
                            break;
                        case VoiceEngine.Piper:
                            log.Report(new PiperVoiceInstaller(modelsRoot).Remove(row.BareId).Message);
                            break;
                        case VoiceEngine.Kokoro:
                            log.Report(new KokoroVoiceInstaller(modelsRoot).Remove(row.BareId).Message);
                            break;
                        case VoiceEngine.Phonon:
                            log.Report(new PhononVoiceInstaller(modelsRoot).Remove(row.BareId).Message);
                            break;
                        case VoiceEngine.BlueTts:
                            log.Report(new BlueTtsVoiceInstaller(modelsRoot).Remove(row.BareId).Message);
                            break;
                    }
                    MeasurementStateStore.TryRemoveVoice(DataPaths.MeasurementStateFilePath, row.QualifiedId, out string? _);
                }
                finally
                {
                    log.Report("Updating Windows SAPI 5 voice tokens…");
                    int rc = Registration.Register(msg => log.Report(msg));
                    log.Report(rc == 0 ? "SAPI voice registration updated." : $"SAPI sync exited with code {rc}.");
                }
            }, ct);
        });

        await ReloadCatalogsAsync();
        await MeasurementCoordinator.Shared.RefreshAsync();
        VoicesChanged?.Invoke();
    }

    private async Task SampleSelectedAsync()
    {
        var row = SelectedRow;
        if (row is null || !row.IsInstalled) return;
        string phrase = VoiceSampleText.ForLanguage(row.PrimaryIsoCode, tuneTest: false);

        await RunBusyAsync($"Sampling {row.DisplayName}…", async (log, _, ct) =>
        {
            await Task.Run(() => RenderHostProcess.Speak(row.QualifiedId, phrase, log, ct), ct);
        });
    }

    private async Task SyncSapiAsync()
    {
        await RunBusyAsync("Syncing Windows SAPI 5 voice tokens…", async (log, _, ct) =>
        {
            int rc = await Task.Run(() => Registration.Register(msg => log.Report(msg)), ct);
            log.Report(rc == 0 ? "SAPI voice tokens are up to date." : $"Registration exited with code {rc}.");
        });
        VoicesChanged?.Invoke();
    }

    private async Task RunBusyAsync(
        string initialStatus,
        Func<IProgress<string>, IProgress<DownloadProgress>, CancellationToken, Task> work)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _busy = true;
        _log.Clear();
        _progress.Value = 0;
        _status.Text = initialStatus;
        UpdateButtonStates();

        var log = new Progress<string>(msg =>
        {
            if (!IsDisposed && !Disposing)
                _log.AppendText(msg + Environment.NewLine);
        });
        var bytes = new Progress<DownloadProgress>(p =>
        {
            if (IsDisposed || Disposing) return;
            long total = p.OverallBytesTotal > 0 ? p.OverallBytesTotal : p.BytesTotal;
            long recv = p.OverallBytesTotal > 0 ? p.OverallBytesReceived : p.BytesReceived;
            if (total > 0)
            {
                int pct = (int)Math.Clamp(recv * 100 / total, 0, 100);
                _progress.Value = pct;
                _status.Text = $"{Path.GetFileName(p.Path)}: {pct}% ({recv / (1024 * 1024)} / {total / (1024 * 1024)} MB)";
            }
        });

        try
        {
            await work(log, bytes, ct);
            if (!IsDisposed && !Disposing) _status.Text = "Done.";
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed && !Disposing) _status.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
            {
                _log.AppendText($"ERROR: {ex.Message}{Environment.NewLine}");
                _status.Text = "Failed — see log.";
            }
        }
        finally
        {
            _busy = false;
            if (!IsDisposed && !Disposing)
            {
                _progress.Value = 0;
                UpdateButtonStates();
            }
        }
    }

    /// <summary>
    /// Resolve the default model precision on Windows. The Launcher runs as win-x64,
    /// so <see cref="Environment.Is64BitProcess"/> is always true even when the package
    /// ships an x86 COM host for 32-bit SAPI clients. When <paramref name="x86ComHostExists"/>
    /// is true and <paramref name="configuredPrecision"/> is auto/unset, default to INT8 so
    /// 32-bit SAPI hosts stay well below their virtual-address limit.
    /// </summary>
    internal static string DefaultPrecisionForHost(bool x86ComHostExists, string? configuredPrecision)
    {
        if (!string.IsNullOrWhiteSpace(configuredPrecision))
        {
            string norm = configuredPrecision.Trim().ToLowerInvariant();
            if (norm == EngineCapabilities.PrecisionInt8) return EngineCapabilities.PrecisionInt8;
            if (norm == EngineCapabilities.PrecisionFp32) return EngineCapabilities.PrecisionFp32;
        }
        return x86ComHostExists
            ? EngineCapabilities.PrecisionInt8
            : EngineCapabilities.PrecisionAuto;
    }

    private static string? DescribeLockHolders(string path)
    {
        if (LockProbe.IsWritable(path)) return null;
        var holders = LockProbe.GetHolders(path);
        return holders.Count > 0
            ? string.Join(", ", holders.Select(h => $"{h.FriendlyName} (PID {h.Pid})"))
            : "(unknown processes)";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            MeasurementCoordinator.Shared.SnapshotChanged -= OnMeasurementSnapshotChanged;
            try { _disposeCts.Cancel(); } catch { }
            _disposeCts.Dispose();
            var prev = Interlocked.Exchange(ref _reloadCts, null);
            try { prev?.Cancel(); } catch { }
            prev?.Dispose();
            try { _cts?.Cancel(); } catch { }
            _cts?.Dispose();
            _cts = null;
        }
        base.Dispose(disposing);
        if (disposing)
        {
            _gdi.Dispose();
        }
    }
}
