using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Updates;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui.Views.About;

/// <summary>
/// Updates and storage-cleanup panel hosted in <see cref="AboutTab"/>.
/// </summary>
internal sealed class UpdatesMaintenancePanel : UserControl
{
    private static readonly (string Mode, string Label)[] ModeChoices =
    [
        (UpdateModes.Notify, "Check automatically and ask before updating"),
        (UpdateModes.Auto, "Update automatically when idle (AppImage)"),
        (UpdateModes.Off, "Off (manual checks only)"),
    ];

    private static readonly (int Hours, string Label)[] IntervalChoices =
    [
        (24, "Every day"),
        (72, "Every 3 days"),
        (168, "Every week"),
    ];

    private readonly DaemonClient _client;
    private readonly AboutViewModel _vm;
    private readonly TextBlock _updateStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _hygieneStatus = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
    private readonly Button _checkBtn = new() { Content = "Check for updates" };
    private readonly Button _applyBtn = new() { Content = "Update & restart", IsVisible = false };
    private readonly Button _releaseBtn = new() { Content = "Open release page", IsVisible = false };
    private readonly Button _previewHygieneBtn = new() { Content = "Preview cleanup" };
    private readonly Button _runHygieneBtn = new() { Content = "Clean up old files" };
    private readonly ComboBox _modeBox = new() { MinWidth = 200, MaxWidth = 380 };
    private readonly ComboBox _intervalBox = new() { MinWidth = 140, MaxWidth = 240 };
    private readonly CheckBox _prereleaseBox = Controls.Ui.CheckBox("Include pre-release builds");
    private readonly CheckBox _autoCleanBox = Controls.Ui.CheckBox("Clean up leftover caches and backups automatically after updates", isChecked: true);
    private readonly CheckBox _keepRollbackBox = Controls.Ui.CheckBox("Keep previous AppImage backup after updating");
    private readonly TextBlock _saveNote = new() { Opacity = 0.75, TextWrapping = TextWrapping.Wrap };

    private UpdateCheckResult? _lastUpdate;
    private bool _loadingOptions;

