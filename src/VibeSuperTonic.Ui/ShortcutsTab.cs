using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Ui.ViewModels;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Pure view-model decision for which editing action <see cref="ShortcutsTab"/>
/// presents given the daemon's <see cref="ShortcutsPayload"/>.
/// </summary>
public enum ShortcutEditSurface
{
    PortalV2Configure,
    PortalV1Bind,
    CinnamonLiveEdit,
    LegacyKdeSystemSettings,
    SandboxedHostCommand,
    DesktopReadOnly,
}

/// <summary>
/// Global keyboard shortcuts and login autostart tab.
/// </summary>
public sealed class ShortcutsTab : UserControl
{
    private readonly DaemonClient _client;
    private readonly ShortcutsViewModel _vm;
    private readonly ComboBox _mode = new() { MinWidth = 140, ItemsSource = SettingsSchema.ShortcutsModes };
    private readonly Button _saveMode = new() { Content = "Apply mode" };
    private readonly CheckBox _autostart = Controls.Ui.CheckBox("Start VibeSuperTonic engine automatically at login");
    private readonly TextBlock _summary = Controls.Ui.Label("");
    private readonly TextBlock _status = Controls.Ui.Label("");
    private readonly WrapPanel _actionBar = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _bindingsList = new() { Spacing = 6 };
    private readonly TextBox _setupCommandBox = new() { IsReadOnly = true, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _copyCommand = new() { Content = "Copy setup command", IsVisible = false };
    private readonly TextBlock _setupCommandHint = new()
    {
        IsVisible = false,
        Opacity = 0.65,
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Text = "Registers all default shortcuts. To change one key, append --set 'Read=Ctrl+Alt+R' (keep single quotes around keys like ` or ~).",
    };

    private ShortcutsPayload? _lastPayload;
    private bool _loading;

    public ShortcutsTab(DaemonClient client)
    {
        _client = client;
        _vm = new ShortcutsViewModel(client);

        AutomationProperties.SetName(_mode, "Shortcuts mode");
        AutomationProperties.SetName(_autostart, "Start engine automatically at login");
        AutomationProperties.SetName(_setupCommandBox, "Host setup command");

        _mode.ItemTemplate = new FuncDataTemplate<string>((s, _) => new TextBlock
        {
            Text = s ?? "",
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var refresh = new Button { Content = "Refresh" };
        refresh.Click += async (_, _) => await RefreshAsync();
        _saveMode.Click += async (_, _) => await SaveModeAsync();
        _autostart.IsCheckedChanged += async (_, _) =>
        {
            if (_loading) return;
            await ToggleAutostartAsync(_autostart.IsChecked == true);
        };
        _copyCommand.Click += async (_, _) => await CopySetupCommandAsync();

        var modeLabel = new TextBlock
        {
            Text = "Shortcuts mode:",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 8, 2),
        };
        _mode.Margin = new Thickness(0, 2, 8, 2);
        _saveMode.Margin = new Thickness(0, 2, 8, 2);
        refresh.Margin = new Thickness(0, 2, 0, 2);

        var modeRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { modeLabel, _mode, _saveMode, refresh },
        };

        var setupGrid = new Grid
        {
            ColumnSpacing = 8,
            ColumnDefinitions =
            {
                new ColumnDefinition(1, GridUnitType.Star),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        Grid.SetColumn(_setupCommandBox, 0);
        Grid.SetColumn(_copyCommand, 1);
        setupGrid.Children.Add(_setupCommandBox);
        setupGrid.Children.Add(_copyCommand);

        Content = new ScrollViewer
        {
            Content = Controls.Ui.Page(
                new TextBlock { Text = "Global shortcuts & login autostart", FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                Controls.Ui.Label("Choose how global hotkeys are registered so portal and desktop shortcuts never double-fire."),
                modeRow,
                _summary,
                _actionBar,
                setupGrid,
                _setupCommandHint,
                new Separator(),
                new TextBlock { Text = "Actions", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                _bindingsList,
                new Separator(),
                new TextBlock { Text = "Login autostart", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                _autostart,
                _status),
        };

        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    public static ShortcutEditSurface ChooseSurface(ShortcutsPayload payload)
    {
        bool sandboxed = !string.IsNullOrEmpty(payload.SandboxKind);
        if (payload.ActiveBackend == "portal" && payload.PortalVersion >= 2)
            return ShortcutEditSurface.PortalV2Configure;
        if (payload.ActiveBackend == "portal" && payload.PortalVersion == 1)
            return ShortcutEditSurface.PortalV1Bind;
        if (sandboxed)
            return ShortcutEditSurface.SandboxedHostCommand;
        if (string.Equals(payload.Desktop, "cinnamon", StringComparison.OrdinalIgnoreCase))
            return ShortcutEditSurface.CinnamonLiveEdit;
        if (string.Equals(payload.Desktop, "kde", StringComparison.OrdinalIgnoreCase))
            return ShortcutEditSurface.LegacyKdeSystemSettings;
        return ShortcutEditSurface.DesktopReadOnly;
    }

    public async Task RefreshAsync()
    {
        var (current, offline, payload, error) = await _vm.RefreshAsync();
        if (!current) return;

        if (offline || payload is null)
        {
            _summary.Text = error ?? "No daemon is running — connect or press a hotkey to view shortcuts.";
            _actionBar.Children.Clear();
            _bindingsList.Children.Clear();
            _setupCommandBox.IsVisible = false;
            _copyCommand.IsVisible = false;
            _setupCommandHint.IsVisible = false;
            return;
        }

        ApplyPayload(payload);
    }

    internal void ApplyPayload(ShortcutsPayload payload)
    {
        _lastPayload = payload;
        var surface = ChooseSurface(payload);

        _loading = true;
        try
        {
            _mode.SelectedItem = SettingsSchema.ShortcutsModes.Contains(payload.Mode) ? payload.Mode : "auto";
            _autostart.IsChecked = payload.AutostartEnabled;
        }
        finally
        {
            _loading = false;
        }

        string sandboxLabel = string.IsNullOrEmpty(payload.SandboxKind) ? "unsandboxed" : payload.SandboxKind;
        _summary.Text = $"Backend: {payload.ActiveBackend} · Portal: v{payload.PortalVersion} · "
                      + $"Desktop: {payload.Desktop} ({sandboxLabel}) · Autostart: {payload.AutostartBackend}\n"
                      + payload.StatusNote;

        _actionBar.Children.Clear();
        _setupCommandBox.IsVisible = false;
        _copyCommand.IsVisible = false;
        _setupCommandHint.IsVisible = false;

        switch (surface)
        {
            case ShortcutEditSurface.PortalV2Configure:
            {
                var btn = new Button { Content = "Configure shortcuts…", Margin = new Thickness(0, 2, 8, 2) };
                btn.Click += async (_, _) => await ConfigurePortalAsync();
                _actionBar.Children.Add(btn);
                break;
            }
            case ShortcutEditSurface.PortalV1Bind:
            {
                var btn = new Button { Content = "Bind shortcuts via portal…", Margin = new Thickness(0, 2, 8, 2) };
                btn.Click += async (_, _) => await ConfigurePortalAsync();
                _actionBar.Children.Add(btn);
                break;
            }
            case ShortcutEditSurface.LegacyKdeSystemSettings:
            {
                var btn = new Button { Content = "Open KDE Shortcuts…", Margin = new Thickness(0, 2, 8, 2) };
                btn.Click += (_, _) => LaunchKdeShortcuts();
                _actionBar.Children.Add(btn);
                break;
            }
            case ShortcutEditSurface.SandboxedHostCommand:
            {
                string cmd = string.IsNullOrWhiteSpace(payload.SetupCommand)
                    ? "sandbox-setup.sh bind"
                    : payload.SetupCommand.Trim();
                _setupCommandBox.Text = cmd;
                _setupCommandBox.IsVisible = true;
                _copyCommand.IsVisible = true;
                _setupCommandHint.IsVisible = true;
                break;
            }
            case ShortcutEditSurface.CinnamonLiveEdit:
            {
                var resetBtn = new Button { Content = "Reset all to defaults", Margin = new Thickness(0, 2, 8, 2) };
                resetBtn.Click += async (_, _) => await SendConfigureCommandAsync("reset");
                _actionBar.Children.Add(resetBtn);
                break;
            }
        }

        _bindingsList.Children.Clear();
        foreach (var entry in payload.Bindings)
        {
            var row = new Grid
            {
                ColumnSpacing = 8,
                ColumnDefinitions =
                {
                    new ColumnDefinition(1.2, GridUnitType.Star),
                    new ColumnDefinition(1.5, GridUnitType.Star),
                    new ColumnDefinition(2.0, GridUnitType.Star),
                },
            };

            var label = new TextBlock
            {
                Text = entry.Label,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(label, 0);
            row.Children.Add(label);

            if (surface == ShortcutEditSurface.CinnamonLiveEdit)
            {
                var box = new TextBox { MinWidth = 120, Text = entry.Trigger, Margin = new Thickness(0, 2, 6, 2) };
                AutomationProperties.SetName(box, $"Shortcut for {entry.Label}");
                var apply = new Button { Content = "Set", Margin = new Thickness(0, 2, 0, 2) };
                string actionId = entry.Id;
                apply.Click += async (_, _) =>
                {
                    string val = box.Text?.Trim() ?? "";
                    if (val.Length == 0) { _status.Text = "Enter a shortcut first."; return; }
                    await SendConfigureCommandAsync($"set:{actionId}={val}");
                };
                var editPanel = new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { box, apply },
                };
                Grid.SetColumn(editPanel, 1);
                row.Children.Add(editPanel);
            }
            else
            {
                var triggerText = new TextBlock
                {
                    Text = entry.Trigger,
                    FontFamily = new FontFamily("monospace"),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(triggerText, 1);
                row.Children.Add(triggerText);
            }

            var detailText = new TextBlock
            {
                Text = $"default: {entry.DefaultTrigger}   (vst-ctl {entry.CtlCommandArgs})",
                Opacity = 0.65,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetColumn(detailText, 2);
            row.Children.Add(detailText);
            _bindingsList.Children.Add(row);
        }
    }

    private async Task SaveModeAsync()
    {
        if (_vm.SettingsPath is null)
        {
            _status.Text = "Cannot save ShortcutsMode: daemon did not report data directory.";
            return;
        }
        string mode = (_mode.SelectedItem as string) ?? "auto";
        try
        {
            await _vm.SaveModeAsync(mode);
        }
        catch (Exception ex)
        {
            _status.Text = $"Could not save ShortcutsMode: {ex.Message}";
            return;
        }

        _status.Text = $"Saved ShortcutsMode = {mode}.";
        await RefreshAsync();
    }

    private async Task ConfigurePortalAsync()
    {
        _status.Text = "Opening desktop shortcut dialog…";
        await SendConfigureCommandAsync("configure");
    }

    private async Task ToggleAutostartAsync(bool enable)
    {
        _status.Text = enable ? "Enabling autostart…" : "Disabling autostart…";
        bool ok = await SendConfigureCommandAsync(enable ? "autostart:on" : "autostart:off");
        if (!ok)
        {
            _loading = true;
            try
            {
                _autostart.IsChecked = _lastPayload?.AutostartEnabled ?? !enable;
            }
            finally
            {
                _loading = false;
            }
        }
    }

    private async Task<bool> SendConfigureCommandAsync(string command)
    {
        var reply = await _client.SendAsync(new Request
        {
            Verb = RequestVerb.ShortcutsConfigure,
            Text = command,
        });
        if (reply is null)
        {
            _status.Text = "No daemon is running.";
            return false;
        }
        if (reply.Shortcuts is { } updated)
            ApplyPayload(updated);
        _status.Text = reply.Ok
            ? (reply.Notice ?? "Updated.")
            : (reply.Error ?? "Shortcut configuration failed.");
        return reply.Ok;
    }

    private void LaunchKdeShortcuts()
    {
        foreach (string exe in new[] { "systemsettings", "systemsettings5" })
        {
            try
            {
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
                psi.ArgumentList.Add("kcm_keys");
                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    _status.Text = $"Opened {exe} kcm_keys.";
                    return;
                }
            }
            catch { /* try next */ }
        }
        _status.Text = "Could not launch KDE System Settings (systemsettings kcm_keys).";
    }

    private async Task CopySetupCommandAsync()
    {
        string text = _setupCommandBox.Text ?? "";
        if (text.Length == 0) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            _status.Text = "Copy the command from the text box above.";
            return;
        }
        try
        {
            await clipboard.SetTextAsync(text);
            _status.Text = "Copied setup command to clipboard.";
        }
        catch (Exception ex)
        {
            _status.Text = $"Could not copy setup command: {ex.Message}";
        }
    }
}
