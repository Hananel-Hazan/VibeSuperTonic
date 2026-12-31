using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Settings;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Ui.Tests;

public sealed class TuneTabAndSettingsFileTests
{
    private static VoicesPayload Voices() => new(
        [
            TestHelpers.MakeVoice("supertonic:M1", "supertonic", "M1", isDefault: true, language: "en", sampleRate: 44100),
            TestHelpers.MakeVoice("piper:en_US-lessac-medium", "piper", "lessac-medium", languageCode: "en_US", language: "en_US", quality: "medium"),
        ],
        [],
        "/tmp/store",
        null,
        null);

    private static ConfigPayload Config(string dataDir) => TestHelpers.MakeConfig(dataDir);

    private static DaemonClient CreateTuneClient(
        string dataDir,
        IList<Request>? sent = null,
        Func<Request, CancellationToken, Task<Response?>>? customSend = null,
        Func<Request, Action<Response>, CancellationToken, Task<Response?>>? customStream = null)
    {
        return TestHelpers.CreateAsyncFakeClient(
            async (req, ct) =>
            {
                sent?.Add(req);
                if (customSend is not null && await customSend(req, ct) is { } r) return r;
                return req.Verb switch
                {
                    RequestVerb.Config => new Response { Ok = true, Config = Config(dataDir) },
                    RequestVerb.Voices => new Response { Ok = true, Voices = Voices() },
                    _ => new Response { Ok = true },
                };
            },
            customStream);
    }

    [Fact]
    public void SettingsFile_String_returns_null_on_non_string_value()
    {
        var root = new JsonObject { ["Provider"] = 42 };
        Assert.Null(root.String("Provider"));
    }