    public UpdatesMaintenancePanel(DaemonClient client, AboutViewModel vm)
    {
        _client = client;
        _vm = vm;

        _modeBox.ItemsSource = ModeChoices.Select(c => c.Label).ToList();
        _modeBox.ItemTemplate = new FuncDataTemplate<string>((s, _) => new TextBlock
        {
            Text = s ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        _intervalBox.ItemsSource = IntervalChoices.Select(c => c.Label).ToList();
        _intervalBox.ItemTemplate = new FuncDataTemplate<string>((s, _) => new TextBlock
        {
            Text = s ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        _modeBox.SelectedIndex = 0;
        _intervalBox.SelectedIndex = 0;

        _checkBtn.Click += async (_, _) => await CheckNowAsync();
        _applyBtn.Click += async (_, _) => await ApplyNowAsync();
        _releaseBtn.Click += (_, _) =>
        {
            if (_lastUpdate?.ReleaseUrl is { Length: > 0 } url)
                UpdateBanner.OpenExternalUrl(url);
        };
        _previewHygieneBtn.Click += async (_, _) => await RunHygieneAsync(dryRun: true);
        _runHygieneBtn.Click += async (_, _) => await RunHygieneAsync(dryRun: false);

        _modeBox.SelectionChanged += async (_, _) => await SaveUpdateOptionsAsync();
        _intervalBox.SelectionChanged += async (_, _) => await SaveUpdateOptionsAsync();
        _prereleaseBox.IsCheckedChanged += async (_, _) => await SaveUpdateOptionsAsync();
        _autoCleanBox.IsCheckedChanged += async (_, _) => await SaveUpdateOptionsAsync();
        _keepRollbackBox.IsCheckedChanged += async (_, _) => await SaveUpdateOptionsAsync();

        var updateButtons = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var b in new Control[] { _checkBtn, _applyBtn, _releaseBtn })
        {
            b.Margin = new Thickness(0, 0, 8, 4);
            updateButtons.Children.Add(b);
        }

        var hygieneButtons = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var b in new Control[] { _previewHygieneBtn, _runHygieneBtn })
        {
            b.Margin = new Thickness(0, 0, 8, 4);
            hygieneButtons.Children.Add(b);
        }

        var updatesLabel = Controls.Ui.Label("Updates:");
        updatesLabel.Margin = new Thickness(0, 2, 8, 2);
        _modeBox.Margin = new Thickness(0, 2, 12, 2);
        var freqLabel = Controls.Ui.Label("Frequency:");
        freqLabel.Margin = new Thickness(0, 2, 8, 2);
        _intervalBox.Margin = new Thickness(0, 2, 0, 2);

        var modeRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { updatesLabel, _modeBox, freqLabel, _intervalBox },
        };

        Content = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 128, 128, 128)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Updates & file hygiene", FontWeight = FontWeight.SemiBold, FontSize = 15, TextWrapping = TextWrapping.Wrap },
                    _updateStatus,
                    updateButtons,
                    modeRow,
                    _prereleaseBox,
                    _autoCleanBox,
                    _keepRollbackBox,
                    _saveNote,
                    new Separator(),
                    new TextBlock { Text = "Storage cleanup", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    _hygieneStatus,
                    hygieneButtons,
                },
            },
        };
    }

    public async Task LoadAsync()
    {
        var (current, root, cachedUpdate) = await _vm.LoadAsync();
        if (!current) return;

        if (root is not null)
            ApplyLoadedOptions(root);

        if (cachedUpdate is not null)
            ApplyUpdateStatus(cachedUpdate);
        else
            _updateStatus.Text = "Connect to the daemon to check for updates.";
    }

    private void ApplyLoadedOptions(JsonObject root)
    {
        _loadingOptions = true;
        try
        {
            var upd = root[SettingsSchema.UpdatesKey] as JsonObject;
            string mode = UpdateModes.Normalize(upd?.String("Mode"));
            int interval = (int)(upd?.Number("CheckIntervalHours") ?? UpdateOptions.DefaultCheckIntervalHours);
            bool pre = upd?.Bool("IncludePrereleases") ?? false;
            bool autoClean = upd?.Bool("AutoCleanupAfterUpdate") ?? true;
            bool keepBak = upd?.Bool("KeepRollbackBackup") ?? false;

            int modeIdx = Array.FindIndex(ModeChoices, c => c.Mode == mode);
            _modeBox.SelectedIndex = modeIdx >= 0 ? modeIdx : 0;

            int intIdx = Array.FindIndex(IntervalChoices, c => c.Hours == interval);
            _intervalBox.SelectedIndex = intIdx >= 0 ? intIdx : 0;

            _prereleaseBox.IsChecked = pre;
            _autoCleanBox.IsChecked = autoClean;
            _keepRollbackBox.IsChecked = keepBak;
        }
        catch { /* leave defaults */ }
        finally { _loadingOptions = false; }
    }

    private async Task SaveUpdateOptionsAsync()
    {
        if (_loadingOptions || string.IsNullOrWhiteSpace(_vm.SettingsPath)) return;

        int mIdx = Math.Clamp(_modeBox.SelectedIndex, 0, ModeChoices.Length - 1);
        int iIdx = Math.Clamp(_intervalBox.SelectedIndex, 0, IntervalChoices.Length - 1);
        string mode = ModeChoices[mIdx].Mode;
        int intervalHours = IntervalChoices[iIdx].Hours;
        bool prerelease = _prereleaseBox.IsChecked == true;
        bool autoClean = _autoCleanBox.IsChecked != false;
        bool keepRollback = _keepRollbackBox.IsChecked == true;

        try
        {
            await _vm.SaveOptionsAsync(root =>
            {
                var upd = root[SettingsSchema.UpdatesKey] as JsonObject ?? new JsonObject();
                upd["Mode"] = mode;
                upd["CheckIntervalHours"] = intervalHours;
                upd["IncludePrereleases"] = prerelease;
                upd["AutoCleanupAfterUpdate"] = autoClean;
                upd["KeepRollbackBackup"] = keepRollback;
                root[SettingsSchema.UpdatesKey] = upd;
                return true;
            });
            _saveNote.Text = "Update preferences saved.";
        }
        catch (Exception ex)
        {
            _saveNote.Text = $"Could not save update preferences: {ex.Message}";
        }
    }

    private async Task CheckNowAsync()
    {
        _checkBtn.IsEnabled = false;
        _updateStatus.Text = "Checking GitHub for updates...";
        try
        {
            var resp = await _client.SendAsync(new Request { Verb = RequestVerb.UpdateCheck, Force = true });
            if (resp?.Update is { } u)
                ApplyUpdateStatus(u);
            else
                _updateStatus.Text = resp?.Error ?? "Could not reach the daemon.";
        }
        finally { _checkBtn.IsEnabled = true; }
    }

    private async Task ApplyNowAsync()
    {
        _applyBtn.IsEnabled = false;
        _checkBtn.IsEnabled = false;
        _updateStatus.Text = "Starting update...";
        try
        {
            var final = await _client.SendStreamingAsync(
                new Request { Verb = RequestVerb.UpdateApply, AcceptLicence = true },
                reply =>
                {
                    if (reply.UpdateProgress is { } p)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            _updateStatus.Text = !string.IsNullOrWhiteSpace(p.Message)
                                ? p.Message
                                : p.BytesTotal > 0
                                    ? $"Downloading update: {p.BytesReceived / (1024.0 * 1024.0):F1} / {p.BytesTotal / (1024.0 * 1024.0):F1} MB"
                                    : p.Stage;
                        });
                    }
                });

            if (final is null)
                _updateStatus.Text = "Daemon restarted to complete the update.";
            else if (!final.Ok)
                _updateStatus.Text = $"Update failed: {final.Error}";
            else
                _updateStatus.Text = final.Update?.StatusMessage ?? final.Notice ?? "Updated.";
        }
        finally
        {
            _applyBtn.IsEnabled = true;
            _checkBtn.IsEnabled = true;
        }
    }

    private async Task RunHygieneAsync(bool dryRun)
    {
        _previewHygieneBtn.IsEnabled = false;
        _runHygieneBtn.IsEnabled = false;
        _hygieneStatus.Text = dryRun ? "Scanning store..." : "Cleaning leftover files...";
        try
        {
            var resp = await _client.SendAsync(new Request { Verb = RequestVerb.Hygiene, DryRun = dryRun });
            if (resp?.Hygiene is { } r)
            {
                string lines = r.Items.Count == 0
                    ? r.Summary
                    : r.Summary + "\n" + string.Join("\n", r.Items.Take(8).Select(i => $"• {Path.GetFileName(i.Path)} ({i.Reason})"))
                      + (r.Items.Count > 8 ? $"\n• …and {r.Items.Count - 8} more" : "");
                _hygieneStatus.Text = lines;
            }
            else
            {
                _hygieneStatus.Text = resp?.Error ?? "Could not run cleanup.";
            }
        }
        finally
        {
            _previewHygieneBtn.IsEnabled = true;
            _runHygieneBtn.IsEnabled = true;
        }
    }

    private void ApplyUpdateStatus(UpdateCheckResult u)
    {
        _lastUpdate = u;
        _updateStatus.Text = u.Ok
            ? (u.StatusMessage ?? $"Running {u.CurrentVersion}.")
            : $"Update check failed: {u.Error}";
        _applyBtn.IsVisible = u.Ok && u.UpdateAvailable && u.CanSelfUpdate;
        _releaseBtn.IsVisible = u.Ok && !string.IsNullOrWhiteSpace(u.ReleaseUrl);
    }
}
