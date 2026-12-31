using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Ui.Services;

namespace VibeSuperTonic.Ui;

/// <summary>
/// The main desktop window hosting Reader, Voices, Tune, Pronunciations, Export,
/// Shortcuts, Status, and About tabs alongside non-blocking connection and banner strips.
/// </summary>
public sealed class MainWindow : Window
{
    private readonly DaemonClient _client;
    private readonly DaemonStateStore _stateStore;
    private readonly ReaderTab _reader;
    private readonly StatusTab _status;
    private readonly TuneTab _tune;
    private readonly InstallBanner _banner = new();
    private readonly UpdateBanner _updateBanner = new();
    private readonly EngineOfflineBar _offline = new(DaemonClient.StartDaemon);
    private readonly ScreenReaderBar _screenReader = new();
    private readonly TabControl _tabs;
    private readonly TextBlock _connection = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _verbNotice = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Goldenrod, IsVisible = false, Margin = new Thickness(0, 4, 0, 0) };
    private string? _daemonVersion;
    private int _verbSeq;
    private bool _connected;
    private DispatcherTimer? _openFallbackTimer;

    private readonly Control _shell;
    private readonly ContentControl _screen = new();
    private bool _firstRunDecided;
    private bool _installShown;

    public MainWindow(DaemonClient client)
    {
        _client = client;
        _stateStore = DaemonStateStore.For(client);
        _reader = new ReaderTab(client);
        _status = new StatusTab(client, _reader);
        _tune = new TuneTab(client);

        Title = "VibeSuperTonic";
        MinWidth = 640;
        MinHeight = 460;
        Width = 900;
        Height = 700;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        // Stay invisible until initial rescale lands so high-DPI monitors don't flash.
        Opacity = 0;
        bool shown = false;
        EventHandler? onLayout = null;
        onLayout = (_, _) =>
        {
            if (shown) return;
            shown = true;
            LayoutUpdated -= onLayout;
            Dispatcher.UIThread.Post(() => Opacity = 1, DispatcherPriority.Background);
        };
        LayoutUpdated += onLayout;

        Opened += (_, _) =>
        {
            ClampToWorkingArea();
            if (Opacity >= 1) return;
            StopOpenFallbackTimer();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += OnOpenFallbackTick;
            _openFallbackTimer = timer;
            timer.Start();
        };

        _tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Reader", Content = _reader },
                new TabItem { Header = "Voices", Content = new VoicesTab(client) },
                new TabItem { Header = "Tune", Content = _tune },
                new TabItem { Header = "Pronunciations", Content = new PronunciationsTab(client) },
                new TabItem { Header = "Export", Content = new ExportTab(client, _reader) },
                new TabItem { Header = "Shortcuts", Content = new ShortcutsTab(client) },
                new TabItem { Header = "Status", Content = _status },
                new TabItem { Header = "About", Content = new AboutTab(client) },
            },
        };
        AutomationProperties.SetName(_tabs, "VibeSuperTonic sections");
        AutomationProperties.SetName(_connection, "Daemon connection status");
        AutomationProperties.SetName(_verbNotice, "Verb action notice");

        WireBanners();

        var verbButtons = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 8, 0),
        };
        foreach (var btn in new[]
                 {
                     Verb("Read selection", RequestVerb.Read),
                     Verb("Stop", RequestVerb.Stop),
                     Verb("Pause", RequestVerb.Pause),
                     Verb("Resume", RequestVerb.Resume),
                 })
        {
            btn.Margin = new Thickness(0, 2, 8, 2);
            verbButtons.Children.Add(btn);
        }
        verbButtons.SetValue(DockPanel.DockProperty, Dock.Left);

        _shell = new DockPanel
        {
            Children =
            {
                new Border
                {
                    [DockPanel.DockProperty] = Dock.Top,
                    Padding = new Thickness(12, 8),
                    Child = new StackPanel
                    {
                        Children =
                        {
                            new DockPanel
                            {
                                LastChildFill = true,
                                Children = { verbButtons, _connection },
                            },
                            _verbNotice,
                        },
                    },
                },
                _tabs,
            },
        };

        _screen.Content = _shell;
        var bannerStrip = new ScrollViewer
        {
            [DockPanel.DockProperty] = Dock.Top,
            MaxHeight = 200,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Children = { _banner, _updateBanner, _offline, _screenReader },
            },
        };
        Content = new DockPanel { Children = { bannerStrip, _screen } };

        _screen.AttachedToVisualTree += async (_, _) => await ShowFirstRunIfNeededAsync();
        Activated += (_, _) => _client.SetWindowFocused(true);
        Deactivated += (_, _) => _client.SetWindowFocused(false);

        Action<StatusPayload> onSnapshotted = status => Dispatcher.UIThread.Post(() => HandleSnapshottedAsync(status));
        Action<SessionEvent> onReceived = evt => Dispatcher.UIThread.Post(() => HandleReceivedEvent(evt));
        Action<bool> onConnectedChanged = connected => Dispatcher.UIThread.Post(() => HandleConnectedChanged(connected));

        client.Snapshotted += onSnapshotted;
        client.Received += onReceived;
        client.ConnectedChanged += onConnectedChanged;
        Closed += (_, _) =>
        {
            StopOpenFallbackTimer();
            _client.SetWindowFocused(false);
            client.Snapshotted -= onSnapshotted;
            client.Received -= onReceived;
            client.ConnectedChanged -= onConnectedChanged;
        };
    }

    private void WireBanners()
    {
        _updateBanner.ApplyRequested += async () =>
        {
            var final = await _client.SendStreamingAsync(
                new Request { Verb = RequestVerb.UpdateApply, AcceptLicence = true },
                reply =>
                {
                    if (reply.UpdateProgress is { } p) _updateBanner.ShowProgress(p);
                });
            if (final is { Ok: false })
                _updateBanner.ShowError(final.Error ?? "update failed");
        };

        _updateBanner.SkipRequested += async skippedVersion =>
        {
            try
            {
                var cfg = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
                if (cfg?.Config?.DataDir is { Length: > 0 } dir)
                {
                    string path = Path.Combine(dir, "settings.json");
                    await SettingsStore.UpdateAsync(path, root =>
                    {
                        var upd = root[SettingsSchema.UpdatesKey] as JsonObject ?? new JsonObject();
                        upd["SkippedVersion"] = skippedVersion;
                        root[SettingsSchema.UpdatesKey] = upd;
                        return true;
                    });
                    await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
                    _stateStore.InvalidateConfig();
                }
            }
            catch { /* banner hides regardless */ }
        };

        _banner.RemeasureRequested += async () =>
        {
            _tabs.SelectedIndex = 2;
            await _tune.RunBenchmarkAsync();
            await RefreshBannerAsync();
        };

        _tune.BenchmarkCompleted += async () => await RefreshBannerAsync();
    }

    internal InstallBanner BannerForTest => _banner;
    internal UpdateBanner UpdateBannerForTest => _updateBanner;
    internal EngineOfflineBar OfflineBarForTest => _offline;
    internal ScreenReaderBar ScreenReaderBarForTest => _screenReader;
    internal TabControl TabsForTest => _tabs;
    internal TuneTab TuneTabForTest => _tune;
    internal ReaderTab ReaderTabForTest => _reader;
    internal StatusTab StatusTabForTest => _status;
    internal TextBlock ConnectionLabelForTest => _connection;
    internal TextBlock VerbNoticeLabelForTest => _verbNotice;
    internal bool HasOpenFallbackTimer => _openFallbackTimer is not null;
    internal bool HasActiveOpenFallbackTimer => _openFallbackTimer is { IsEnabled: true };

    internal void ClampToWorkingArea()
    {
        if (Screens.ScreenFromVisual(this) is not { } screen) return;
        var area = screen.WorkingArea;
        if (area.Width <= 0 || area.Height <= 0) return;

        double scale = RenderScaling > 0 ? RenderScaling : (screen.Scaling > 0 ? screen.Scaling : 1.0);
        double maxW = Math.Max(MinWidth, (area.Width / scale) - 24);
        double maxH = Math.Max(MinHeight, (area.Height / scale) - 24);
        if (Width > maxW) Width = maxW;
        if (Height > maxH) Height = maxH;
    }

    private async void HandleSnapshottedAsync(StatusPayload status)
    {
        _verbSeq++;
        _connected = true;
        _daemonVersion = status.Version;
        _connection.Text = $"connected — daemon {status.Version}";
        _verbNotice.Text = "";
        _verbNotice.IsVisible = false;
        _offline.Show(false);
        _reader.ApplySnapshot(status);

        var config = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
        if (config?.Config is { } c)
        {
            _stateStore.UpdateConfig(c);
            _screenReader.Show(c.ScreenReaderSteppedAside);
        }

        var cachedUpdate = await _client.SendAsync(new Request { Verb = RequestVerb.UpdateCheck, Text = "cached" });
        if (cachedUpdate?.Update is { } u) _updateBanner.Show(u);

        await ShowFirstRunIfNeededAsync(config?.Config);
    }

    private void HandleReceivedEvent(SessionEvent evt)
    {
        if (evt.Kind == SessionEventKind.WindowRequested)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Show();
            Activate();
            return;
        }

        if (evt.Kind == SessionEventKind.UpdateStarting)
        {
            Close();
            return;
        }

        if (evt.Kind == SessionEventKind.UpdateAvailable)
        {
            _ = RefreshUpdateBannerAsync();
            return;
        }

        if (evt.Kind == SessionEventKind.StateChanged && evt.State == SpeechState.Preparing)
        {
            _verbNotice.Text = "";
            _verbNotice.IsVisible = false;
        }

        _reader.Apply(evt);
    }

    private void HandleConnectedChanged(bool connected)
    {
        _verbSeq++;
        _connected = connected;
        if (connected) return;
        _connection.Text = "not connected";
        _reader.ShowDisconnected();
        _offline.Show(true);
    }

    private void OnOpenFallbackTick(object? sender, EventArgs e)
    {
        StopOpenFallbackTimer();
        Opacity = 1;
    }

    private void StopOpenFallbackTimer()
    {
        if (_openFallbackTimer is null) return;
        _openFallbackTimer.Tick -= OnOpenFallbackTick;
        _openFallbackTimer.Stop();
        _openFallbackTimer = null;
    }

    private async Task RefreshBannerAsync()
    {
        var config = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
        if (config?.Config is { } c)
        {
            _stateStore.UpdateConfig(c);
            _banner.Show(c.Install);
        }
    }

    private async Task RefreshUpdateBannerAsync()
    {
        var cachedUpdate = await _client.SendAsync(new Request { Verb = RequestVerb.UpdateCheck, Text = "cached" });
        if (cachedUpdate?.Update is { } u) _updateBanner.Show(u);
    }

    private async Task ShowFirstRunIfNeededAsync(ConfigPayload? existing = null)
    {
        if (_firstRunDecided && _installShown) return;

        ConfigPayload? c = existing;
        if (c is null)
        {
            var config = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
            c = config?.Config;
        }
        if (c is null) return;

        if (!_installShown)
        {
            _installShown = true;
            _banner.Show(c.Install);
        }

        if (_firstRunDecided) return;
        _firstRunDecided = true;
        if (HasAnyInstalledEngine(c.ModelsRoot)) return;

        var first = new FirstRunView(
            c.BaseDir,
            string.IsNullOrWhiteSpace(c.StoreRoot) ? c.BaseDir : c.StoreRoot,
            c.ModelsRoot,
            _client);
        first.Completed += () => _screen.Content = _shell;
        first.SkipToVoicesRequested += () =>
        {
            _screen.Content = _shell;
            _tabs.SelectedIndex = 1;
        };
        _screen.Content = first;
    }

    internal static bool HasAnyInstalledEngine(string modelsRoot) =>
        EngineInstallState.HasAnyInstalledEngine(modelsRoot);

    private Button Verb(string label, RequestVerb verb)
    {
        var button = new Button { Content = label };
        button.Click += async (_, _) =>
        {
            int seq = ++_verbSeq;
            var reply = await _client.SendAsync(new Request
            {
                Verb = verb,
                Display = verb == RequestVerb.Read ? Environment.GetEnvironmentVariable("DISPLAY") : null,
                XAuthority = verb == RequestVerb.Read ? Environment.GetEnvironmentVariable("XAUTHORITY") : null,
            });
            if (seq != _verbSeq) return;
            string? msg = reply is null ? "No daemon is running."
                : !reply.Ok ? (reply.Error ?? $"{label} failed.")
                : reply.Notice;
            _verbNotice.Text = msg ?? "";
            _verbNotice.IsVisible = !string.IsNullOrEmpty(msg);
            if (reply is null || !reply.Ok)
            {
                _connection.Text = msg ?? "";
                _reader.ShowNotice(msg);
            }
            else if (_connected && _daemonVersion is not null)
            {
                _connection.Text = $"connected — daemon {_daemonVersion}";
            }
        };

        return button;
    }
}
