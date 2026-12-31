using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Launcher.Bench;
using VibeSuperTonic.Launcher.Integrity;
using VibeSuperTonic.Launcher.Ui;
using VibeSuperTonic.Launcher.Ui.Controls;
using Xunit;

namespace VibeSuperTonic.Launcher.Tests;

public sealed class Phase3LauncherResponsivenessAndMeasurementTests
{
    private static Voice KokoroVoice(string bare) =>
        new(bare, $"VibeSuperTonic Kokoro {bare}", "Female", VoiceEngine.Kokoro,
            QualifiedIdOverride: $"kokoro:{bare}", SampleRate: 24000);

    private static Voice PhononVoice(string bare) =>
        new(bare, $"VibeSuperTonic Phonon {bare}", "Female", VoiceEngine.Phonon,
            QualifiedIdOverride: $"phonon:{bare}", SampleRate: 24000);

    private static BenchmarkMachine FactsFor(string voiceId)
    {
        var parsed = VoiceId.Parse(voiceId);
        string engine = parsed.Engine == VoiceEngine.Unspecified
            ? EngineCapabilities.Supertonic.Key
            : EngineCapabilities.KeyFor(parsed.Engine);
        string precision = parsed.Engine == VoiceEngine.Kokoro ? "int8" : "fp32";
        return new BenchmarkMachine(
            MachineId: "m-test-p3",
            Cpu: "TestCPU",
            LogicalProcessors: 8,
            ModelSet: $"fp-{engine}",
            TotalStep: 6,
            Voice: voiceId,
            Language: "en",
            PowerState: "ac",
            IdleCpuPercent: 2.0,
            Engine: engine,
            Precision: precision);
    }

    private static BenchmarkProfile MakeProfile(string voiceId, int threads = 4, string provider = "cpu")
    {
        var machine = FactsFor(voiceId);
        var row = new BenchmarkRow($"{threads}", threads, provider, 220.0, 0.22, 2.5, 0.55, Spread: 0.05);
        return new BenchmarkProfile(
            Threads: threads,
            Provider: provider,
            MeasuredUtc: "2026-12-31T12:00:00Z",
            Machine: machine,
            Table: new[] { row },
            NotVaried: new[] { "inter-op threads" },
            SampleSeconds: 1.0,
            TieBand: 0.08);
    }

    [Fact]
    public async Task MeasurementCoordinator_enforces_downloaded_only_and_marks_sibling_voice_needs_measurement()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"vst-p3-coord-dl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string statePath = Path.Combine(tmp, "measurement-state.json");
            string benchPath = Path.Combine(tmp, "benchmark.json");
            var installed = new List<Voice> { KokoroVoice("af_heart") };
            var sweptVoices = new List<string>();

            var coord = new MeasurementCoordinator(
                statePath,
                benchPath,
                () => installed.ToArray(),
                FactsFor,
                runSweepAsync: (voiceId, _, _, _, onRow, _) =>
                {
                    sweptVoices.Add(voiceId);
                    var profile = MakeProfile(voiceId);
                    onRow?.Report(new BenchmarkProgress(1, 1, profile.Table[0]));
                    return Task.FromResult(new SweepOutcome(profile, new[] { "ok" }));
                });

            // Measure first downloaded voice.
            var firstSnap = await coord.RefreshAsync();
            Assert.Single(firstSnap.Voices);
            Assert.Single(firstSnap.Pending);
            Assert.Equal("kokoro:af_heart", firstSnap.Pending[0].VoiceId);

            var res1 = await coord.MeasurePendingAsync();
            Assert.Equal(1, res1.MeasuredCount);
            Assert.Equal(new[] { "kokoro:af_heart" }, sweptVoices);

            // Download a second voice sharing the Kokoro model fingerprint: must be NeedsMeasurement.
            installed.Add(KokoroVoice("bf_emma"));
            var afterAdd = await coord.MarkNeedsMeasurementAsync("kokoro:bf_emma", "downloaded");
            Assert.Equal(2, afterAdd.Voices.Count);
            Assert.Single(afterAdd.Measured);
            Assert.Single(afterAdd.Pending);
            Assert.Equal("kokoro:bf_emma", afterAdd.Pending[0].VoiceId);
            Assert.Equal(MeasurementStatus.NeedsMeasurement, afterAdd.Pending[0].Status);

