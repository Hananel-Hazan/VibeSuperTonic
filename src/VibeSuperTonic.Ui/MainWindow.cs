using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Ipc;

namespace VibeSuperTonic.Ui;

/// <summary>
/// The window. Reader, Voices, Tune, Pronunciations, Status, About — and Monitor
/// is gone, collapsed into Status, because with one daemon instead of N SAPI
/// hosts per-host monitoring has lost the thing it monitored.
///
/// <para>Voices arrived in P4 and sits second, next to Reader rather than beside
/// the knobs: choosing a voice is a thing a person does deliberately and often,
/// and it is where a second engine becomes visible at all — the first-run screen
/// deliberately says nothing about Piper.</para>
///
/// <para><b>Parity.</b> Every control here sends a verb <c>vst-ctl</c> also has.
/// The one stated exception is configuration, which the UI writes as a file and
/// the daemon re-reads on mtime. Walk the toolbar and name the verb behind each
/// button: read, stop, pause, resume, reload. A control that cannot be named
/// that way does not belong in this window. Voices keeps the rule literally —
/// voices, voice install, voice remove, speak — with the same one exception: its
/// Use button writes settings.json.</para>
///
/// <para><b>The events arrive on a socket thread</b> and are marshalled here,
/// once, at the boundary. Nothing below this class touches a dispatcher.</para>
/// </summary>
public sealed class MainWindow : Window
{
    private readonly DaemonClient _client;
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

    /// <summary>The window's normal content, set aside while the first-run screen is up.</summary>
    private readonly Control _shell;

    /// <summary>
    /// What the first-run screen swaps in and out of. The window's own content is
    /// the banner plus this, so a screen change cannot take the banner with it —
    /// see the comment where it is built.
    /// </summary>
    private readonly ContentControl _screen = new();

    private bool _firstRunDecided;

    /// <summary>
    /// Once per launch. The banner reports a comparison the daemon made at ITS
    /// startup and then wrote down, so re-showing it on every reconnect would
    /// repeat a finding the user has already read and turn the strip into
    /// wallpaper.
    /// </summary>
    private bool _installShown;

    public MainWindow(DaemonClient client)
    {
        _client = client;
        _reader = new ReaderTab(client);
        _status = new StatusTab(client, _reader);
        _tune = new TuneTab(client);

        Title = "VibeSuperTonic";
        Width = 900;
        Height = 700;

        // OPENING IS NOT ONE EVENT, AND ON A SCALED SCREEN IT LOOKS LIKE IT.
        // Measured 2026-08-28 on KDE/Wayland at 170%, XWayland, by polling the
        // X server every 40 ms while the window opened:
        //
        //     427 ms   300x200+10+10       Avalonia's placeholder, at the origin
        //     469 ms   900x700+10+10       our size, in PHYSICAL pixels
        //     595 ms   900x700+1469+1429   moved to where it belongs
        //     637 ms   1528x1188+1469+1429 rescaled once the 1.7 factor is known
        //
        // Four different windows in a fifth of a second, and the user watching
        // reported it as opening huge and then shrinking. Nothing here is wrong
        // at the end — 1528x1188 IS 900x700 at this screen's scale — but every
        // intermediate step is on screen.
        //
        // The two halves are fixed differently. The jump across the desktop is
        // ours: without a startup location the window is mapped at +10+10 and
        // moved afterwards.
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        // The resize is not ours to prevent — the scale factor arrives from the
        // X server after the window exists — so the window stays invisible until
        // it has stopped changing shape. Opacity rather than Hide/Show: the
        // window is already mapped by the lifetime before any of our code runs,
        // and hiding a mapped window is what makes it flash in the taskbar.
        Opacity = 0;
        bool shown = false;
        EventHandler? onLayout = null;
        onLayout = (_, _) =>
        {
            if (shown) return;
            shown = true;
            LayoutUpdated -= onLayout;

            // One frame after layout settles. Posting at Background rather than
            // setting it here is what lets the rescale land first; without the
            // post the fade begins mid-dance and shows exactly what it is meant
            // to hide.
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => Opacity = 1, Avalonia.Threading.DispatcherPriority.Background);
        };
        LayoutUpdated += onLayout;

