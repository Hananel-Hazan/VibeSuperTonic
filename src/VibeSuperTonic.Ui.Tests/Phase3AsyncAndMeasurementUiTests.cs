using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Ui.Controls;
using VibeSuperTonic.Ui.Services;
using VibeSuperTonic.Ui.Views.Voices;
using Xunit;

namespace VibeSuperTonic.Ui.Tests;

public sealed class Phase3AsyncAndMeasurementUiTests
{
    private static void AssertZeroHorizontalStackPanels(Visual root, string context)
    {
        var horizontalStacks = TestHelpers.Descendants<StackPanel>(root)
            .Where(sp => sp.Orientation == Orientation.Horizontal)
            .ToList();
        Assert.True(horizontalStacks.Count == 0,
            $"{context} contained {horizontalStacks.Count} horizontal StackPanel(s).");

        foreach (var tb in TestHelpers.Descendants<TextBlock>(root).Where(t => t.TextWrapping == TextWrapping.Wrap))
        {
            bool hasHorizAncestor = tb.GetVisualAncestors()
                .OfType<StackPanel>()
                .Any(sp => sp.Orientation == Orientation.Horizontal);
            Assert.False(hasHorizAncestor,
                $"Wrapped TextBlock '{tb.Text}' had horizontal StackPanel ancestor in {context}.");
        }
    }