            // Attempting to measure an un-downloaded voice is strictly rejected.
            var uninstalledRes = await coord.MeasureSingleVoiceAsync("kokoro:not_installed");
            Assert.Equal(0, uninstalledRes.Attempted);
            Assert.Single(sweptVoices); // still only af_heart

            // Removing bf_emma prunes it cleanly.
            installed.RemoveAll(v => v.Id == "bf_emma");
            var afterRemove = await coord.RemoveVoiceAsync("kokoro:bf_emma");
            Assert.Single(afterRemove.Voices);
            Assert.Empty(afterRemove.Pending);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MeasurementCoordinator_cancel_mid_batch_preserves_completed_and_marks_interrupted_cancelled()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"vst-p3-coord-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string statePath = Path.Combine(tmp, "measurement-state.json");
            string benchPath = Path.Combine(tmp, "benchmark.json");
            var installed = new List<Voice>
            {
                KokoroVoice("af_heart"),
                KokoroVoice("bf_emma"),
                PhononVoice("alba"),
            };

            using var cts = new CancellationTokenSource();
            var coord = new MeasurementCoordinator(
                statePath,
                benchPath,
                () => installed.ToArray(),
                FactsFor,
                runSweepAsync: async (voiceId, _, _, _, _, ct) =>
                {
                    if (voiceId.EndsWith("af_heart", StringComparison.OrdinalIgnoreCase))
                    {
                        return new SweepOutcome(MakeProfile(voiceId), Array.Empty<string>());
                    }

                    // Trigger cancellation while bf_emma is InProgress.
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    await Task.CompletedTask;
                    return new SweepOutcome(null, Array.Empty<string>());
                });

            var batch = await coord.MeasurePendingAsync(ct: cts.Token);
            Assert.True(batch.Cancelled);
            Assert.Equal(1, batch.MeasuredCount);

            var reloaded = MeasurementStateStore.Load(statePath);
            Assert.Equal(MeasurementStatus.Measured, reloaded.Voices["kokoro:af_heart"].Status);
            Assert.Equal(MeasurementStatus.Cancelled, reloaded.Voices["kokoro:bf_emma"].Status);
            Assert.Equal(MeasurementStatus.NeedsMeasurement, reloaded.Voices["phonon:alba"].Status);

            // BenchmarkStore must also retain the completed profile for af_heart.
            var stored = BenchmarkStore.LoadFor(benchPath, FactsFor("kokoro:af_heart"));
            Assert.NotNull(stored);
            Assert.Equal("kokoro:af_heart", stored!.Machine.Voice);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MeasurementCoordinator_load_guard_refusal_stops_unforced_queue_cleanly()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"vst-p3-coord-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string statePath = Path.Combine(tmp, "measurement-state.json");
            string benchPath = Path.Combine(tmp, "benchmark.json");
            var installed = new List<Voice>
            {
                KokoroVoice("af_heart"),
                KokoroVoice("bf_emma"),
                PhononVoice("alba"),
            };
            var swept = new List<string>();

