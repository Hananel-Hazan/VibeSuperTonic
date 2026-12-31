using System.Text.Json;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Synthesis;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class MeasurementStateStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), $"vst-mstate-{Guid.NewGuid():N}");

    private string StatePath => Path.Combine(_dir, MeasurementStateStore.FileName);
    private string BenchPath => Path.Combine(_dir, BenchmarkStore.FileName);

    public MeasurementStateStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static BenchmarkMachine Machine(
        string voice,
        string engine = "supertonic",
        string precision = "fp32",
        string modelSet = "fp-1",
        int totalStep = 8,
        int logicalProcessors = 16,
        string machineId = "mach-1") =>
        new(
            MachineId: machineId,
            Cpu: "Test CPU",
            LogicalProcessors: logicalProcessors,
            ModelSet: modelSet,
            TotalStep: totalStep,
            Voice: voice,
            Language: "en",
            PowerState: PowerStates.Ac,
            IdleCpuPercent: 2.0,
            Engine: engine,
            Precision: precision);

    private static BenchmarkProfile ProfileFor(
        BenchmarkMachine machine,
        int threads = 4,
        string provider = "cpu",
        double wallMs = 120.0,
        double rtf = 0.25) =>
        new(
            Threads: threads,
            Provider: provider,
            MeasuredUtc: "2026-12-31T12:00:00.0000000Z",
            Machine: machine,
            Table:
            [
                new BenchmarkRow(
                    threads == CpuBudget.Auto ? "auto" : threads.ToString(),
                    threads, provider, wallMs, rtf, threads, wallMs / 1000.0),
            ],
            NotVaried: BenchmarkSweep.NotVaried,
            SampleSeconds: 4.0,
            TieBand: BenchmarkSweep.TieBandFraction);

    [Fact]
    public void NormalizeVoiceId_canonicalizes_bare_supertonic_and_strips_speaker_suffix()
    {
        Assert.Equal("supertonic:M1", MeasurementStateStore.NormalizeVoiceId("M1"));
        Assert.Equal("supertonic:M1", MeasurementStateStore.NormalizeVoiceId("supertonic:M1"));
        Assert.Equal("piper:en_GB-vctk-medium", MeasurementStateStore.NormalizeVoiceId("piper:en_GB-vctk-medium#12"));
        Assert.Equal("kokoro:af_heart", MeasurementStateStore.NormalizeVoiceId("  KOKORO:af_heart  "));
    }

    [Fact]
    public void Newly_downloaded_voice_is_marked_NeedsMeasurement_and_survives_reload()
    {
        var doc = MeasurementStateStore.MarkNeedsMeasurement(StatePath, "kokoro:af_heart", "new_download");
        Assert.True(doc.Voices.TryGetValue("kokoro:af_heart", out var rec));
        Assert.Equal(MeasurementStatus.NeedsMeasurement, rec!.Status);
        Assert.Equal("new_download", rec.LastReason);

        var reloaded = MeasurementStateStore.Load(StatePath);
        Assert.True(reloaded.Voices.TryGetValue("kokoro:af_heart", out var loadedRec));
        Assert.Equal(MeasurementStatus.NeedsMeasurement, loadedRec!.Status);

        string json = File.ReadAllText(StatePath);
        Assert.Contains("\"needs_measurement\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Sibling_voice_on_shared_model_engine_never_inherits_Measured_status()
    {
        var afMachine = Machine("kokoro:af_heart", engine: "kokoro", precision: "int8", modelSet: "kokoro-fp");
        var afProfile = ProfileFor(afMachine, threads: 4, wallMs: 95, rtf: 0.19);
        Assert.True(BenchmarkStore.TrySaveFor(BenchPath, afProfile, out var err), err);
        MeasurementStateStore.MarkMeasured(StatePath, "kokoro:af_heart", afProfile);

        var bfMachine = Machine("kokoro:bf_emma", engine: "kokoro", precision: "int8", modelSet: "kokoro-fp");

        // Reconcile with both voices installed: af_heart stays Measured, bf_emma MUST be NeedsMeasurement!
        var doc = MeasurementStateStore.Reconcile(
            StatePath,
            ["kokoro:af_heart", "kokoro:bf_emma"],
            BenchPath,
            id => id.Equals("kokoro:af_heart", StringComparison.OrdinalIgnoreCase) ? afMachine : bfMachine);

        Assert.Equal(MeasurementStatus.Measured, doc.Voices["kokoro:af_heart"].Status);
        Assert.Equal(MeasurementStatus.NeedsMeasurement, doc.Voices["kokoro:bf_emma"].Status);
        Assert.Null(doc.Voices["kokoro:bf_emma"].MeasuredUtc);
    }

    [Fact]
    public void Staleness_invalidates_Measured_when_any_machine_dimension_changes_and_ignores_TotalStep_for_non_diffusion()
    {
        var baseSt = Machine("supertonic:M1", engine: "supertonic", precision: "fp32", modelSet: "st-1", totalStep: 8, logicalProcessors: 16, machineId: "mach-a");
        var stProfile = ProfileFor(baseSt);
        Assert.True(BenchmarkStore.TrySaveFor(BenchPath, stProfile, out _));
        MeasurementStateStore.MarkMeasured(StatePath, "supertonic:M1", stProfile);

        // 1. MachineId changed
        var diffMachine = baseSt with { MachineId = "mach-b" };
        Assert.Equal(MeasurementStatus.NeedsMeasurement,
            MeasurementStateStore.Reconcile(StatePath, ["supertonic:M1"], null, _ => diffMachine).Voices["supertonic:M1"].Status);

        // Restore Measured
        MeasurementStateStore.MarkMeasured(StatePath, "supertonic:M1", stProfile);

        // 2. LogicalProcessors changed
        var diffCores = baseSt with { LogicalProcessors = 8 };
        Assert.Equal(MeasurementStatus.NeedsMeasurement,
            MeasurementStateStore.Reconcile(StatePath, ["supertonic:M1"], null, _ => diffCores).Voices["supertonic:M1"].Status);

        // Restore Measured
        MeasurementStateStore.MarkMeasured(StatePath, "supertonic:M1", stProfile);

        // 3. ModelFingerprint changed
        var diffModel = baseSt with { ModelSet = "st-2" };
        Assert.Equal(MeasurementStatus.NeedsMeasurement,
            MeasurementStateStore.Reconcile(StatePath, ["supertonic:M1"], null, _ => diffModel).Voices["supertonic:M1"].Status);

        // Restore Measured
        MeasurementStateStore.MarkMeasured(StatePath, "supertonic:M1", stProfile);

        // 4. TotalStep changed on diffusion engine (Supertonic) -> stale
        var diffSteps = baseSt with { TotalStep = 12 };
        Assert.Equal(MeasurementStatus.NeedsMeasurement,
            MeasurementStateStore.Reconcile(StatePath, ["supertonic:M1"], null, _ => diffSteps).Voices["supertonic:M1"].Status);

        // 5. Precision changed on Kokoro -> stale
        var baseKokoro = Machine("kokoro:af_heart", engine: "kokoro", precision: "int8", modelSet: "k-1", totalStep: 8);
        var kokoroProfile = ProfileFor(baseKokoro);
        MeasurementStateStore.MarkMeasured(StatePath, "kokoro:af_heart", kokoroProfile);

        var diffPrec = baseKokoro with { Precision = "fp32" };
        Assert.Equal(MeasurementStatus.NeedsMeasurement,
            MeasurementStateStore.Reconcile(StatePath, ["kokoro:af_heart"], null, _ => diffPrec).Voices["kokoro:af_heart"].Status);

        // 6. TotalStep changed on non-diffusion engine (Kokoro) -> stays Measured!
        MeasurementStateStore.MarkMeasured(StatePath, "kokoro:af_heart", kokoroProfile);
        var kokoroDiffSteps = baseKokoro with { TotalStep = 99 };
        Assert.Equal(MeasurementStatus.Measured,
            MeasurementStateStore.Reconcile(StatePath, ["kokoro:af_heart"], null, _ => kokoroDiffSteps).Voices["kokoro:af_heart"].Status);
    }

    [Fact]
    public void Legacy_benchmark_json_promotes_only_matching_canonical_voice_when_not_stale()
    {
        // Legacy pre-Phase-3 benchmark.json with bare "M1" and empty Engine.
        var legacyMachine = new BenchmarkMachine(
            MachineId: "mach-legacy",
            Cpu: "Legacy CPU",
            LogicalProcessors: 16,
            ModelSet: "st-fp",
            TotalStep: 8,
            Voice: "M1",
            Language: "en",
            PowerState: PowerStates.Ac,
            IdleCpuPercent: 1.0,
            Engine: "",
            Precision: "");
        var legacyProfile = ProfileFor(legacyMachine, threads: 2);
        Assert.True(BenchmarkStore.TrySave(BenchPath, legacyProfile, out _));

        var m1Now = Machine("supertonic:M1", engine: "supertonic", precision: "fp32", modelSet: "st-fp", totalStep: 8, logicalProcessors: 16, machineId: "mach-legacy");
        var m2Now = Machine("supertonic:M2", engine: "supertonic", precision: "fp32", modelSet: "st-fp", totalStep: 8, logicalProcessors: 16, machineId: "mach-legacy");

        // Fresh measurement-state.json: M1 promotes, M2 does NOT!
        var doc = MeasurementStateStore.Reconcile(
            StatePath,
            ["supertonic:M1", "supertonic:M2"],
            BenchPath,
            id => id.Equals("supertonic:M1", StringComparison.OrdinalIgnoreCase) ? m1Now : m2Now);

        Assert.Equal(MeasurementStatus.Measured, doc.Voices["supertonic:M1"].Status);
        Assert.Equal(2, doc.Voices["supertonic:M1"].Threads);
        Assert.Equal(MeasurementStatus.NeedsMeasurement, doc.Voices["supertonic:M2"].Status);

        // If legacy profile is stale (e.g., TotalStep mismatch), M1 must NOT promote.
        File.Delete(StatePath);
        var staleM1Now = m1Now with { TotalStep = 10 };
        var staleDoc = MeasurementStateStore.Reconcile(
            StatePath,
            ["supertonic:M1"],
            BenchPath,
            _ => staleM1Now);
        Assert.Equal(MeasurementStatus.NeedsMeasurement, staleDoc.Voices["supertonic:M1"].Status);
    }

    [Fact]
    public void Reconcile_prunes_uninstalled_voices_and_RemoveVoice_clears_entry()
    {
        var m1 = Machine("supertonic:M1");
        MeasurementStateStore.MarkMeasured(StatePath, "supertonic:M1", ProfileFor(m1));
        MeasurementStateStore.MarkNeedsMeasurement(StatePath, "kokoro:af_heart", "new_download");
        MeasurementStateStore.MarkNeedsMeasurement(StatePath, "piper:en_US-lessac-medium", "new_download");

        // Uninstalled voice (piper:en_US-lessac-medium) is NOT in installedVoices -> pruned!
        var reconciled = MeasurementStateStore.Reconcile(
            StatePath,
            ["supertonic:M1", "kokoro:af_heart"],
            null,
            id => Machine(id));

        Assert.Equal(2, reconciled.Voices.Count);
        Assert.False(reconciled.Voices.ContainsKey("piper:en_US-lessac-medium"));

        // Explicit RemoveVoice removes kokoro:af_heart.
        var afterRemove = MeasurementStateStore.RemoveVoice(StatePath, "kokoro:af_heart");
        Assert.Single(afterRemove.Voices);
        Assert.False(afterRemove.Voices.ContainsKey("kokoro:af_heart"));
    }

    [Fact]
    public void Batch_cancel_and_failed_states_persist_independently_across_reload()
    {
        var m1 = Machine("supertonic:M1");
        MeasurementStateStore.MarkNeedsMeasurement(StatePath, "supertonic:M1", "new_download");
        MeasurementStateStore.MarkNeedsMeasurement(StatePath, "supertonic:M2", "new_download");
        MeasurementStateStore.MarkNeedsMeasurement(StatePath, "supertonic:M3", "new_download");

        // Voice 1 completes -> Measured; Voice 2 cancelled -> Cancelled; Voice 3 untouched -> NeedsMeasurement.
        MeasurementStateStore.MarkMeasured(StatePath, "supertonic:M1", ProfileFor(m1));
        MeasurementStateStore.MarkInProgress(StatePath, "supertonic:M2", "supertonic", "fp32");
        MeasurementStateStore.MarkCancelled(StatePath, "supertonic:M2", "supertonic", "fp32");

        var reloaded = MeasurementStateStore.Load(StatePath);
        Assert.Equal(MeasurementStatus.Measured, reloaded.Voices["supertonic:M1"].Status);
        Assert.Equal(MeasurementStatus.Cancelled, reloaded.Voices["supertonic:M2"].Status);
        Assert.Equal(MeasurementStatus.NeedsMeasurement, reloaded.Voices["supertonic:M3"].Status);

        // Failed persists LastError and remains distinct from Measured.
        MeasurementStateStore.MarkFailed(StatePath, "supertonic:M3", "supertonic", "fp32", "ORT init failed");
        var afterFail = MeasurementStateStore.Load(StatePath);
        Assert.Equal(MeasurementStatus.Failed, afterFail.Voices["supertonic:M3"].Status);
        Assert.Equal("ORT init failed", afterFail.Voices["supertonic:M3"].LastError);
    }

    [Fact]
    public void InProgress_on_disk_resets_to_NeedsMeasurement_on_Load_and_Reconcile()
    {
        MeasurementStateStore.MarkInProgress(StatePath, "kokoro:af_heart", "kokoro", "int8");
        string rawJson = File.ReadAllText(StatePath);
        Assert.Contains("\"in_progress\"", rawJson, StringComparison.Ordinal);

        // Simulated crash recovery: Load without activeInProgressVoices resets in_progress -> needs_measurement.
        var loaded = MeasurementStateStore.Load(StatePath);
        Assert.Equal(MeasurementStatus.NeedsMeasurement, loaded.Voices["kokoro:af_heart"].Status);
        Assert.Contains("\"needs_measurement\"", File.ReadAllText(StatePath), StringComparison.Ordinal);

        // Reconcile preserves InProgress ONLY when listed in activeInProgressVoices.
        MeasurementStateStore.MarkInProgress(StatePath, "kokoro:af_heart", "kokoro", "int8");
        var activeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "kokoro:af_heart" };
        var live = MeasurementStateStore.Reconcile(
            StatePath, ["kokoro:af_heart"], null, _ => Machine("kokoro:af_heart", "kokoro", "int8"), activeSet);
        Assert.Equal(MeasurementStatus.InProgress, live.Voices["kokoro:af_heart"].Status);

        var recovered = MeasurementStateStore.Reconcile(
            StatePath, ["kokoro:af_heart"], null, _ => Machine("kokoro:af_heart", "kokoro", "int8"), null);
        Assert.Equal(MeasurementStatus.NeedsMeasurement, recovered.Voices["kokoro:af_heart"].Status);
    }

    [Fact]
    public void Missing_or_stale_benchmark_json_invalidates_Measured_when_benchmarkPath_is_supplied()
    {
        var m1 = Machine("supertonic:M1");
        var profile = ProfileFor(m1);
        MeasurementStateStore.MarkMeasured(StatePath, "supertonic:M1", profile);

        // benchmark.json missing -> Reconcile with BenchPath transitions Measured -> NeedsMeasurement.
        var missingBench = MeasurementStateStore.Reconcile(StatePath, ["supertonic:M1"], BenchPath, _ => m1);
        Assert.Equal(MeasurementStatus.NeedsMeasurement, missingBench.Voices["supertonic:M1"].Status);
    }

    [Fact]
    public async Task Concurrent_RMW_operations_serialize_without_losing_updates()
    {
        var tasks = new List<Task>();
        for (int i = 0; i < 20; i++)
        {
            int idx = i;
            string voice = $"kokoro:voice_{idx:D2}";
            tasks.Add(Task.Run(async () =>
            {
                await MeasurementStateStore.MarkNeedsMeasurementAsync(StatePath, voice, "concurrent_test");
                if (idx % 2 == 0)
                {
                    await MeasurementStateStore.MarkMeasuredAsync(
                        StatePath, voice, ProfileFor(Machine(voice, "kokoro", "int8")));
                }
            }));
        }

        await Task.WhenAll(tasks);

        var doc = MeasurementStateStore.Load(StatePath);
        Assert.Equal(20, doc.Voices.Count);
        for (int i = 0; i < 20; i++)
        {
            string voice = $"kokoro:voice_{i:D2}";
            Assert.True(doc.Voices.TryGetValue(voice, out var rec), $"Missing {voice}");
            Assert.Equal(i % 2 == 0 ? MeasurementStatus.Measured : MeasurementStatus.NeedsMeasurement, rec!.Status);
        }
    }

    [Fact]
    public void ProtocolJson_round_trips_StreamSteps_BenchmarkStepEvent_and_VoiceEntry_measurement_fields()
    {
        var req = new Request { Verb = RequestVerb.Benchmark, Voice = "kokoro:af_heart", StreamSteps = true };
        string reqJson = Protocol.Encode(req);
        Assert.Contains("streamSteps", reqJson, StringComparison.Ordinal);
        var reqBack = Protocol.TryDecode<Request>(reqJson);
        Assert.True(reqBack?.StreamSteps);

        var stepResp = new Response
        {
            Ok = true,
            BenchmarkStep = new BenchmarkStepEvent(
                "kokoro:af_heart", "kokoro", "measuring_row", 2, 7, "2", "cpu", MedianWallMs: 85.5, Rtf: 0.12),
        };
        var stepBack = Protocol.TryDecode<Response>(Protocol.Encode(stepResp));
        Assert.NotNull(stepBack?.BenchmarkStep);
        Assert.Equal("kokoro:af_heart", stepBack!.BenchmarkStep!.VoiceId);
        Assert.Equal("measuring_row", stepBack.BenchmarkStep.Stage);
        Assert.Equal(85.5, stepBack.BenchmarkStep.MedianWallMs);

        var voiceEntry = new VoiceEntry(
            "kokoro:af_heart", "kokoro", "Heart", true, true,
            MeasurementStatus: "measured",
            MeasurementSummary: "cpu, 4 threads, 86 ms, 0.12x RTF",
            MeasuredUtc: "2026-12-31T12:00:00Z");
        var voicesBack = Protocol.TryDecode<Response>(Protocol.Encode(new Response
        {
            Ok = true,
            Voices = new VoicesPayload([voiceEntry], [], "/tmp/models"),
        }));
        var entryBack = Assert.Single(voicesBack!.Voices!.Installed);
        Assert.Equal("measured", entryBack.MeasurementStatus);
        Assert.Equal("cpu, 4 threads, 86 ms, 0.12x RTF", entryBack.MeasurementSummary);
        Assert.Equal("2026-12-31T12:00:00Z", entryBack.MeasuredUtc);
    }

    [Fact]
    public void BenchmarkSweep_Run_emits_warming_up_and_measuring_row_when_onStepStarted_is_provided()
    {
        var events = new List<BenchmarkStepStart>();
        var machine = Machine("supertonic:M1");
        var synth = new StubSynth();

        var profile = BenchmarkSweep.Run(
            machine,
            (_, _) => synth,
            new SupertonicOptions("M1", "en", 8, 1.0f),
            candidates: [1, 2],
            onStepStarted: events.Add);

        Assert.Equal(2, profile.Table.Count);
        Assert.Equal(4, events.Count);
        Assert.Equal("warming_up", events[0].Stage);
        Assert.Equal("1", events[0].Label);
        Assert.Equal("measuring_row", events[1].Stage);
        Assert.Equal("1", events[1].Label);
        Assert.Equal("warming_up", events[2].Stage);
        Assert.Equal("2", events[2].Label);
        Assert.Equal("measuring_row", events[3].Stage);
        Assert.Equal("2", events[3].Label);
    }

    private sealed class StubSynth : ISynthesizer
    {
        public int SampleRate => 44100;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) =>
            new short[4410];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
