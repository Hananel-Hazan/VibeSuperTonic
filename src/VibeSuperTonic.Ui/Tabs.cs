using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VibeSuperTonic.Core.Diagnostics;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Ui.ViewModels;
using VibeSuperTonic.Ui.Views.About;
using VibeSuperTonic.Ui.Views.Status;

namespace VibeSuperTonic.Ui;

/// <summary>
/// Compatibility forwarding alias consolidating UI primitives onto <see cref="Controls.Ui"/>.
/// </summary>
internal static class Ui
{
    public static TextBlock Label(string text) => Controls.Ui.Label(text);
    public static TextBlock Body(string text = "") => Controls.Ui.Body(text);
    public static StackPanel Page(params Control[] children) => Controls.Ui.Page(children);
}

/// <summary>
/// Daemon status, effective config, copyable diagnostics, and live <see cref="DiagnosticsPanel"/>.
/// </summary>
public sealed class StatusTab : UserControl
{
    private readonly ReaderTab _reader;
    private readonly StatusViewModel _vm;
    private readonly SelectableTextBlock _body = Controls.Ui.SelectableReadOnly();
    private readonly TextBlock _copyStatus = Controls.Ui.Label("");

    public StatusTab(DaemonClient client, ReaderTab reader)
    {
        _reader = reader;
        _vm = new StatusViewModel(client);

        AutomationProperties.SetName(_body, "Daemon status summary");

        var refresh = new Button { Content = "Refresh", Margin = new Thickness(0, 2, 8, 2) };
        refresh.Click += async (_, _) => await RefreshAsync();

        var copy = new Button { Content = "Copy diagnostics", Margin = new Thickness(0, 2, 8, 2) };
        AutomationProperties.SetName(copy, "Copy status diagnostics to clipboard");
        copy.Click += async (_, _) => await CopyStatusAsync();

        _copyStatus.Margin = new Thickness(0, 2, 0, 2);
        var actionBar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { refresh, copy, _copyStatus },
        };

        Content = new ScrollViewer
        {
            Content = Controls.Ui.Page(actionBar, _body, new Separator(), new DiagnosticsPanel(client)),
        };

        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    internal SelectableTextBlock BodyForTest => _body;
    internal TextBlock CopyStatusForTest => _copyStatus;

    internal static string FormatBenchmarkSummary(BenchmarkSummary b) =>
        StatusFormatter.FormatBenchmarkSummary(b);

    internal async Task CopyStatusAsync()
    {
        string text = _body.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            _copyStatus.Text = "Nothing to copy yet.";
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            _copyStatus.Text = "Clipboard unavailable — select and copy the text below.";
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            _copyStatus.Text = "Copied status diagnostics to clipboard.";
        }
        catch (Exception ex)
        {
            _copyStatus.Text = $"Could not copy diagnostics: {ex.Message}";
        }
    }

    private async Task RefreshAsync()
    {
        var (stillCurrent, status, config, voices) = await _vm.FetchSnapshotAsync();
        if (!stillCurrent) return;

        if (status is null || config is null)
        {
            _body.Text = "no daemon is running.\n\n"
                       + "the next hotkey press starts one; this window reconnects by itself.";
            return;
        }

        _body.Text = StatusFormatter.FormatStatusBody(status, config, voices, _reader.LastPaintLatencyMs);
    }
}

/// <summary>What this is, how it is driven, and update/hygiene controls.</summary>
public sealed class AboutTab : UserControl
{
    private readonly AboutViewModel _vm;
    private readonly UpdatesMaintenancePanel? _updatesPanel;

    internal UpdatesMaintenancePanel? UpdatesPanelForTest => _updatesPanel;

    public AboutTab(DaemonClient? client = null)
    {
        _vm = new AboutViewModel(client);
        string version = AppVersion.Current();

        var page = Controls.Ui.Page(
            new TextBlock { Text = "VibeSuperTonic", FontSize = 20, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });

        if (client is not null)
        {
            _updatesPanel = new UpdatesMaintenancePanel(client, _vm);
            page.Children.Add(_updatesPanel);
            page.Children.Add(new Separator());
            AttachedToVisualTree += async (_, _) => await _updatesPanel.LoadAsync();
        }

        page.Children.Add(Controls.Ui.Body($"""
                    Reads what you select, out loud, in a neural voice that runs entirely on
                    this machine. Nothing is sent anywhere.

                    window      {version}

                    Select text anywhere and press the hotkey. The engine loads itself on the
                    first press and stays resident afterwards; nothing starts at login unless
                    you ran ./install.sh --autostart.

                    This window is a client. Everything it does, `vst-ctl` does too — and
                    the tray icon belongs to the engine, so it is there whether this window
                    is open or not.

                    SPEED. The engine measures this machine and uses what it measured:
                    `vst-ctl benchmark`, or the button on the Tune tab, tries every thread
                    count worth trying and keeps the whole table in data/benchmark.json. It
                    applies to the next thing you ask it to read — no restart.

                    An NVIDIA GPU can do the work instead, and on the machine this was
                    developed on it takes the wait before the first word from 802 ms to
                    77 ms. It is not in the download: run ./install-gpu.sh once, which
                    fetches about 3.1 GB, then benchmark again. An Intel GPU can too, through
                    ./install-openvino.sh (about 64 MB; not yet measured on Intel hardware).
                    Any other GPU with a Vulkan driver, AMD above all, can through
                    ./install-webgpu.sh (about 25 MB; needs libvulkan1 and a Vulkan driver,
                    not yet measured on AMD hardware), and the Status tab points an AMD
                    machine at it. ON BATTERY THE ENGINE STAYS
                    ON THE CPU — a discrete GPU is the difference between a laptop that
                    lasts an afternoon and one that does not — unless you set GpuOnBattery.
                    The Status tab says which is in force and why.

                    LICENCES. The program's own source is MIT. The Linux packages (since
                    0.2.11) are GPL-3.0-or-later as a whole, because they include espeak-ng;
                    see LICENSE-PHONEMIZER.txt. Linux packages also include the Apache-2.0
                    polyg2p G2P library for BlueTTS (see LICENSE-POLYG2P.txt). No voice models
                    are shipped in the package: Supertonic downloads on first run under
                    Supertone's OpenRAIL-M licence (LICENSE-MODELS.txt), Piper voices each
                    carry their own licence, Kokoro 82M and Phonon 31M download on demand
                    under Apache-2.0, and BlueTTS V3 downloads on demand (MIT acoustic graphs,
                    OpenRAIL-M vocoder, CC BY 4.0 voices, optional Apache-2.0 / CC BY 4.0
                    RenikudPlus Hebrew G2P) — all shown to you before download in the Voices tab.

                    https://github.com/Hananel-Hazan/VibeSuperTonic
                    """));

        Content = new ScrollViewer { Content = page };
    }
}