    [Fact]
    public async Task SettingsFile_Write_parallel_writes_succeed_without_temp_leftovers()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");

        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            SettingsFile.Write(path, new JsonObject { ["Index"] = i });
        }));
        await Task.WhenAll(tasks);

        Assert.True(File.Exists(path));
        string[] leftovers = Directory.GetFiles(tmp.Path, ".*.tmp");
        Assert.Empty(leftovers);
    }

    [AvaloniaFact]
    public async Task TuneTab_ResetAsync_clears_togglesTouched()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject { ["TotalStep"] = 10 });

        var client = CreateTuneClient(tmp.Path);
        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var autoCopy = TestHelpers.GetPrivateField<CheckBox>(tab, "_autoCopy");
        autoCopy.IsChecked = true;
        Assert.True(TestHelpers.GetPrivateField<bool>(tab, "_togglesTouched"));

        TestHelpers.Click(TestHelpers.FindButton(tab, "Reset to defaults…"));
        TestHelpers.Click(TestHelpers.FindButton(tab, "Yes, reset"));
        await TestHelpers.FlushAsync();

        Assert.False(TestHelpers.GetPrivateField<bool>(tab, "_togglesTouched"));
        Assert.False(autoCopy.IsChecked == true);
    }

    [AvaloniaFact]
    public async Task TuneTab_ClearScopeAsync_discards_unsaved_state()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject
        {
            ["PerEngine"] = new JsonObject
            {
                ["supertonic"] = new JsonObject { ["TotalStep"] = 12 },
            },
        });

        var client = CreateTuneClient(tmp.Path);
        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var scope = TestHelpers.GetPrivateField<ComboBox>(tab, "_scope");
        scope.SelectedIndex = 1; // Engine scope

        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        fields["TotalStep"].Text = "16";
        TestHelpers.FlushUi();
        var state = TestHelpers.GetPrivateField<ScopedFields>(tab, "_state");
        Assert.True(state.Touched);

        TestHelpers.Click(TestHelpers.FindButton(tab, "Clear these overrides"));
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("overrides cleared", status.Text);
        Assert.False(state.Touched);
    }

    [AvaloniaFact]
    public async Task TuneTab_SaveAsync_guards_untouched_toggles_from_clobbering_external_Provider()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");
        SettingsFile.Write(path, new JsonObject { ["Provider"] = "auto" });

        var client = CreateTuneClient(tmp.Path);
        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        // External edit changes Provider to cpu without user touching checkboxes/provider in TuneTab
        SettingsFile.Write(path, new JsonObject { ["Provider"] = "cpu" });

        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();

        var saved = SettingsFile.Read(path);
        Assert.Equal("cpu", saved.String("Provider"));
    }

    [AvaloniaFact]
    public async Task TuneTab_SaveAndTest_aborts_on_invalid_input_and_uses_Seek_0_on_success()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject());
        var sent = new List<Request>();
        var client = CreateTuneClient(tmp.Path, sent);
        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        fields["RateClampCeiling"].Text = "999";

        sent.Clear();
        TestHelpers.Click(TestHelpers.FindButton(tab, "Save & test"));
        await TestHelpers.FlushAsync();

        Assert.DoesNotContain(sent, r => r.Verb is RequestVerb.Speak or RequestVerb.Seek);

        fields["RateClampCeiling"].Text = "1.2";
        sent.Clear();
        TestHelpers.Click(TestHelpers.FindButton(tab, "Save & test"));
        await TestHelpers.FlushAsync();

        var req = Assert.Single(sent, r => r.Verb is RequestVerb.Speak or RequestVerb.Seek);
        Assert.Equal(RequestVerb.Seek, req.Verb);
        Assert.Equal(0, req.Offset);
    }

    [AvaloniaFact]
    public async Task TuneTab_RefreshVoicePickerAsync_preserves_in_flight_voice_touch()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject());
        var voicesGate = new TaskCompletionSource<Response?>();

        var client = CreateTuneClient(
            tmp.Path,
            customSend: (req, _) => req.Verb == RequestVerb.Voices
                ? voicesGate.Task
                : Task.FromResult<Response?>(null));

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        // Populate engine combo manually while Voices RPC is paused in-flight, simulating user touch
        var engineBox = TestHelpers.GetPrivateField<ComboBox>(tab, "_engine");
        engineBox.ItemsSource = new[]
        {
            new PickerRow("supertonic", "Supertonic"),
            new PickerRow("piper", "Piper"),
        };
        engineBox.SelectedIndex = 1;
        Assert.True(TestHelpers.GetPrivateField<bool>(tab, "_voiceTouched"));

        voicesGate.SetResult(new Response { Ok = true, Voices = Voices() });
        await TestHelpers.FlushAsync();

        Assert.True(TestHelpers.GetPrivateField<bool>(tab, "_voiceTouched"));
        Assert.Equal("piper", (engineBox.SelectedItem as PickerRow)?.Value);
    }

    [AvaloniaFact]
    public async Task TuneTab_RefreshAsync_non_string_Provider_does_not_wedge_loading()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject { ["Provider"] = 42 });

        var client = CreateTuneClient(tmp.Path);
        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        Assert.False(TestHelpers.GetPrivateField<bool>(tab, "_loading"));
        var provider = TestHelpers.GetPrivateField<ComboBox>(tab, "_provider");
        Assert.Equal("auto", provider.SelectedItem as string);
    }

    [AvaloniaFact]
    public async Task TuneTab_BenchmarkAsync_prevents_reentrancy_and_removes_stale_MeasureAnyway()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject());

        var gate = new TaskCompletionSource<Response?>();
        int streamCalls = 0;
        var client = CreateTuneClient(
            tmp.Path,
            customStream: (_, _, _) =>
            {
                streamCalls++;
                return streamCalls == 1
                    ? Task.FromResult<Response?>(new Response { Ok = false, Error = "machine is busy" })
                    : gate.Task;
            });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        // Run 1 returns busy -> creates "Measure anyway"
        await tab.RunBenchmarkAsync();
        await TestHelpers.FlushAsync();
        Assert.NotNull(TestHelpers.TryFindButton(tab, "Measure anyway"));

        // Run 2 starts and stays pending while Run 3 attempts to re-enter
        var run2 = tab.RunBenchmarkAsync();
        var run3 = tab.RunBenchmarkAsync();
        Assert.Equal(2, streamCalls);
        Assert.Null(TestHelpers.TryFindButton(tab, "Measure anyway"));

        gate.SetResult(new Response { Ok = false, Error = "aborted" });
        await run2;
        await run3;
    }

    [AvaloniaFact]
    public void TuneTab_scopeNote_and_rows_do_not_sit_in_horizontal_StackPanel()
    {
        var client = TestHelpers.CreateFakeClient(_ => new Response { Ok = true });
        var tab = new TuneTab(client);

        var scopeNote = TestHelpers.GetPrivateField<TextBlock>(tab, "_scopeNote");
        Assert.False(scopeNote.Parent is StackPanel sp && sp.Orientation == Orientation.Horizontal);

        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        var totalStep = fields["TotalStep"];
        Assert.False(totalStep.Parent is StackPanel rowSp && rowSp.Orientation == Orientation.Horizontal);
    }

    [AvaloniaFact]
    public async Task TuneTab_StaleRefresh_Voices_after_SaveAsync_does_not_revert_toggles_or_status()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");
        SettingsFile.Write(path, new JsonObject { ["AutoCopy"] = false });

        var voicesGate1 = new TaskCompletionSource<Response?>();
        int voicesCalls = 0;
        var client = CreateTuneClient(
            tmp.Path,
            customSend: (req, _) =>
            {
                if (req.Verb != RequestVerb.Voices) return Task.FromResult<Response?>(null);
                voicesCalls++;
                return voicesCalls == 1
                    ? voicesGate1.Task
                    : Task.FromResult<Response?>(new Response { Ok = true, Voices = Voices() });
            });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var autoCopy = TestHelpers.GetPrivateField<CheckBox>(tab, "_autoCopy");
        autoCopy.IsChecked = true;
        TestHelpers.FlushUi();
        Assert.True(TestHelpers.GetPrivateField<bool>(tab, "_togglesTouched"));

        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.StartsWith("saved. In force now:", status.Text);

        voicesGate1.SetResult(new Response { Ok = true, Voices = Voices() });
        await TestHelpers.FlushAsync();

        Assert.True(autoCopy.IsChecked == true);
        Assert.StartsWith("saved. In force now:", status.Text);
        Assert.True(SettingsFile.Read(path).Bool("AutoCopy"));
    }

    [AvaloniaFact]
    public async Task TuneTab_TabControl_switch_stale_RefreshAsync_after_SaveAsync_does_not_revert_AutoCopy_or_status()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");
        SettingsFile.Write(path, new JsonObject { ["AutoCopy"] = false });

        var voicesGate = new TaskCompletionSource<Response?>();
        bool gateNextVoices = false;
        var client = CreateTuneClient(
            tmp.Path,
            customSend: (req, _) =>
            {
                if (req.Verb == RequestVerb.Voices && gateNextVoices)
                {
                    gateNextVoices = false;
                    return voicesGate.Task;
                }
                return Task.FromResult<Response?>(null);
            });

        var tab = new TuneTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Tune", Content = tab },
            },
            SelectedIndex = 0,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();
        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();

        gateNextVoices = true;
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        var autoCopy = TestHelpers.GetPrivateField<CheckBox>(tab, "_autoCopy");
        autoCopy.IsChecked = true;
        TestHelpers.FlushUi();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.StartsWith("saved. In force now:", status.Text);

        voicesGate.SetResult(new Response { Ok = true, Voices = Voices() });
        await TestHelpers.FlushAsync();

        Assert.True(autoCopy.IsChecked == true);
        Assert.StartsWith("saved. In force now:", status.Text);
        Assert.True(SettingsFile.Read(path).Bool("AutoCopy"));
    }

    [AvaloniaFact]
    public async Task TuneTab_StaleRefresh_ConfigNull_after_SaveAsync_does_not_overwrite_saved_status()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");
        SettingsFile.Write(path, new JsonObject { ["AutoCopy"] = false });

        var staleConfigGate = new TaskCompletionSource<Response?>();
        bool gateNextConfig = false;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config)
            {
                if (gateNextConfig)
                {
                    gateNextConfig = false;
                    return staleConfigGate.Task;
                }
                return Task.FromResult<Response?>(new Response { Ok = true, Config = Config(tmp.Path) });
            }
            if (req.Verb == RequestVerb.Voices)
                return Task.FromResult<Response?>(new Response { Ok = true, Voices = Voices() });
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new TuneTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Tune", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        gateNextConfig = true;
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.StartsWith("saved. In force now:", status.Text);

        staleConfigGate.SetResult(null);
        await TestHelpers.FlushAsync();

        Assert.StartsWith("saved. In force now:", status.Text);
    }

    [AvaloniaFact]
    public async Task TuneTab_Revert_with_null_or_slow_Config_restores_dirty_checkbox_and_togglesTouched()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");
        SettingsFile.Write(path, new JsonObject { ["AutoCopy"] = false, ["TotalStep"] = 8 });

        var revertConfigGate = new TaskCompletionSource<Response?>();
        bool gateNextConfig = false;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Config)
            {
                if (gateNextConfig)
                {
                    gateNextConfig = false;
                    return revertConfigGate.Task;
                }
                return Task.FromResult<Response?>(new Response { Ok = true, Config = Config(tmp.Path) });
            }
            if (req.Verb == RequestVerb.Voices)
                return Task.FromResult<Response?>(new Response { Ok = true, Voices = Voices() });
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var autoCopy = TestHelpers.GetPrivateField<CheckBox>(tab, "_autoCopy");
        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        autoCopy.IsChecked = true;
        fields["TotalStep"].Text = "12";
        TestHelpers.FlushUi();
        Assert.True(TestHelpers.GetPrivateField<bool>(tab, "_togglesTouched"));

        gateNextConfig = true;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        await TestHelpers.FlushAsync();

        // While Config is pending, dirty flags must not be cleared prematurely.
        Assert.True(TestHelpers.GetPrivateField<bool>(tab, "_togglesTouched"));

        revertConfigGate.SetResult(null);
        await TestHelpers.FlushAsync();

        Assert.False(autoCopy.IsChecked == true);
        Assert.False(TestHelpers.GetPrivateField<bool>(tab, "_togglesTouched"));
        Assert.False(TestHelpers.GetPrivateField<ScopedFields>(tab, "_state").Touched);
        Assert.Equal("8", fields["TotalStep"].Text);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TuneTab_Revert_followed_by_TabControl_switch_and_doubleClick_Revert_in_both_orders(bool firstResolvesFirst)
    {
        using var tmp = new TempDirectory();
        using var staleDir = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject { ["TotalStep"] = 8, ["AutoCopy"] = false });
        SettingsFile.Write(staleDir.File("settings.json"), new JsonObject { ["TotalStep"] = 99, ["AutoCopy"] = true });

        var gate1 = new TaskCompletionSource<Response?>();
        var gate2 = new TaskCompletionSource<Response?>();
        var tabSwitchGate = new TaskCompletionSource<Response?>();
        bool tabSwitchRequested = false;
        int phase = 0;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Voices)
                return Task.FromResult<Response?>(new Response { Ok = true, Voices = Voices() });
            if (req.Verb != RequestVerb.Config)
                return Task.FromResult<Response?>(new Response { Ok = true });

            return phase switch
            {
                1 => gate1.Task,
                2 => CatchTabSwitch(),
                3 => gate2.Task,
                _ => Task.FromResult<Response?>(new Response { Ok = true, Config = Config(tmp.Path) }),
            };

            Task<Response?> CatchTabSwitch()
            {
                tabSwitchRequested = true;
                return tabSwitchGate.Task;
            }
        });

        var tab = new TuneTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Tune", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        var autoCopy = TestHelpers.GetPrivateField<CheckBox>(tab, "_autoCopy");
        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        fields["TotalStep"].Text = "15";
        autoCopy.IsChecked = true;
        TestHelpers.FlushUi();

        var revertBtn = TestHelpers.FindButton(tab, "Revert");

        phase = 1;
        TestHelpers.Click(revertBtn);
        await TestHelpers.FlushAsync();

        phase = 2;
        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        phase = 3;
        TestHelpers.Click(revertBtn);
        await TestHelpers.FlushAsync();
        phase = 0;

        if (firstResolvesFirst)
        {
            gate1.SetResult(new Response { Ok = true, Config = Config(staleDir.Path) });
            await TestHelpers.FlushAsync();
            gate2.SetResult(new Response { Ok = true, Config = Config(tmp.Path) });
            await TestHelpers.FlushAsync();
        }
        else
        {
            gate2.SetResult(new Response { Ok = true, Config = Config(tmp.Path) });
            await TestHelpers.FlushAsync();
            gate1.SetResult(new Response { Ok = true, Config = Config(staleDir.Path) });
            await TestHelpers.FlushAsync();
        }

        if (tabSwitchRequested)
        {
            tabSwitchGate.SetResult(null);
            await TestHelpers.FlushAsync();
        }

        Assert.Equal("8", fields["TotalStep"].Text);
        Assert.False(autoCopy.IsChecked == true);
        Assert.False(TestHelpers.GetPrivateField<bool>(tab, "_togglesTouched"));
        Assert.False(TestHelpers.GetPrivateField<ScopedFields>(tab, "_state").Touched);
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.StartsWith("read from ", status.Text);
    }

    [AvaloniaFact]
    public async Task TuneTab_SaveAndTest_slow_Reload_superseded_by_Revert_does_not_speak_or_clobber()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject { ["TotalStep"] = 8 });

        var reloadGate = new TaskCompletionSource<Response?>();
        bool gateReload = true;
        var sent = new List<Request>();
        var client = CreateTuneClient(
            tmp.Path,
            sent,
            customSend: (req, _) =>
            {
                if (req.Verb == RequestVerb.Reload && gateReload)
                {
                    gateReload = false;
                    return reloadGate.Task;
                }
                return Task.FromResult<Response?>(null);
            });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        fields["TotalStep"].Text = "10";
        TestHelpers.FlushUi();

        sent.Clear();
        TestHelpers.Click(TestHelpers.FindButton(tab, "Save & test"));
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Revert"));
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.StartsWith("read from ", status.Text);

        reloadGate.SetResult(new Response { Ok = true });
        await TestHelpers.FlushAsync();

        Assert.DoesNotContain(sent, r => r.Verb is RequestVerb.Seek or RequestVerb.Speak);
        Assert.StartsWith("read from ", status.Text);
    }

    [AvaloniaFact]
    public async Task TuneTab_ClearScopeAsync_and_ResetAsync_overlapping_with_slow_RefreshAsync_preserve_status()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject
        {
            ["PerEngine"] = new JsonObject
            {
                ["supertonic"] = new JsonObject { ["TotalStep"] = 12 },
            },
        });

        var staleConfig1 = new TaskCompletionSource<Response?>();
        var staleConfig2 = new TaskCompletionSource<Response?>();
        int gateMode = 0;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Voices)
                return Task.FromResult<Response?>(new Response { Ok = true, Voices = Voices() });
            if (req.Verb == RequestVerb.Config)
            {
                if (gateMode == 1) { gateMode = 0; return staleConfig1.Task; }
                if (gateMode == 2) { gateMode = 0; return staleConfig2.Task; }
                return Task.FromResult<Response?>(new Response { Ok = true, Config = Config(tmp.Path) });
            }
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new TuneTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Tune", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        var scope = TestHelpers.GetPrivateField<ComboBox>(tab, "_scope");
        scope.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        gateMode = 1;
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Clear these overrides"));
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("overrides cleared", status.Text);

        staleConfig1.SetResult(null);
        await TestHelpers.FlushAsync();
        Assert.Contains("overrides cleared", status.Text);

        // Now repeat with ResetAsync
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject { ["TotalStep"] = 14 });
        scope.SelectedIndex = 0;
        await TestHelpers.FlushAsync();

        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        gateMode = 2;
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Reset to defaults…"));
        TestHelpers.Click(TestHelpers.FindButton(tab, "Yes, reset"));
        await TestHelpers.FlushAsync();
        Assert.Contains("reset to defaults:", status.Text);

        staleConfig2.SetResult(null);
        await TestHelpers.FlushAsync();
        Assert.Contains("reset to defaults:", status.Text);
    }

    [AvaloniaFact]
    public async Task TuneTab_BenchmarkAsync_late_progress_post_does_not_overwrite_final_status()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject());

        var client = CreateTuneClient(
            tmp.Path,
            customStream: (_, onReply, _) =>
            {
                onReply(new Response
                {
                    Ok = true,
                    Progress = new BenchmarkProgress(1, 4, new BenchmarkRow("cpu, 2 threads", 2, "cpu", 100.0, 0.25, 1.8, 0.18)),
                });
                return Task.FromResult<Response?>(new Response { Ok = false, Error = "benchmark cancelled" });
            });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        await tab.RunBenchmarkAsync();
        await TestHelpers.FlushAsync();

        var benchStatus = TestHelpers.GetPrivateField<TextBlock>(tab, "_benchmarkStatus");
        Assert.Equal("benchmark cancelled", benchStatus.Text);
    }

    [AvaloniaFact]
    public async Task TuneTab_SaveAsync_concurrent_TabControl_switch_during_Reload_preserves_saved_status()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject { ["TotalStep"] = 8 });

        var reloadGate = new TaskCompletionSource<Response?>();
        bool gateReload = true;
        int tabSwitchConfigCalls = 0;
        bool saving = false;

        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (req.Verb == RequestVerb.Reload && gateReload)
            {
                gateReload = false;
                return reloadGate.Task;
            }
            if (req.Verb == RequestVerb.Config)
            {
                if (saving) tabSwitchConfigCalls++;
                return Task.FromResult<Response?>(new Response { Ok = true, Config = Config(tmp.Path) });
            }
            if (req.Verb == RequestVerb.Voices)
                return Task.FromResult<Response?>(new Response { Ok = true, Voices = Voices() });
            return Task.FromResult<Response?>(new Response { Ok = true });
        });

        var tab = new TuneTab(client);
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Other", Content = new TextBlock { Text = "Other" } },
                new TabItem { Header = "Tune", Content = tab },
            },
            SelectedIndex = 1,
        };
        using var window = TestHelpers.HostInWindow(tabs);
        await TestHelpers.FlushAsync();

        saving = true;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();

        // Tab switch during Reload must be blocked by _pendingForceSeq
        tabs.SelectedIndex = 0;
        await TestHelpers.FlushAsync();
        tabs.SelectedIndex = 1;
        await TestHelpers.FlushAsync();
        Assert.Equal(0, tabSwitchConfigCalls);

        saving = false;
        reloadGate.SetResult(new Response { Ok = true });
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.StartsWith("saved. In force now:", status.Text);
    }

    [AvaloniaFact]
    public async Task TuneTab_ResetAsync_offline_daemon_updates_fields_toggles_and_prevents_resave_of_deleted_value()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");
        SettingsFile.Write(path, new JsonObject { ["TotalStep"] = 12, ["AutoCopy"] = true });

        bool online = true;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (!online) return Task.FromResult<Response?>(null);
            return Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Config => new Response { Ok = true, Config = Config(tmp.Path) },
                RequestVerb.Voices => new Response { Ok = true, Voices = Voices() },
                _ => new Response { Ok = true },
            });
        });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        var autoCopy = TestHelpers.GetPrivateField<CheckBox>(tab, "_autoCopy");
        Assert.Equal("12", fields["TotalStep"].Text);
        Assert.True(autoCopy.IsChecked == true);

        online = false;
        TestHelpers.Click(TestHelpers.FindButton(tab, "Reset to defaults…"));
        TestHelpers.Click(TestHelpers.FindButton(tab, "Yes, reset"));
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("reset to defaults:", status.Text);
        Assert.Equal("", fields["TotalStep"].Text);
        Assert.False(autoCopy.IsChecked == true);
        Assert.Null(SettingsFile.Read(path)["TotalStep"]);

        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();

        Assert.Null(SettingsFile.Read(path)["TotalStep"]);
    }

    [AvaloniaFact]
    public async Task TuneTab_ClearScopeAsync_offline_daemon_updates_scope_fields_and_clear_button()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");
        SettingsFile.Write(path, new JsonObject
        {
            ["TotalStep"] = 8,
            ["PerEngine"] = new JsonObject
            {
                ["supertonic"] = new JsonObject { ["TotalStep"] = 14 },
            },
        });

        bool online = true;
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            if (!online) return Task.FromResult<Response?>(null);
            return Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Config => new Response { Ok = true, Config = Config(tmp.Path) },
                RequestVerb.Voices => new Response { Ok = true, Voices = Voices() },
                _ => new Response { Ok = true },
            });
        });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var scope = TestHelpers.GetPrivateField<ComboBox>(tab, "_scope");
        scope.SelectedIndex = 1; // Engine scope
        await TestHelpers.FlushAsync();

        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        var clearScope = TestHelpers.GetPrivateField<Button>(tab, "_clearScope");
        Assert.Equal("14", fields["TotalStep"].Text);
        Assert.True(clearScope.IsEnabled);

        online = false;
        TestHelpers.Click(clearScope);
        await TestHelpers.FlushAsync();

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.Contains("overrides cleared", status.Text);
        Assert.Equal("8", fields["TotalStep"].Text);
        Assert.False(clearScope.IsEnabled);
    }

    [AvaloniaFact]
    public async Task TuneTab_SaveAsync_offline_daemon_updates_file_cache_so_scope_switch_does_not_revert_and_SaveAndTest_attempts_Seek()
    {
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");
        SettingsFile.Write(path, new JsonObject
        {
            ["TotalStep"] = 8,
            ["PerEngine"] = new JsonObject
            {
                ["supertonic"] = new JsonObject { ["TotalStep"] = 11 },
            },
        });

        bool online = true;
        var sent = new List<Request>();
        var client = TestHelpers.CreateAsyncFakeClient((req, _) =>
        {
            sent.Add(req);
            if (!online) return Task.FromResult<Response?>(null);
            return Task.FromResult<Response?>(req.Verb switch
            {
                RequestVerb.Config => new Response { Ok = true, Config = Config(tmp.Path) },
                RequestVerb.Voices => new Response { Ok = true, Voices = Voices() },
                _ => new Response { Ok = true },
            });
        });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var scope = TestHelpers.GetPrivateField<ComboBox>(tab, "_scope");
        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        scope.SelectedIndex = 1; // Engine scope
        await TestHelpers.FlushAsync();
        Assert.Equal("11", fields["TotalStep"].Text);

        online = false;
        fields["TotalStep"].Text = "15";
        TestHelpers.FlushUi();
        TestHelpers.Click(TestHelpers.FindButton(tab, "Save"));
        await TestHelpers.FlushAsync();

        Assert.Equal("saved.", status.Text);
        scope.SelectedIndex = 0; // All voices
        await TestHelpers.FlushAsync();
        Assert.Equal("8", fields["TotalStep"].Text);

        scope.SelectedIndex = 1; // Back to Engine scope
        await TestHelpers.FlushAsync();
        Assert.Equal("15", fields["TotalStep"].Text);

        // SaveAndTest while offline still returns true from SaveAsync and sends Seek
        fields["TotalStep"].Text = "16";
        TestHelpers.FlushUi();
        sent.Clear();
        TestHelpers.Click(TestHelpers.FindButton(tab, "Save & test"));
        await TestHelpers.FlushAsync();

        Assert.Contains(sent, r => r.Verb == RequestVerb.Seek);
        Assert.Equal("no daemon is running.", status.Text);
        Assert.Equal(16, SettingsFile.Read(path)["PerEngine"]!["supertonic"]!["TotalStep"]!.GetValue<int>());
    }

    [AvaloniaFact]
    public async Task TuneTab_ResetAsync_non_Global_scope_preserves_unsaved_togglesTouched()
    {
        // #158: SettingsReset.Apply only resets MachineKeys when scope is All, so
        // resetting an Engine or Voice scope must not wipe unsaved global toggle edits.
        using var tmp = new TempDirectory();
        string path = tmp.File("settings.json");
        SettingsFile.Write(path, new JsonObject
        {
            ["TotalStep"] = 8,
            ["ClipboardFallback"] = false,
            ["PerEngine"] = new JsonObject
            {
                ["supertonic"] = new JsonObject { ["TotalStep"] = 11 },
            },
        });

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Config => new Response { Ok = true, Config = Config(tmp.Path) },
            RequestVerb.Voices => new Response { Ok = true, Voices = Voices() },
            _ => new Response { Ok = true },
        });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var clipboardFallback = TestHelpers.GetPrivateField<CheckBox>(tab, "_clipboardFallback");
        clipboardFallback.IsChecked = true;
        TestHelpers.FlushUi();
        Assert.True(TestHelpers.GetPrivateField<bool>(tab, "_togglesTouched"));

        var scope = TestHelpers.GetPrivateField<ComboBox>(tab, "_scope");
        scope.SelectedIndex = 1; // Engine scope
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Reset to defaults…"));
        TestHelpers.Click(TestHelpers.FindButton(tab, "Yes, reset"));
        await TestHelpers.FlushAsync();

        Assert.True(TestHelpers.GetPrivateField<bool>(tab, "_togglesTouched"),
            "Resetting a non-All scope must keep _togglesTouched true so unsaved global toggles survive refresh.");
        Assert.True(clipboardFallback.IsChecked);
    }

    [Fact]
    public void SettingsFile_Write_stamps_CurrentSchemaVersion_without_downgrading_higher_versions_and_leaves_unstamped_files_clean()
    {
        using var tmp = new TempDirectory();
        string settingsPath = tmp.File("settings.json");

        SettingsFile.Write(settingsPath, new JsonObject { ["Provider"] = "cpu" });
        var fresh = SettingsFile.Read(settingsPath);
        Assert.Equal(VibeSuperTonic.Core.Settings.SettingsSchema.CurrentSchemaVersion, fresh["SchemaVersion"]?.GetValue<int>());

        SettingsFile.Write(settingsPath, new JsonObject { ["SchemaVersion"] = 8, ["Provider"] = "cpu" });
        var upgraded = SettingsFile.Read(settingsPath);
        Assert.Equal(VibeSuperTonic.Core.Settings.SettingsSchema.CurrentSchemaVersion, upgraded["SchemaVersion"]?.GetValue<int>());

        SettingsFile.Write(settingsPath, new JsonObject { ["SchemaVersion"] = 9, ["Provider"] = "cpu" });
        var upgradedFrom9 = SettingsFile.Read(settingsPath);
        Assert.Equal(VibeSuperTonic.Core.Settings.SettingsSchema.CurrentSchemaVersion, upgradedFrom9["SchemaVersion"]?.GetValue<int>());

        SettingsFile.Write(settingsPath, new JsonObject { ["SchemaVersion"] = 11, ["Provider"] = "cpu" });
        var future = SettingsFile.Read(settingsPath);
        Assert.Equal(11, future["SchemaVersion"]?.GetValue<int>());

        string pronPath = tmp.File("pronunciations.json");
        SettingsFile.Write(pronPath, new JsonObject { ["Enabled"] = true }, stampSchema: false);
        var pron = SettingsFile.Read(pronPath);
        Assert.Null(pron["SchemaVersion"]);
    }

    [AvaloniaFact]
    public async Task TuneTab_AllVoices_scope_keeps_all_global_knobs_enabled_even_when_Piper_is_active()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject { ["VoiceId"] = "piper:en_US-lessac-medium" });

        var piperOnly = new VoicesPayload(
            [TestHelpers.MakeVoice("piper:en_US-lessac-medium", "piper", "lessac-medium", isDefault: true, languageCode: "en_US", language: "en_US", quality: "medium")],
            [], "/tmp/store", null, null);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Config => new Response { Ok = true, Config = Config(tmp.Path) with { Voice = "piper:en_US-lessac-medium" } },
            RequestVerb.Voices => new Response { Ok = true, Voices = piperOnly },
            _ => new Response { Ok = true },
        });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var scope = TestHelpers.GetPrivateField<ComboBox>(tab, "_scope");
        Assert.Equal("All", (scope.SelectedItem as PickerRow)?.Value);

        var fields = TestHelpers.GetPrivateField<Dictionary<string, TextBox>>(tab, "_fields");
        var precision = TestHelpers.GetPrivateField<ComboBox>(tab, "_precision");

        Assert.True(fields["Language"].IsEnabled);
        Assert.True(fields["TotalStep"].IsEnabled);
        Assert.True(fields["RateClampCeiling"].IsEnabled);
        Assert.True(fields["CfgScale"].IsEnabled);
        Assert.True(precision.IsEnabled);
    }

    [AvaloniaFact]
    public async Task TuneTab_with_zero_installed_voices_does_not_display_supertonic_M1()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject());

        var emptyVoices = new VoicesPayload([], [], "/tmp/store", null, null);
        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Config => new Response { Ok = true, Config = Config(tmp.Path) },
            RequestVerb.Voices => new Response { Ok = true, Voices = emptyVoices },
            _ => new Response { Ok = true },
        });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        var scope = TestHelpers.GetPrivateField<ComboBox>(tab, "_scope");
        var scopeLabels = ((IReadOnlyList<PickerRow>)scope.ItemsSource!).Select(r => r.Label).ToList();
        Assert.DoesNotContain(scopeLabels, l => l.Contains("M1", StringComparison.Ordinal));
        Assert.DoesNotContain(scopeLabels, l => l.Contains("Supertonic", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task TuneTab_SaveAndTest_status_omits_steps_when_active_voice_has_no_diffusion_steps()
    {
        using var tmp = new TempDirectory();
        SettingsFile.Write(tmp.File("settings.json"), new JsonObject { ["VoiceId"] = "piper:en_US-lessac-medium" });

        var piperOnly = new VoicesPayload(
            [TestHelpers.MakeVoice("piper:en_US-lessac-medium", "piper", "lessac-medium", isDefault: true, languageCode: "en_US", language: "en_US", quality: "medium")],
            [], "/tmp/store", null, null);

        var client = TestHelpers.CreateFakeClient(req => req.Verb switch
        {
            RequestVerb.Config => new Response { Ok = true, Config = Config(tmp.Path) with { Voice = "piper:en_US-lessac-medium" } },
            RequestVerb.Voices => new Response { Ok = true, Voices = piperOnly },
            _ => new Response { Ok = true },
        });

        var tab = new TuneTab(client);
        using var window = TestHelpers.HostInWindow(tab);
        await TestHelpers.FlushAsync();

        TestHelpers.Click(TestHelpers.FindButton(tab, "Save & test"));
        await TestHelpers.FlushAsync(6);

        var status = TestHelpers.GetPrivateField<TextBlock>(tab, "_status");
        Assert.StartsWith("saved.", status.Text);
        Assert.DoesNotContain("steps", status.Text!, StringComparison.OrdinalIgnoreCase);
    }
}