    [AvaloniaFact]
    public async Task MainWindow_and_all_8_tabs_have_zero_horizontal_StackPanels_and_dialogs_have_ScrollViewer_MaxHeight()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject());

        var payload = new VoicesPayload(
            [
                TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", isDefault: true, languageCode: "en_US", language: "English (US)", sampleRate: 24000)
                    with { MeasurementStatus = MeasurementStatusExtensions.NeedsMeasurementString },
            ],
            [
                TestHelpers.MakeVoice("piper:en_US-joe-medium", "piper", "joe", installed: false, languageCode: "en_US", language: "English (US)", quality: "medium", sampleRate: 22050, licence: "MIT", licenceClass: "mit"),
            ],
            tmp.Path);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            RequestVerb.Voices => new Response { Ok = true, Voices = payload },
            RequestVerb.Status => new Response { Ok = true, Status = TestHelpers.MakeStatus(voice: "kokoro:af_heart") },
            RequestVerb.Shortcuts => new Response
            {
                Ok = true,
                Shortcuts = new ShortcutsPayload(
                    "auto", "portal", 2, "kde", "flatpak", false, false, "portal",
                    "bash /snap/vibesupertonic/current/sandbox-setup.sh bind",
                    "Portal v2",
                    ShortcutActions.All.Select(a => new ShortcutBindingEntry(a.Id, a.Label, a.DefaultDisplayShortcut, a.DefaultDisplayShortcut, a.CtlCommandArgs)).ToList()),
            },
            _ => new Response { Ok = true },
        });

        var window = new MainWindow(client);
        Assert.Equal(640, window.MinWidth);
        Assert.Equal(460, window.MinHeight);
        window.Show();
        await TestHelpers.FlushAsync(6);
        AssertZeroHorizontalStackPanels(window, nameof(MainWindow));
        window.Close();

        var reader = new ReaderTab(client);
        var tabs = new Control[]
        {
            reader,
            new VoicesTab(client),
            new TuneTab(client),
            new PronunciationsTab(client),
            new ExportTab(client, reader),
            new ShortcutsTab(client),
            new StatusTab(client, reader),
            new AboutTab(client),
        };

        foreach (var tab in tabs)
        {
            using var scope = TestHelpers.HostInWindow(tab, width: 720, height: 640);
            await TestHelpers.FlushAsync(6);
            AssertZeroHorizontalStackPanels(tab, tab.GetType().Name);
        }

        // Dialogs wrap content in ScrollViewer and cap MaxHeight = 600 / MaxWidth = 600
        var licenceDialog = LicenceConfirmDialog.BuildWindow(payload.Available[0]);
        using (var dScope = new WindowScope(licenceDialog))
        {
            licenceDialog.Show();
            TestHelpers.FlushUi();
            Assert.Equal(600, licenceDialog.MaxHeight);
            Assert.Equal(600, licenceDialog.MaxWidth);
            var sv = Assert.IsType<ScrollViewer>(licenceDialog.Content);
            Assert.Equal(600, sv.MaxHeight);
            AssertZeroHorizontalStackPanels(licenceDialog, nameof(LicenceConfirmDialog));
        }

        var cloneDialog = BlueTtsCloneDialog.BuildWindow(clonerInstalled: false, _ => true);
        using (var cScope = new WindowScope(cloneDialog))
        {
            cloneDialog.Show();
            TestHelpers.FlushUi();
            Assert.Equal(600, cloneDialog.MaxHeight);
            Assert.Equal(600, cloneDialog.MaxWidth);
            var sv = Assert.IsType<ScrollViewer>(cloneDialog.Content);
            Assert.Equal(600, sv.MaxHeight);
            AssertZeroHorizontalStackPanels(cloneDialog, nameof(BlueTtsCloneDialog));
        }
    }

    [AvaloniaFact]
    public async Task MainWindow_passes_DaemonClient_to_FirstRunView_when_no_models_installed()
    {
        using var tmp = new TempDirectory();
        string modelsDir = Path.Combine(tmp.Path, "models");
        Directory.CreateDirectory(modelsDir);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Config => new Response
            {
                Ok = true,
                Config = TestHelpers.MakeConfig(tmp.Path) with { ModelsRoot = modelsDir },
            },
            _ => new Response { Ok = true },
        });

        var window = new MainWindow(client);
        window.Show();
        await TestHelpers.FlushAsync(6);
        window.UpdateLayout();
        await TestHelpers.FlushAsync(4);

        var firstRun = TestHelpers.Descendants<FirstRunView>(window).FirstOrDefault();
        Assert.NotNull(firstRun);
        Assert.Same(client, TestHelpers.GetPrivateField<DaemonClient?>(firstRun!, "_client"));
        window.Close();
    }

    [AvaloniaFact]
    public async Task StatusTab_exposes_SelectableTextBlock_and_Copy_diagnostics_copies_to_clipboard()
    {
        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Status => new Response { Ok = true, Status = TestHelpers.MakeStatus(voice: "kokoro:af_heart") },
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig("/tmp/vst-data", "cpu", 4, "benchmark") },
            RequestVerb.Voices => new Response
            {
                Ok = true,
                Voices = new VoicesPayload(
                    [TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", isDefault: true, sampleRate: 24000)],
                    [], "/tmp/vst-models"),
            },
            _ => new Response { Ok = true },
        });

        var reader = new ReaderTab(client);
        var tab = new StatusTab(client, reader);
        using var scope = TestHelpers.HostInWindow(tab, width: 760, height: 600);
        await TestHelpers.FlushAsync(6);

        var body = TestHelpers.GetPrivateField<SelectableTextBlock>(tab, "_body");
        Assert.IsAssignableFrom<TextBlock>(body);
        Assert.Contains("kokoro:af_heart", body.Text ?? "");

        var copyBtn = TestHelpers.FindButton(tab, "Copy diagnostics");
        TestHelpers.Click(copyBtn);
        await TestHelpers.FlushAsync(6);

        var clipboard = TopLevel.GetTopLevel(tab)?.Clipboard;
        if (clipboard is not null)
        {
            string? copied = await clipboard.TryGetTextAsync();
            Assert.Contains("kokoro:af_heart", copied ?? "");
        }
    }

    [AvaloniaFact]
    public async Task TuneTab_uses_expanded_Expanders_and_embeds_MeasurementDashboardPanel()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject());

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            RequestVerb.Voices => new Response
            {
                Ok = true,
                Voices = new VoicesPayload(
                    [TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, sampleRate: 44100)],
                    [], tmp.Path),
            },
            _ => new Response { Ok = true },
        });

        var tab = new TuneTab(client);
        using var scope = TestHelpers.HostInWindow(tab, width: 800, height: 700);
        await TestHelpers.FlushAsync(6);

        var expanders = TestHelpers.Descendants<Expander>(tab).ToList();
        Assert.Equal(7, expanders.Count);
        Assert.All(expanders, e => Assert.True(e.IsExpanded));
        Assert.Single(TestHelpers.Descendants<MeasurementDashboardPanel>(tab));
    }

    [AvaloniaFact]
    public async Task SettingsStore_concurrent_UpdateAsync_preserves_all_keys_and_offloads_off_UI_thread()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");
        SettingsFile.Write(path, new JsonObject { ["Existing"] = "keep" });

        int callerThreadId = Environment.CurrentManagedThreadId;
        SettingsStore.ForceOffloadForTest = true;
        try
        {
            var tasks = Enumerable.Range(0, 16).Select(i => SettingsStore.UpdateAsync(path, root =>
            {
                Assert.False(Dispatcher.UIThread.CheckAccess());
                Assert.True(Environment.CurrentManagedThreadId != callerThreadId);
                root[$"Key{i}"] = i;
                return true;
            }));
            await Task.WhenAll(tasks);

            var final = await SettingsStore.ReadAsync(path);
            Assert.Equal("keep", final.String("Existing"));
            for (int i = 0; i < 16; i++)
                Assert.Equal(i, (int)final[$"Key{i}"]!);
        }
        finally
        {
            SettingsStore.ForceOffloadForTest = false;
        }
    }

    [Fact]
    public void AsyncOperationGate_cancels_superseded_lease_and_respects_protected_lease()
    {
        using var gate = new AsyncOperationGate();

        var first = gate.Begin();
        Assert.True(gate.IsCurrent(first.Sequence));
        Assert.False(first.Token.IsCancellationRequested);

        var second = gate.Begin(protect: true);
        Assert.False(gate.IsCurrent(first.Sequence));
        Assert.True(first.Token.IsCancellationRequested);
        Assert.True(gate.IsCurrent(second.Sequence));

        // Non-forced operation is blocked while protected operation is active
        Assert.False(gate.TryBegin(force: false, out _));
        Assert.True(gate.IsCurrent(second.Sequence));
        Assert.False(second.Token.IsCancellationRequested);

        gate.EndProtected(second.Sequence);
        Assert.True(gate.TryBegin(force: false, out var third));
        Assert.False(gate.IsCurrent(second.Sequence));
        Assert.True(second.Token.IsCancellationRequested);
        Assert.True(gate.IsCurrent(third.Sequence));
    }

    [Fact]
    public async Task DaemonClient_SendStreamingAsync_streams_BenchmarkStepEvent_frames_until_final_BenchmarkPayload()
    {
        string runtimeDir = Path.Combine(Path.GetTempPath(), $"vst-s-{Guid.NewGuid():N}"[..14]);
        string sockDir = Path.Combine(runtimeDir, Protocol.SocketDirName);
        Directory.CreateDirectory(sockDir);
        string sockPath = Path.Combine(sockDir, Protocol.SocketFileName);

        string? prevXdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", runtimeDir);

        using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        server.Bind(Protocol.EndPoint(sockPath));
        server.Listen(1);

        var utf8NoBom = new UTF8Encoding(false);
        var serverTask = Task.Run(async () =>
        {
            using Socket accepted = await server.AcceptAsync();
            await using var stream = new NetworkStream(accepted, ownsSocket: false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            await using var writer = new StreamWriter(stream, utf8NoBom, leaveOpen: true) { AutoFlush = true };

            string? reqLine = await reader.ReadLineAsync();
            var req = Protocol.TryDecode<Request>(reqLine ?? "");
            Assert.NotNull(req);
            Assert.Equal(RequestVerb.Benchmark, req!.Verb);
            Assert.True(req.StreamSteps);

            await writer.WriteLineAsync(Protocol.Encode(new Response
            {
                Ok = true,
                BenchmarkStep = new BenchmarkStepEvent("kokoro:af_heart", "kokoro", "checking_load", 0, 2, "Checking CPU load", "cpu"),
            }));
            await writer.WriteLineAsync(Protocol.Encode(new Response
            {
                Ok = true,
                BenchmarkStep = new BenchmarkStepEvent("kokoro:af_heart", "kokoro", "warming_up", 1, 2, "cpu, 2 threads", "cpu"),
            }));
            await writer.WriteLineAsync(Protocol.Encode(new Response
            {
                Ok = true,
                Progress = new BenchmarkProgress(1, 2, new BenchmarkRow("cpu, 2 threads", 2, "cpu", 120.0, 0.28, 1.9, 0.14)),
                BenchmarkStep = new BenchmarkStepEvent("kokoro:af_heart", "kokoro", "measuring_row", 1, 2, "cpu, 2 threads", "cpu", 120.0, 0.28),
            }));

            var machine = new BenchmarkMachine("m1", "TestCPU", 8, "fp1", 8, "kokoro:af_heart", "en", "ac", 1.0, "kokoro", "int8");
            var row = new BenchmarkRow("cpu, 2 threads", 2, "cpu", 120.0, 0.28, 1.9, 0.14);
            var profile = new BenchmarkProfile(2, "cpu", "2026-12-31T20:00:00Z", machine, [row], [], 2.0);
            await writer.WriteLineAsync(Protocol.Encode(new Response
            {
                Ok = true,
                Benchmark = new BenchmarkPayload(profile, true, "/tmp/benchmark.json", true, []),
            }));
        });

        try
        {
            using var client = new DaemonClient();
            var steps = new List<BenchmarkStepEvent>();
            var rows = new List<BenchmarkProgress>();
            var final = await client.SendStreamingAsync(
                new Request { Verb = RequestVerb.Benchmark, Voice = "kokoro:af_heart", StreamSteps = true },
                reply =>
                {
                    if (reply.BenchmarkStep is { } step) steps.Add(step);
                    if (reply.Progress is { } prog) rows.Add(prog);
                });

            await serverTask;
            Assert.NotNull(final);
            Assert.True(final!.Ok);
            Assert.NotNull(final.Benchmark);
            Assert.Equal(3, steps.Count);
            Assert.Equal(["checking_load", "warming_up", "measuring_row"], steps.Select(s => s.Stage).ToArray());
            Assert.Single(rows);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", prevXdg);
            try { Directory.Delete(runtimeDir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task VoicesTab_uses_VirtualizingStackPanel_debounces_search_150ms_and_shows_measurement_badges()
    {
        using var tmp = new TempDirectory();
        var payload = new VoicesPayload(
            [
                TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", isDefault: true, sampleRate: 24000)
                    with { MeasurementStatus = MeasurementStatusExtensions.MeasuredString, MeasurementSummary = "cpu, 4 threads, 110 ms, 0.25x RTF" },
                TestHelpers.MakeVoice("kokoro:bf_emma", "kokoro", "bf_emma", sampleRate: 24000)
                    with { MeasurementStatus = MeasurementStatusExtensions.NeedsMeasurementString },
            ],
            [
                TestHelpers.MakeVoice("piper:en_US-joe-medium", "piper", "joe", installed: false, language: "English (US)", quality: "medium", sampleRate: 22050),
                TestHelpers.MakeVoice("piper:de_DE-thorsten-high", "piper", "thorsten", installed: false, language: "German", quality: "high", sampleRate: 22050),
            ],
            tmp.Path);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            RequestVerb.Voices => new Response { Ok = true, Voices = payload },
            _ => new Response { Ok = true },
        });

        var tab = new VoicesTab(client);
        using var scope = TestHelpers.HostInWindow(tab, width: 820, height: 680);
        await TestHelpers.FlushAsync(6);

        var installed = TestHelpers.GetPrivateField<StackPanel>(tab, "_installed");
        var installedTexts = string.Join("\n", TestHelpers.Descendants<TextBlock>(installed).Select(t => t.Text ?? ""));
        Assert.Contains("Measured (cpu, 4 threads, 110 ms, 0.25x RTF)", installedTexts);
        Assert.Contains("Needs measurement", installedTexts);

        var availableList = TestHelpers.GetPrivateField<ItemsControl>(tab, "_availableList");
        Assert.Equal(440, availableList.MaxHeight);
        Assert.IsType<VirtualizingStackPanel>(availableList.ItemsPanelRoot);

        // Typing into _search does not filter before the 150 ms debounce window elapses
        var search = TestHelpers.GetPrivateField<TextBox>(tab, "_search");
        search.Text = "thorsten";
        await TestHelpers.FlushAsync();
        Assert.Contains(TestHelpers.Descendants<TextBlock>(availableList), t => t.Text == "piper:en_US-joe-medium");

        // After >150 ms, debounce fires and filters down to thorsten
        await Task.Delay(220);
        await TestHelpers.FlushAsync();
        Assert.DoesNotContain(TestHelpers.Descendants<TextBlock>(availableList), t => t.Text == "piper:en_US-joe-medium");
        Assert.Contains(TestHelpers.Descendants<TextBlock>(availableList), t => t.Text == "piper:de_DE-thorsten-high");
    }

    [AvaloniaFact]
    public async Task PronunciationsTab_debounces_typing_preview_at_150ms()
    {
        using var tmp = new TempDirectory();
        File.WriteAllText(tmp.File("pronunciations.json"), """
            {
              "Enabled": true,
              "Rules": [
                { "Enabled": true, "Match": "kg", "Replace": "kilograms", "WholeWord": true, "CaseSensitive": true, "Notes": "" }
              ]
            }
            """);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
            _ => new Response { Ok = true },
        });

        var tab = new PronunciationsTab(client);
        using var scope = TestHelpers.HostInWindow(tab, width: 780, height: 680);
        await TestHelpers.FlushAsync(6);

        var preview = TestHelpers.GetPrivateField<TextBlock>(tab, "_preview");
        var sample = TestHelpers.GetPrivateField<TextBox>(tab, "_sample");
        Assert.Equal("Dr. Tcl weighs 40 kilograms, i.e. not much.", preview.Text);

        // Typing into sample does not recompute synchronously before 150 ms
        sample.Text = "5 kg total";
        await TestHelpers.FlushAsync();
        Assert.Equal("Dr. Tcl weighs 40 kilograms, i.e. not much.", preview.Text);

        // After >150 ms debounce elapses, preview updates
        await Task.Delay(220);
        await TestHelpers.FlushAsync();
        Assert.Equal("5 kilograms total", preview.Text);
    }

    [AvaloniaFact]
    public async Task MeasurementCoordinator_and_Dashboard_track_live_steps_downloaded_only_load_guard_and_cancel()
    {
        using var tmp = new TempDirectory();
        var state = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["kokoro:af_heart"] = MeasurementStatusExtensions.MeasuredString,
            ["kokoro:bf_emma"] = MeasurementStatusExtensions.NeedsMeasurementString,
            ["piper:en_US-joe-medium"] = MeasurementStatusExtensions.NeedsMeasurementString,
        };
        var summaries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["kokoro:af_heart"] = "cpu, 4 threads, 95 ms, 0.22x RTF",
        };

        VoicesPayload BuildVoices() => new(
            [
                TestHelpers.MakeVoice("kokoro:af_heart", "kokoro", "af_heart", isDefault: true, sampleRate: 24000)
                    with { MeasurementStatus = state["kokoro:af_heart"], MeasurementSummary = summaries.GetValueOrDefault("kokoro:af_heart"), MeasuredUtc = "2026-12-31T19:00:00Z" },
                TestHelpers.MakeVoice("kokoro:bf_emma", "kokoro", "bf_emma", sampleRate: 24000)
                    with { MeasurementStatus = state["kokoro:bf_emma"], MeasurementSummary = summaries.GetValueOrDefault("kokoro:bf_emma") },
                TestHelpers.MakeVoice("piper:en_US-joe-medium", "piper", "joe", sampleRate: 22050)
                    with { MeasurementStatus = state["piper:en_US-joe-medium"], MeasurementSummary = summaries.GetValueOrDefault("piper:en_US-joe-medium") },
            ],
            [
                TestHelpers.MakeVoice("piper:not_downloaded", "piper", "not_downloaded", installed: false, sampleRate: 22050),
            ],
            tmp.Path);

        bool busyOnJoe = false;
        var joeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var benchmarkRequests = new List<Request>();

        var client = TestHelpers.CreateAsyncFakeClient(
            (req, _) => Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Config => new Response { Ok = true, Config = TestHelpers.MakeConfig(tmp.Path) },
                RequestVerb.Voices => new Response { Ok = true, Voices = BuildVoices() },
                _ => new Response { Ok = true },
            }),
            async (req, onReply, ct) =>
            {
                benchmarkRequests.Add(req);
                string voice = req.Voice ?? "kokoro:af_heart";

                onReply(new Response
                {
                    Ok = true,
                    BenchmarkStep = new BenchmarkStepEvent(voice, VoiceId.Parse(voice).Engine.ToString().ToLowerInvariant(), "checking_load", 0, 2, "Checking load", "cpu"),
                });

                if (voice == "piper:en_US-joe-medium" && busyOnJoe && req.Force != true)
                {
                    return new Response { Ok = false, Error = "this machine is 42% busy — wait, or pass --force." };
                }

                if (voice == "piper:en_US-joe-medium" && !busyOnJoe)
                {
                    onReply(new Response
                    {
                        Ok = true,
                        BenchmarkStep = new BenchmarkStepEvent(voice, "piper", "warming_up", 1, 2, "cpu, 2 threads", "cpu"),
                    });
                    joeGate.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, ct);
                }

                var machine = new BenchmarkMachine("m1", "CPU", 8, "fp1", 8, voice, "en", "ac", 1.0, "kokoro", "int8");
                var row = new BenchmarkRow("cpu, 4 threads", 4, "cpu", 105.0, 0.24, 2.0, 0.12);
                onReply(new Response
                {
                    Ok = true,
                    Progress = new BenchmarkProgress(1, 1, row),
                    BenchmarkStep = new BenchmarkStepEvent(voice, "kokoro", "measuring_row", 1, 1, "cpu, 4 threads", "cpu", 105.0, 0.24),
                });
                state[voice] = MeasurementStatusExtensions.MeasuredString;
                summaries[voice] = "cpu, 4 threads, 105 ms, 0.24x RTF";
                return new Response
                {
                    Ok = true,
                    Benchmark = new BenchmarkPayload(new BenchmarkProfile(4, "cpu", "2026-12-31T20:00:00Z", machine, [row], [], 2.0), true, tmp.File("benchmark.json"), true, []),
                };
            });

        var coord = MeasurementCoordinator.For(client);
        var panel = new MeasurementDashboardPanel(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Tune", Content = panel },
            },
            SelectedIndex = 1,
        };
        using var scope = TestHelpers.HostInWindow(tabs, width: 820, height: 700);
        await coord.RefreshVoicesAsync();
        await TestHelpers.FlushAsync();

        // Downloaded-only enforcement: catalog voice never queued & RemeasureSelected rejects it
        Assert.Equal(3, coord.AllInstalled.Count);
        Assert.Equal(2, coord.PendingVoices.Count);
        var rejected = await coord.RemeasureSelectedAsync("piper:not_downloaded");
        Assert.False(rejected.Reply?.Ok ?? true);
        Assert.Empty(benchmarkRequests);

        // 1. Busy Load Guard stops un-forced MeasurePending after voice 1 (bf_emma) succeeds and offers Measure anyway (force)
        busyOnJoe = true;
        await coord.MeasurePendingAsync(force: false);
        await TestHelpers.FlushAsync();

        Assert.Equal(MeasurementStatusExtensions.MeasuredString, state["kokoro:bf_emma"]);
        Assert.Single(coord.PendingVoices);
        Assert.True(coord.ShowForceOverride);
        var forceBtn = TestHelpers.FindButton(panel, "Measure anyway (force)");
        Assert.True(forceBtn.IsVisible);

        // 2. Cancel mid-sweep during piper:en_US-joe-medium across tab switch
        busyOnJoe = false;
        var pendingTask = coord.MeasurePendingAsync(force: false);
        await joeGate.Task;
        await TestHelpers.FlushAsync();

        // Switch away to tab 0 while measurement is running -> coordinator retains live state
        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        Assert.True(coord.IsRunning);

        // Cancel triggers immediate CTS cancel, sets IsStopping briefly, preserves bf_emma Measured
        coord.Cancel();
        await pendingTask;
        await TestHelpers.FlushAsync();

        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();
        Assert.False(coord.IsRunning);
        Assert.False(coord.IsStopping);
        Assert.Contains(coord.MeasuredVoices, v => v.VoiceId == "kokoro:bf_emma");
    }
}