            var coord = new MeasurementCoordinator(
                statePath,
                benchPath,
                () => installed.ToArray(),
                FactsFor,
                runSweepAsync: (voiceId, _, _, _, _, _) =>
                {
                    swept.Add(voiceId);
                    if (voiceId.EndsWith("af_heart", StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult(new SweepOutcome(MakeProfile(voiceId), Array.Empty<string>()));

                    return Task.FromResult(new SweepOutcome(null, Array.Empty<string>(), Refusal: "Machine is 42% busy."));
                });

            var batch = await coord.MeasurePendingAsync(force: false);
            Assert.Equal(1, batch.MeasuredCount);
            Assert.NotNull(batch.Refusal);
            Assert.Equal(new[] { "kokoro:af_heart", "kokoro:bf_emma" }, swept);

            var doc = MeasurementStateStore.Load(statePath);
            Assert.Equal(MeasurementStatus.Measured, doc.Voices["kokoro:af_heart"].Status);
            Assert.Equal(MeasurementStatus.NeedsMeasurement, doc.Voices["kokoro:bf_emma"].Status);
            Assert.Equal(MeasurementStatus.NeedsMeasurement, doc.Voices["phonon:alba"].Status);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MeasurementCoordinator_prevents_concurrent_Benchmark_and_ThreadSweep_runs()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"vst-p3-coord-mutex-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string statePath = Path.Combine(tmp, "measurement-state.json");
            string benchPath = Path.Combine(tmp, "benchmark.json");
            var installed = new List<Voice> { KokoroVoice("af_heart") };

            int activeRuns = 0;
            int maxConcurrent = 0;
            var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var coord = new MeasurementCoordinator(
                statePath,
                benchPath,
                () => installed.ToArray(),
                FactsFor,
                runSweepAsync: async (voiceId, _, _, _, _, _) =>
                {
                    int cur = Interlocked.Increment(ref activeRuns);
                    maxConcurrent = Math.Max(maxConcurrent, cur);
                    await Task.Yield();
                    Interlocked.Decrement(ref activeRuns);
                    return new SweepOutcome(MakeProfile(voiceId), Array.Empty<string>());
                });

            var presetTask = coord.RunExclusiveAsync("Preset benchmark", "kokoro:af_heart", async _ =>
            {
                int cur = Interlocked.Increment(ref activeRuns);
                maxConcurrent = Math.Max(maxConcurrent, cur);
                firstEntered.TrySetResult();
                await releaseFirst.Task;
                Interlocked.Decrement(ref activeRuns);
                return 1;
            });

            await firstEntered.Task;
            Assert.True(coord.IsBusy);

            var sweepTask = coord.MeasurePendingAsync();
            await Task.Delay(40);
            Assert.False(sweepTask.IsCompleted);

            releaseFirst.TrySetResult();
            await Task.WhenAll(presetTask, sweepTask);

            Assert.Equal(1, maxConcurrent);
            Assert.False(coord.IsBusy);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Checks_BenchmarkCheck_and_MeasurePending_inspect_all_downloaded_voices()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"vst-p3-checks-all-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string statePath = Path.Combine(tmp, "measurement-state.json");
            string benchPath = Path.Combine(tmp, "benchmark.json");
            var installed = new List<Voice> { KokoroVoice("af_heart"), KokoroVoice("bf_emma") };
            var settings = new EngineSettings { OnnxThreads = CpuBudget.Auto, TotalStep = 6, Language = "en" };
            settings.SetVoice("kokoro:af_heart");

            // Pre-measure ONLY the first voice.
            var p1 = MakeProfile("kokoro:af_heart");
            Assert.True(BenchmarkStore.TrySaveFor(benchPath, p1, out _));
            MeasurementStateStore.MarkMeasured(statePath, "kokoro:af_heart", p1);

            var before = Checks.EvaluateBenchmarkCheck(installed, settings, statePath, benchPath, FactsFor);
            Assert.False(before.Ok);
            Assert.Equal(CheckSeverity.Warning, before.Severity);
            Assert.Equal("benchmark", before.RepairKey);
            Assert.Contains("pending", before.Detail, StringComparison.OrdinalIgnoreCase);

            var coord = new MeasurementCoordinator(
                statePath,
                benchPath,
                () => installed.ToArray(),
                FactsFor,
                runSweepAsync: (voiceId, _, _, _, _, _) =>
                    Task.FromResult(new SweepOutcome(MakeProfile(voiceId), Array.Empty<string>())));

            var logs = new List<string>();
            bool ok = await Checks.MeasurePendingWithCoordinatorAsync(coord, new Progress<string>(logs.Add), CancellationToken.None);
            Assert.True(ok);

            var after = Checks.EvaluateBenchmarkCheck(installed, settings, statePath, benchPath, FactsFor);
            Assert.True(after.Ok);
            Assert.Equal(CheckSeverity.Info, after.Severity);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Registration_BeginBatch_coalesces_multiple_register_calls_into_one()
    {
        int calls = 0;
        var prev = Registration.RegisterHandlerForTest;
        Registration.RegisterHandlerForTest = (_, _, _) =>
        {
            calls++;
            return 0;
        };
        try
        {
            int rc = Registration.RunCoalesced(() =>
            {
                Assert.Equal(0, Registration.Register());
                Assert.Equal(0, Registration.Register());
                Assert.Equal(0, Registration.Register());
                Assert.Equal(0, calls);
            });

            Assert.Equal(0, rc);
            Assert.Equal(1, calls);
        }
        finally
        {
            Registration.RegisterHandlerForTest = prev;
        }
    }

    [Fact]
    public async Task RepairPlanner_runs_consent_prerequisites_before_register_and_runs_register_even_when_declined()
    {
        var executed = new List<string>();
        bool modelsInstalled = false;

        IReadOnlyList<CheckResult> BuildChecks() =>
        [
            new CheckResult(
                "HKLM voice tokens", CheckSeverity.Error, Ok: false, "missing", null,
                Repair: (_, _) => { executed.Add("register"); return Task.FromResult(true); },
                RepairKey: "register"),
            new CheckResult(
                "Voice engines & models", CheckSeverity.Error, Ok: modelsInstalled,
                modelsInstalled ? "present" : "missing", null,
                Repair: (_, _) => { executed.Add("models"); modelsInstalled = true; return Task.FromResult(true); },
                NeedsConsent: true, RepairKey: "models"),
            new CheckResult(
                "Machine benchmark", CheckSeverity.Warning, Ok: false, "pending", null,
                Repair: (_, _) => { executed.Add("benchmark"); return Task.FromResult(true); },
                RepairKey: "benchmark"),
        ];

        await RepairPlanner.ExecuteAllAsync(
            initialChecks: BuildChecks(),
            refreshChecks: BuildChecks,
            confirmConsent: _ => true,
            log: _ => { },
            progress: null,
            ct: CancellationToken.None);

        Assert.Equal(new[] { "models", "register", "benchmark" }, executed);

        // Now decline consent for models: register must still run once before benchmark.
        executed.Clear();
        modelsInstalled = false;
        await RepairPlanner.ExecuteAllAsync(
            initialChecks: BuildChecks(),
            refreshChecks: BuildChecks,
            confirmConsent: _ => false,
            log: _ => { },
            progress: null,
            ct: CancellationToken.None);

        Assert.Equal(new[] { "register", "benchmark" }, executed);
    }

    [Fact]
    public void GdiResourceTracker_disposes_every_registered_ToolTip_and_Font()
    {
        var tracker = new GdiResourceTracker();
        var font = tracker.CreateFont(SystemFonts.DefaultFont, FontStyle.Bold);
        var tip = tracker.CreateToolTip();
        bool tipDisposed = false;
        tip.Disposed += (_, _) => tipDisposed = true;
        Assert.Equal(2, tracker.TrackedCount);
        Assert.True(font.GetHeight() > 0);

        tracker.Dispose();

        Assert.Equal(0, tracker.TrackedCount);
        Assert.True(tipDisposed);
        Assert.ThrowsAny<Exception>(() => _ = font.GetHeight());
    }

    [Fact]
    public void WinForms_tabs_and_panels_satisfy_layout_and_GDI_contracts()
    {
        using (var monitor = new MonitorTab())
        {
            var gridField = typeof(MonitorTab).GetField("_sessionsGrid", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var grid = (DataGridView)gridField.GetValue(monitor)!;
            Assert.True(grid.Columns["Voice"]!.Width >= 180);
        }

        using (var advanced = new AdvancedTab())
        {
            Assert.True(advanced.AutoScroll);
            var resolvedField = typeof(AdvancedTab).GetField("_dataDirResolved", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var openField = typeof(AdvancedTab).GetField("_dataDirOpen", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var resolved = (Label)resolvedField.GetValue(advanced)!;
            var open = (Button)openField.GetValue(advanced)!;
            Assert.IsType<TableLayoutPanel>(resolved.Parent);
            Assert.Same(resolved.Parent, open.Parent);
        }

        using (var sweep = new MachineSweepPanel())
        {
            var queuePanelField = typeof(MachineSweepPanel).GetField("_queuePanel", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var queuePanel = queuePanelField.GetValue(sweep) as MeasurementQueuePanel;
            Assert.NotNull(queuePanel);
        }

        using (var voices = new VoicesTab())
        {
            var listField = typeof(VoicesTab).GetField("_list", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var list = (ListView)listField.GetValue(voices)!;
            Assert.Contains(list.Columns.Cast<ColumnHeader>(), c => c.Text == "Measurement");
        }

        using (var tune = new TuneTab())
        {
            var statusField = typeof(TuneTab).GetField("_statusLabel", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var badgeField = typeof(TuneTab).GetField("_measurementBadge", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.IsType<Label>(statusField.GetValue(tune));
            Assert.IsType<Label>(badgeField.GetValue(tune));
        }

        using var status = new StatusTab();
        using var export = new ExportTab();
        using var bench = new BenchmarkTab();
        using var about = new AboutTab();
        using var banner = new UpdateBanner();
    }

    [Fact]
    public async Task MeasurementCoordinator_retains_measured_and_failed_statuses_in_snapshot_and_on_disk_immediately_after_completion()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"vst-p3-retain-status-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string statePath = Path.Combine(tmp, "measurement-state.json");
            string benchPath = Path.Combine(tmp, "benchmark.json");
            var installed = new List<Voice> { KokoroVoice("af_heart"), KokoroVoice("bf_emma") };

            var coord = new MeasurementCoordinator(
                statePath,
                benchPath,
                () => installed.ToArray(),
                FactsFor,
                runSweepAsync: (voiceId, _, _, _, onRow, _) =>
                {
                    if (voiceId.EndsWith("af_heart", StringComparison.OrdinalIgnoreCase))
                    {
                        var profile = MakeProfile(voiceId);
                        onRow?.Report(new BenchmarkProgress(1, 1, profile.Table[0]));
                        return Task.FromResult(new SweepOutcome(profile, new[] { "ok" }));
                    }

                    return Task.FromResult(new SweepOutcome(null, new[] { "sweep failed" }));
                });

            var batch = await coord.MeasurePendingAsync();
            Assert.Equal(1, batch.MeasuredCount);
            Assert.Equal(1, batch.FailedCount);
            Assert.False(batch.Cancelled);

            // Snapshot immediately after completion must preserve Measured and Failed (never revert to InProgress/NeedsMeasurement).
            var snap = coord.CurrentSnapshot;
            Assert.False(snap.IsBusy);
            Assert.Null(snap.ActiveVoiceId);
            Assert.Single(snap.Measured);
            Assert.Equal("kokoro:af_heart", snap.Measured[0].VoiceId);
            Assert.Equal(MeasurementStatus.Measured, snap.Voices.Single(v => v.VoiceId == "kokoro:af_heart").Status);
            Assert.Equal(MeasurementStatus.Failed, snap.Voices.Single(v => v.VoiceId == "kokoro:bf_emma").Status);

            // Persisted measurement-state.json on disk must also retain Measured and Failed immediately after completion.
            var onDisk = MeasurementStateStore.Load(statePath);
            Assert.Equal(MeasurementStatus.Measured, onDisk.Voices["kokoro:af_heart"].Status);
            Assert.False(string.IsNullOrWhiteSpace(onDisk.Voices["kokoro:af_heart"].Summary));
            Assert.Null(onDisk.Voices["kokoro:af_heart"].LastReason);
            Assert.Equal(MeasurementStatus.Failed, onDisk.Voices["kokoro:bf_emma"].Status);
            Assert.Equal("sweep failed", onDisk.Voices["kokoro:bf_emma"].LastError);

            // Running a concurrent RefreshAsync during RunExclusiveAsync (e.g. preset benchmark) must not revert Measured.
            await coord.RunExclusiveAsync("Preset benchmark", "kokoro:af_heart", async ct =>
            {
                var midSnap = await coord.RefreshAsync(ct);
                Assert.Equal(MeasurementStatus.Measured, midSnap.Voices.Single(v => v.VoiceId == "kokoro:af_heart").Status);
                return 0;
            });

            var afterExclusiveDisk = MeasurementStateStore.Load(statePath);
            Assert.Equal(MeasurementStatus.Measured, afterExclusiveDisk.Voices["kokoro:af_heart"].Status);
            Assert.Equal(MeasurementStatus.Measured, coord.CurrentSnapshot.Voices.Single(v => v.VoiceId == "kokoro:af_heart").Status);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WinForms_tabs_and_panels_ignore_off_thread_callbacks_when_handle_not_created_or_disposed()
    {
        // Keep the test synchronous so WinForms' per-thread AutoInstall SynchronizationContext
        // can never trap an async continuation on a thread without a Win32 message loop, while
        // still dispatching every callback from a genuine background thread-pool thread.
        static void RunOffThread(Action action) => Task.Run(action).GetAwaiter().GetResult();
        static void RunOffThreadAsync(Func<Task> action) => Task.Run(action).GetAwaiter().GetResult();

        string tmp = Path.Combine(Path.GetTempPath(), $"vst-p3-ui-handle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string statePath = Path.Combine(tmp, "measurement-state.json");
            string benchPath = Path.Combine(tmp, "benchmark.json");
            var installed = new List<Voice> { KokoroVoice("af_heart") };

            var coord = new MeasurementCoordinator(
                statePath,
                benchPath,
                () => installed.ToArray(),
                FactsFor,
                runSweepAsync: (voiceId, _, _, _, onRow, _) =>
                {
                    var profile = MakeProfile(voiceId);
                    onRow?.Report(new BenchmarkProgress(1, 1, profile.Table[0]));
                    return Task.FromResult(new SweepOutcome(profile, new[] { "ok" }));
                });

            using (var panel = new MeasurementQueuePanel(coord, autoRefresh: false))
            {
                Assert.False(panel.IsHandleCreated);
                var summaryField = typeof(MeasurementQueuePanel).GetField("_summaryLabel", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var listField = typeof(MeasurementQueuePanel).GetField("_voicesList", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var summary = (Label)summaryField.GetValue(panel)!;
                var list = (ListView)listField.GetValue(panel)!;
                string initialSummary = summary.Text;

                RunOffThreadAsync(() => coord.MeasurePendingAsync());
                RunOffThreadAsync(() => panel.RefreshStateAsync());

                // Off-thread callbacks before handle creation must neither throw nor mutate controls off-thread.
                Assert.Equal(initialSummary, summary.Text);
                Assert.Empty(list.Items);

                panel.Dispose();
                RunOffThreadAsync(() => coord.MeasureAllDownloadedAsync());
            }

            var busySnap = new MeasurementQueueSnapshot(
                Voices: Array.Empty<VoiceMeasurementRecord>(),
                Pending: Array.Empty<VoiceMeasurementRecord>(),
                Measured: Array.Empty<VoiceMeasurementRecord>(),
                IsBusy: true,
                IsCancelling: false,
                ActiveOperation: "Measuring",
                ActiveVoiceId: "kokoro:af_heart",
                ActiveEngine: "kokoro",
                ActiveStep: "Row 1/1",
                StepIndex: 1,
                StepTotal: 1,
                QueueIndex: 1,
                QueueTotal: 1,
                LastRefusal: null,
                LastNotice: null);
            var idleSnap = busySnap with { IsBusy = false, ActiveVoiceId = null, ActiveStep = null, LastNotice = "Done." };
            var progress = new BenchmarkProgress(1, 1, new BenchmarkRow("4", 4, "cpu", 220.0, 0.22, 2.5, 0.55, Spread: 0.05));

            static MethodInfo PrivateMethod(Type type, string name) =>
                type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

            using (var status = new StatusTab())
            {
                Assert.False(status.IsHandleCreated);
                var handler = PrivateMethod(typeof(StatusTab), "OnCoordinatorSnapshotChanged");
                RunOffThread(() =>
                {
                    handler.Invoke(status, new object[] { busySnap });
                    handler.Invoke(status, new object[] { idleSnap });
                });
                status.Dispose();
                RunOffThread(() => handler.Invoke(status, new object[] { idleSnap }));
            }

            using (var voices = new VoicesTab())
            {
                Assert.False(voices.IsHandleCreated);
                var handler = PrivateMethod(typeof(VoicesTab), "OnMeasurementSnapshotChanged");
                RunOffThread(() => handler.Invoke(voices, new object[] { busySnap }));
                voices.Dispose();
                RunOffThread(() => handler.Invoke(voices, new object[] { idleSnap }));
            }

            using (var bench = new BenchmarkTab())
            {
                Assert.False(bench.IsHandleCreated);
                var labelField = typeof(BenchmarkTab).GetField("_progressLabel", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var label = (Label)labelField.GetValue(bench)!;
                string before = label.Text;
                var handler = PrivateMethod(typeof(BenchmarkTab), "OnCoordinatorSnapshotChanged");
                RunOffThread(() => handler.Invoke(bench, new object[] { busySnap }));
                Assert.Equal(before, label.Text);
                bench.Dispose();
                RunOffThread(() => handler.Invoke(bench, new object[] { idleSnap }));
            }

            using (var sweep = new MachineSweepPanel())
            {
                Assert.False(sweep.IsHandleCreated);
                var progressField = typeof(MachineSweepPanel).GetField("_progress", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var logField = typeof(MachineSweepPanel).GetField("_log", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var resultsField = typeof(MachineSweepPanel).GetField("_results", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var progressLabel = (Label)progressField.GetValue(sweep)!;
                var logBox = (TextBox)logField.GetValue(sweep)!;
                var resultsList = (ListView)resultsField.GetValue(sweep)!;
                string before = progressLabel.Text;

                var onSnap = PrivateMethod(typeof(MachineSweepPanel), "OnCoordinatorSnapshotChanged");
                var onLog = PrivateMethod(typeof(MachineSweepPanel), "OnCoordinatorLogMessage");
                var onRow = PrivateMethod(typeof(MachineSweepPanel), "OnCoordinatorRowMeasured");
                RunOffThread(() =>
                {
                    onSnap.Invoke(sweep, new object[] { busySnap });
                    onLog.Invoke(sweep, new object[] { "off-thread log" });
                    onRow.Invoke(sweep, new object[] { progress });
                });
                Assert.Equal(before, progressLabel.Text);
                Assert.Equal(0, logBox.TextLength);
                Assert.Empty(resultsList.Items);

                sweep.Dispose();
                RunOffThread(() =>
                {
                    onSnap.Invoke(sweep, new object[] { idleSnap });
                    onLog.Invoke(sweep, new object[] { "after dispose" });
                    onRow.Invoke(sweep, new object[] { progress });
                });
            }

            using (var tune = new TuneTab())
            {
                Assert.False(tune.IsHandleCreated);
                var badgeField = typeof(TuneTab).GetField("_measurementBadge", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var badge = (Label)badgeField.GetValue(tune)!;
                bool beforeVisible = badge.Visible;
                var handler = PrivateMethod(typeof(TuneTab), "OnCoordinatorSnapshotChanged");
                RunOffThread(() => handler.Invoke(tune, new object[] { busySnap }));
                Assert.Equal(beforeVisible, badge.Visible);
                tune.Dispose();
                RunOffThread(() => handler.Invoke(tune, new object[] { idleSnap }));
            }

            using (var export = new ExportTab())
            {
                Assert.False(export.IsHandleCreated);
                var logField = typeof(ExportTab).GetField("_log", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var logBox = (TextBox)logField.GetValue(export)!;
                var logLine = PrivateMethod(typeof(ExportTab), "LogLine");
                RunOffThread(() => logLine.Invoke(export, new object[] { "off-thread export log" }));
                Assert.Equal(0, logBox.TextLength);
                export.Dispose();
                RunOffThread(() => logLine.Invoke(export, new object[] { "after dispose export log" }));
            }
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }
}
