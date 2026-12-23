using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;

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
///
/// <para>Shows all 8 canonical actions and adapts live editing to the desktop:
/// Plasma 6 / GNOME 48+ native portal v2 <c>ConfigureShortcuts</c> (live, no
/// logout, sandbox-safe); unsandboxed Cinnamon live <c>gsettings</c> via
/// <c>keybindings.sh --set</c>; legacy unsandboxed KDE opening
/// <c>systemsettings kcm_keys</c>; and sandboxed non-portal desktops showing
/// a copyable <c>sandbox-setup.sh bind --set …</c> command.</para>
/// </summary>
public sealed class ShortcutsTab : UserControl
{
    private readonly DaemonClient _client;
    private readonly ComboBox _mode = new() { Width = 140, ItemsSource = SettingsSchema.ShortcutsModes };
    private readonly Button _saveMode = new() { Content = "Apply mode" };
    private readonly CheckBox _autostart = new() { Content = "Start VibeSuperTonic engine automatically at login" };
    private readonly TextBlock _summary = Ui.Label("");
    private readonly TextBlock _status = Ui.Label("");
    private readonly StackPanel _actionBar = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel _bindingsList = new() { Spacing = 6 };
    private readonly TextBox _setupCommandBox = new() { IsReadOnly = true, IsVisible = false };
    private readonly Button _copyCommand = new() { Content = "Copy setup command", IsVisible = false };

    private string? _settingsPath;
    private ShortcutsPayload? _lastPayload;
    private int _refreshSeq;
    private bool _loading;