        // AND UNCONDITIONALLY, SHORTLY AFTER OPENING. The line above is the only
        // thing that makes this window visible, so a layout pass that never
        // arrives is not a cosmetic bug — it is an application that starts and
        // shows nothing, which is far worse than the flicker it was hiding.
        Opened += (_, _) =>
        {
            if (Opacity >= 1) return;
            StopOpenFallbackTimer();
            var timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            timer.Tick += OnOpenFallbackTick;
            _openFallbackTimer = timer;
            timer.Start();
        };

        // Reader first, and it is what opens: this is a reader that has
        // settings, not a control panel that shows text.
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
                    var root = SettingsFile.Read(path);
                    var upd = root[SettingsSchema.UpdatesKey] as JsonObject ?? new JsonObject();
                    upd["SkippedVersion"] = skippedVersion;
                    root[SettingsSchema.UpdatesKey] = upd;
                    SettingsFile.Write(path, root);
                    await _client.SendAsync(new Request { Verb = RequestVerb.Reload });
                }
            }
            catch { /* banner hides regardless */ }
        };

        // Take the user to the sweep rather than running it invisibly: it costs
        // about a minute and the daemon cannot speak while it runs, so it must
        // happen where its progress is showing.
        _banner.RemeasureRequested += async () =>
        {
            _tabs.SelectedIndex = 2;
            await _tune.RunBenchmarkAsync();

            // AND THEN ASK AGAIN. Reported 2026-08-30: the banner says the
            // measurement no longer describes this machine, offers a button,
            // the button works — and the banner stays exactly as it was,
            // because Show() runs once per window and nothing re-ran it. A
            // warning that survives the fix it asked for teaches the user that
            // the fix does not work.
            await RefreshBannerAsync();
        };

        // Running the sweep from the Tune tab button itself should also clear a stale-benchmark banner.
        _tune.BenchmarkCompleted += async () => await RefreshBannerAsync();

        var verbButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 0, 8, 0),
            Children =
            {
                Verb("Read selection", RequestVerb.Read),
                Verb("Stop", RequestVerb.Stop),
                Verb("Pause", RequestVerb.Pause),
                Verb("Resume", RequestVerb.Resume),
            },
        };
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

        // THE BANNER LIVES ABOVE THE SCREEN SWAP, NOT INSIDE IT — and the case
        // that forced this is the one where it matters most. An AppImage that was
        // moved orphans its store, which puts the FIRST-RUN screen up asking for
        // a 762 MB download the user has already done; the banner is the only
        // thing that explains why, and while it lived inside the shell the swap
        // took it away just as it appeared.
        //
        // It is a child of THIS panel and of nothing else. Avalonia throws on a
        // control with two visual parents, so leaving it in the shell's children
        // as well is not a layout quirk — it is a hard crash at startup, every
        // time, which is how this was found.
        Content = new DockPanel { Children = { _banner, _updateBanner, _offline, _screenReader, _screen } };

        // Deliberately after the window exists: a fresh install has no models,
        // and the screen that fixes that is the first thing it should show.
        AttachedToVisualTree += async (_, _) => await ShowFirstRunIfNeededAsync();
        Activated += (_, _) => _client.SetWindowFocused(true);
        Deactivated += (_, _) => _client.SetWindowFocused(false);

        Action<StatusPayload> onSnapshotted = status => Dispatcher.UIThread.Post(async () =>
        {
            _verbSeq++;
            _connected = true;
            _daemonVersion = status.Version;
            _connection.Text = $"connected — daemon {status.Version}";
            _verbNotice.Text = "";
            _verbNotice.IsVisible = false;
            _offline.Show(false);
            _reader.ApplySnapshot(status);
            // On every connect, unlike the install banner: after an update the
            // window reconnects to the new daemon, which is the one that knows.
            var config = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
            if (config?.Config is { } c) _screenReader.Show(c.ScreenReaderSteppedAside);

            var cachedUpdate = await _client.SendAsync(new Request { Verb = RequestVerb.UpdateCheck, Text = "cached" });
            if (cachedUpdate?.Update is { } u) _updateBanner.Show(u);

            // The check also runs on connect, because the window opens before
            // the daemon it just started is answering — and a fresh install is
            // exactly the case where that race is guaranteed: no models means a
            // daemon that has nothing to preload and a window with nothing to
            // ask until the socket exists.
            await ShowFirstRunIfNeededAsync(config?.Config);
        });

        Action<SessionEvent> onReceived = evt => Dispatcher.UIThread.Post(() =>
        {
            // The tray was clicked while this window was already open — under
            // other windows, or minimised, or on another desktop. Restore before
            // activating: a minimised window that is only Activate()d comes back
            // focused and still minimised on some compositors, which looks
            // exactly like the click doing nothing.
            if (evt.Kind == SessionEventKind.WindowRequested)
            {
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Show();
                Activate();
                return;
            }

            // The user chose "Update now" in the tray. An open window holds the
            // snap's update back like any running app, so it goes too.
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
        });

        Action<bool> onConnectedChanged = connected => Dispatcher.UIThread.Post(() =>
        {
            _verbSeq++;
            _connected = connected;
            if (connected) return;
            _connection.Text = "not connected";
            _reader.ShowDisconnected();
            _offline.Show(true);
        });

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

    /// <summary>
    /// A fresh install opens on the licence, the download and the two keys —
    /// see <see cref="FirstRunView"/>. Decided by asking whether the models are
    /// there, which is the same check the daemon makes and needs no marker file
    /// and no write.
    /// </summary>
    /// <summary>
    /// Re-ask what the install looks like and redraw the banner — which hides
    /// itself when there is nothing left to report.
    ///
    /// <para>Deliberately NOT on the reconnect path: the one-shot latch below
    /// exists so a daemon restart cannot bring back a banner somebody dismissed.
    /// This is the other case — the user pressed the button the banner offered,
    /// so re-showing its answer is the whole point.</para>
    /// </summary>
    private async Task RefreshBannerAsync()
    {
        var config = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
        if (config?.Config is { } c) _banner.Show(c.Install);
    }

    private async Task RefreshUpdateBannerAsync()
    {
        var cachedUpdate = await _client.SendAsync(new Request { Verb = RequestVerb.UpdateCheck, Text = "cached" });
        if (cachedUpdate?.Update is { } u) _updateBanner.Show(u);
    }

    private async Task ShowFirstRunIfNeededAsync(ConfigPayload? existing = null)
    {
        // Both readers are done from ONE config call. They run at the same two
        // moments — the window appearing, and the daemon answering — and asking
        // twice would put two round trips on the path a fresh install is already
        // waiting on.
        if (_firstRunDecided && _installShown) return;

        ConfigPayload? c = existing;
        if (c is null)
        {
            var config = await _client.SendAsync(new Request { Verb = RequestVerb.Config });
            c = config?.Config;
        }
        if (c is null) return;              // no daemon yet; the toolbar says so

        if (!_installShown)
        {
            _installShown = true;

            // Null from a daemon older than this field, which is not a finding —
            // an absent answer and "nothing moved" must not look the same to
            // anything but this line, and the banner reads null as silence.
            _banner.Show(c.Install);
        }

        // Once. The screen swaps itself away when the download finishes, and a
        // reconnect afterwards must not bring it back over a working window.
        if (_firstRunDecided) return;
        _firstRunDecided = true;
        if (HasAnyInstalledEngine(c.ModelsRoot)) return;

        // BaseDir for the manifest, StoreRoot for the bytes. Identical on every
        // install that is not an AppImage; an older daemon sends no StoreRoot at
        // all, and BaseDir is then the right answer by construction.
        var first = new FirstRunView(
            c.BaseDir,
            string.IsNullOrWhiteSpace(c.StoreRoot) ? c.BaseDir : c.StoreRoot,
            c.ModelsRoot);
        first.Completed += () => _screen.Content = _shell;
        first.SkipToVoicesRequested += () =>
        {
            _screen.Content = _shell;
            _tabs.SelectedIndex = 1; // Voices tab
        };
        _screen.Content = first;
    }

    internal static bool HasAnyInstalledEngine(string modelsRoot)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot)) return false;
        if (Directory.Exists(Path.Combine(modelsRoot, "onnx"))) return true;

        try
        {
            string piperDir = Path.Combine(modelsRoot, "piper");
            if (Directory.Exists(piperDir))
            {
                foreach (string sub in Directory.EnumerateDirectories(piperDir))
                {
                    string name = Path.GetFileName(sub);
                    if (!StorePath.IsSafeVoiceId(name) || name.Length != name.Trim().Length) continue;
                    string onnx = Path.Combine(sub, name + ".onnx");
                    if (File.Exists(onnx) && File.Exists(onnx + ".json"))
                        return true;
                }
            }
        }
        catch { }

        foreach (var (engineDir, patterns) in new (string, string[])[]
        {
            ("kokoro", ["*.bin"]),
            ("phonon", ["*.bin", "*.json"]),
            ("bluetts", ["*.json", "*.bin"]),
        })
        {
            try
            {
                string dir = Path.Combine(modelsRoot, engineDir);
                if (!Directory.Exists(dir)
                    || !Directory.EnumerateFiles(dir, "*.onnx", SearchOption.TopDirectoryOnly).Any())
                {
                    continue;
                }

                if (engineDir == "phonon")
                {
                    bool hasRealMarker = File.Exists(PhononAssets.Int8ModelPathFor(modelsRoot))
                                         || File.Exists(PhononAssets.Fp32ModelPathFor(modelsRoot))
                                         || File.Exists(PhononAssets.MimiDecoderPathFor(modelsRoot));
                    if (hasRealMarker && !PhononAssets.HasAnyModelAssets(modelsRoot))
                        continue;
                }
                else if (engineDir == "bluetts")
                {
                    bool hasRealMarker = File.Exists(Path.Combine(dir, BlueTtsAssets.TextEncoderFileName))
                                         || File.Exists(Path.Combine(dir, BlueTtsAssets.DurationPredictorFileName))
                                         || File.Exists(Path.Combine(dir, BlueTtsAssets.VectorEstimatorInt8FileName))
                                         || File.Exists(Path.Combine(dir, BlueTtsAssets.VectorEstimatorFp32FileName))
                                         || File.Exists(Path.Combine(dir, BlueTtsAssets.VocoderFileName));
                    if (hasRealMarker && !BlueTtsAssets.IsCoreInstalled(modelsRoot))
                        continue;
                }

                if (engineDir == "kokoro" && File.Exists(Path.Combine(dir, "voices.bin")))
                    return true;

                string voicesDir = Path.Combine(dir, "voices");
                if (!Directory.Exists(voicesDir))
                    continue;

                foreach (string pattern in patterns)
                {
                    foreach (string vf in Directory.EnumerateFiles(voicesDir, pattern, SearchOption.TopDirectoryOnly))
                    {
                        string stem = Path.GetFileNameWithoutExtension(vf);
                        if (!string.IsNullOrEmpty(stem) && StorePath.IsSafeVoiceId(stem) && stem.Length == stem.Trim().Length)
                            return true;
                    }
                }
            }
            catch { }
        }

        return false;
    }

    /// <summary>
    /// A button is a verb with a label on it. Written this way so that adding a
    /// control that is <em>not</em> a verb takes visible effort.
    /// </summary>
    private Button Verb(string label, RequestVerb verb)
    {
        var button = new Button { Content = label };

        // Read carries the client's $DISPLAY for the same reason vst-ctl does:
        // the daemon may have been started without one, and its environment is
        // fixed for life.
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