    public ShortcutsTab(DaemonClient client)
    {
        _client = client;

        AutomationProperties.SetName(_mode, "Shortcuts mode");
        AutomationProperties.SetName(_autostart, "Start engine automatically at login");
        AutomationProperties.SetName(_setupCommandBox, "Host setup command");

        var refresh = new Button { Content = "Refresh" };
        refresh.Click += async (_, _) => await RefreshAsync();
        _saveMode.Click += async (_, _) => await SaveModeAsync();
        _autostart.IsCheckedChanged += async (_, _) =>
        {
            if (_loading) return;
            await ToggleAutostartAsync(_autostart.IsChecked == true);
        };
        _copyCommand.Click += async (_, _) => await CopySetupCommandAsync();

        var modeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Shortcuts mode:", VerticalAlignment = VerticalAlignment.Center },
                _mode,
                _saveMode,
                refresh,
            },
        };

        Content = new ScrollViewer
        {
            Content = Ui.Page(
                new TextBlock { Text = "Global shortcuts & login autostart", FontSize = 16, FontWeight = FontWeight.SemiBold },
                Ui.Label("Choose how global hotkeys are registered so portal and desktop shortcuts never double-fire."),
                modeRow,
                _summary,
                _actionBar,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { _setupCommandBox, _copyCommand },
                },
                new Separator(),
                new TextBlock { Text = "Actions", FontWeight = FontWeight.SemiBold },
                _bindingsList,
                new Separator(),
                new TextBlock { Text = "Login autostart", FontWeight = FontWeight.SemiBold },
                _autostart,
                _status),
        };

        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    /// <summary>Decide which editing affordance applies to <paramref name="payload"/>.</summary>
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
        int seq = ++_refreshSeq;
        var cfg = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
        if (seq != _refreshSeq) return;
        if (cfg is null)
        {
            _summary.Text = "No daemon is running — connect or press a hotkey to view shortcuts.";
            _actionBar.Children.Clear();
            _bindingsList.Children.Clear();
            _setupCommandBox.IsVisible = false;
            _copyCommand.IsVisible = false;
            return;
        }
        if (cfg.Config is { DataDir: { Length: > 0 } dir })
            _settingsPath = Path.Combine(dir, "settings.json");

        var reply = await _client.SendAsync(new Request { Verb = RequestVerb.Shortcuts });
        if (seq != _refreshSeq) return;
        if (reply?.Shortcuts is not { } payload)
        {
            _summary.Text = reply?.Error ?? "No daemon is running — connect or press a hotkey to view shortcuts.";
            _actionBar.Children.Clear();
            _bindingsList.Children.Clear();
            _setupCommandBox.IsVisible = false;
            _copyCommand.IsVisible = false;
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

        switch (surface)
        {
            case ShortcutEditSurface.PortalV2Configure:
            {
                var btn = new Button { Content = "Configure shortcuts…" };
                btn.Click += async (_, _) => await ConfigurePortalAsync();
                _actionBar.Children.Add(btn);
                break;
            }
            case ShortcutEditSurface.PortalV1Bind:
            {
                var btn = new Button { Content = "Bind shortcuts via portal…" };
                btn.Click += async (_, _) => await ConfigurePortalAsync();
                _actionBar.Children.Add(btn);
                break;
            }
            case ShortcutEditSurface.LegacyKdeSystemSettings:
            {
                var btn = new Button { Content = "Open KDE Shortcuts…" };
                btn.Click += (_, _) => LaunchKdeShortcuts();
                _actionBar.Children.Add(btn);
                break;
            }
            case ShortcutEditSurface.SandboxedHostCommand:
            {
                string cmd = string.IsNullOrWhiteSpace(payload.SetupCommand)
                    ? "sandbox-setup.sh bind --set Read=Ctrl+`"
                    : $"{payload.SetupCommand} --set Read=Ctrl+`";
                _setupCommandBox.Text = cmd;
                _setupCommandBox.Width = 520;
                _setupCommandBox.IsVisible = true;
                _copyCommand.IsVisible = true;
                break;
            }
            case ShortcutEditSurface.CinnamonLiveEdit:
            {
                var resetBtn = new Button { Content = "Reset all to defaults" };
                resetBtn.Click += async (_, _) => await SendConfigureCommandAsync("reset");
                _actionBar.Children.Add(resetBtn);
                break;
            }
        }

        _bindingsList.Children.Clear();
        foreach (var entry in payload.Bindings)
        {
            var row = new DockPanel { LastChildFill = true };
            var label = new TextBlock
            {
                Text = entry.Label,
                Width = 180,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.SetValue(DockPanel.DockProperty, Dock.Left);
            row.Children.Add(label);

            if (surface == ShortcutEditSurface.CinnamonLiveEdit)
            {
                var box = new TextBox { Width = 190, Text = entry.Trigger, Margin = new Thickness(8, 0) };
                AutomationProperties.SetName(box, $"Shortcut for {entry.Label}");
                box.SetValue(DockPanel.DockProperty, Dock.Left);

                var apply = new Button { Content = "Set" };
                apply.SetValue(DockPanel.DockProperty, Dock.Left);
                string actionId = entry.Id;
                apply.Click += async (_, _) =>
                {
                    string val = box.Text?.Trim() ?? "";
                    if (val.Length == 0) { _status.Text = "Enter a shortcut first."; return; }
                    await SendConfigureCommandAsync($"set:{actionId}={val}");
                };
                row.Children.Add(box);
                row.Children.Add(apply);
            }
            else
            {
                var triggerText = new TextBlock
                {
                    Text = entry.Trigger,
                    Width = 170,
                    FontFamily = new FontFamily("monospace"),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                triggerText.SetValue(DockPanel.DockProperty, Dock.Left);
                row.Children.Add(triggerText);
            }

            row.Children.Add(new TextBlock
            {
                Text = $"default: {entry.DefaultTrigger}   (vst-ctl {entry.CtlCommandArgs})",
                Opacity = 0.65,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            _bindingsList.Children.Add(row);
        }
    }

    private async Task SaveModeAsync()
    {
        if (_settingsPath is null)
        {
            _status.Text = "Cannot save ShortcutsMode: daemon did not report data directory.";
            return;
        }
        string mode = (_mode.SelectedItem as string) ?? "auto";
        try
        {
            var root = SettingsFile.Read(_settingsPath);
            root.Set(SettingsSchema.ShortcutsModeKey, JsonValue.Create(mode));
            SettingsFile.Write(_settingsPath, root);
        }
        catch (Exception ex)
        {
            _status.Text = $"Could not save ShortcutsMode: {ex.Message}";
            return;
        }

        await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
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
