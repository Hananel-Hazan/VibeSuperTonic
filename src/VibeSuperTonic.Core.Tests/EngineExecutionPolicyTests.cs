using VibeSuperTonic.Core.Synthesis;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class EngineExecutionPolicyTests
{
    private static BenchmarkMachine SupertonicMachine(string power = PowerStates.Ac) => new(
        MachineId: "machine-1",
        Cpu: "Intel i7-12800H",
        LogicalProcessors: 20,
        ModelSet: "fp-abc",
        TotalStep: 8,
        Voice: "M1",
        Language: "en",
        PowerState: power,
        IdleCpuPercent: 2.0,
        Engine: EngineCapabilities.Supertonic.Key,
        Precision: EngineCapabilities.Supertonic.DefaultPrecision);

    private static BenchmarkProfile SupertonicCudaProfile() => new(
        Threads: 2,
        Provider: ExecutionProviders.Cuda,
        MeasuredUtc: "2026-09-01T12:00:00Z",
        Machine: SupertonicMachine(),
        Table:
        [
            new BenchmarkRow("2", 2, ExecutionProviders.Cpu, 840, 0.29, 2.0, 1.7),
            new BenchmarkRow("4", 4, ExecutionProviders.Cpu, 877, 0.31, 4.0, 3.5),
            new BenchmarkRow("cuda (2)", 2, ExecutionProviders.Cuda, 124, 0.04, 1.0, 0.1),
        ],
        NotVaried: ["inter-op=1"],
        SampleSeconds: 4.0);

    private static BenchmarkProfile SupertonicCpuBeatGpuProfile() => new(
        Threads: 4,
        Provider: ExecutionProviders.Cpu,
        MeasuredUtc: "2026-09-01T12:00:00Z",
        Machine: SupertonicMachine(),
        Table:
        [
            new BenchmarkRow("4", 4, ExecutionProviders.Cpu, 400, 0.15, 4.0, 1.6),
            new BenchmarkRow("cuda (2)", 2, ExecutionProviders.Cuda, 900, 0.35, 1.0, 0.9),
        ],
        NotVaried: ["inter-op=1"],
        SampleSeconds: 4.0);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 2)]
    [InlineData(6, 3)]
    [InlineData(8, 4)]
    [InlineData(12, 4)]
    [InlineData(16, 4)]
    [InlineData(20, 4)]
    [InlineData(32, 4)]
    [InlineData(64, 4)]
    public void RecommendedDefaultThreads_stays_at_empirical_knee_without_starving_small_cpus(
        int processors, int expected)
    {
        Assert.Equal(expected, CpuBudget.RecommendedDefaultThreads(processors));
    }

    [Fact]
    public void WorkerIntraOpThreads_honors_explicit_MaxCpuPercent_and_uses_recommended_for_default()
    {
        // Untouched default (20%) uses RecommendedDefaultThreads (4 on 12..64 cores, never 2 or 12).
        Assert.Equal(4, CpuBudget.WorkerIntraOpThreads(CpuBudget.DefaultMaxCpuPercent, 12));
        Assert.Equal(4, CpuBudget.WorkerIntraOpThreads(CpuBudget.DefaultMaxCpuPercent, 20));
        Assert.Equal(4, CpuBudget.WorkerIntraOpThreads(CpuBudget.DefaultMaxCpuPercent, 64));

        // Explicit user overrides flow straight through CpuBudget.IntraOpThreads.
        Assert.Equal(10, CpuBudget.WorkerIntraOpThreads(50, 20));
        Assert.Equal(2, CpuBudget.WorkerIntraOpThreads(10, 20));
        Assert.Equal(CpuBudget.Auto, CpuBudget.WorkerIntraOpThreads(100, 20));
    }

    [Theory]
    [InlineData(VoiceEngine.Supertonic, "fp32", ExecutionProviders.Cuda, true)]
    [InlineData(VoiceEngine.Kokoro, "fp32", ExecutionProviders.Cuda, true)]
    [InlineData(VoiceEngine.Kokoro, "fp32", ExecutionProviders.DirectMl, true)]
    [InlineData(VoiceEngine.Kokoro, "int8", ExecutionProviders.Cuda, false)]
    [InlineData(VoiceEngine.Kokoro, "int8", ExecutionProviders.DirectMl, false)]
    [InlineData(VoiceEngine.Piper, "fp32", ExecutionProviders.Cuda, true)]
    [InlineData(VoiceEngine.BlueTts, "int8", ExecutionProviders.Cuda, true)]
    [InlineData(VoiceEngine.BlueTts, "fp32", ExecutionProviders.DirectMl, true)]
    [InlineData(VoiceEngine.Phonon, "int8", ExecutionProviders.Cuda, false)]
    [InlineData(VoiceEngine.Phonon, "fp32", ExecutionProviders.Cuda, false)]
    [InlineData(VoiceEngine.Phonon, "int8", ExecutionProviders.DirectMl, false)]
    [InlineData(VoiceEngine.Kokoro, "fp32", ExecutionProviders.Cpu, false)]
    public void IsGpuEligible_matches_empirical_per_engine_policy(
        VoiceEngine engine, string precision, string gpuProvider, bool expected)
    {
        Assert.Equal(expected, EngineExecutionPolicy.IsGpuEligible(engine, precision, gpuProvider));
    }

    [Fact]
    public void Kokoro_fp32_uses_cuda_with_independent_threads_not_supertonic_cuda_two_threads()
    {
        var decision = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Kokoro),
            EngineCapabilities.PrecisionFp32,
            engineProfile: SupertonicCudaProfile(),
            engineMachineNow: KokoroMachine(PowerStates.Ac),
            maxCpuPercent: 20,
            processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null,
            powerState: PowerStates.Ac,
            gpuOnBattery: false,
            gpuProvider: ExecutionProviders.Cuda);

        Assert.Equal(ExecutionProviders.Cuda, decision.Provider);
        Assert.Equal(4, decision.Threads);
        Assert.False(decision.FromProfile);
        Assert.False(decision.SkippedForBattery);
    }

    [Fact]
    public void Non_supertonic_gpu_engines_use_gpu_pack_even_without_supertonic_benchmark()
    {
        foreach (var (eng, prec) in new[]
        {
            (VoiceEngine.Kokoro, "fp32"),
            (VoiceEngine.Piper, "fp32"),
            (VoiceEngine.BlueTts, "int8"),
        })
        {
            var decision = EngineExecutionPolicy.DecideForEngine(
                EngineCapabilities.For(eng), prec,
                engineProfile: null,
                engineMachineNow: null,
                maxCpuPercent: 20,
                processorCount: 20,
                preference: ProviderPreference.Auto,
                gpuUnavailable: null,
                powerState: PowerStates.Ac,
                gpuOnBattery: false,
                gpuProvider: ExecutionProviders.Cuda);

            Assert.Equal(ExecutionProviders.Cuda, decision.Provider);
            Assert.Equal(4, decision.Threads);
        }
    }

    [Fact]
    public void Phonon_and_kokoro_int8_stay_on_cpu_with_recommended_threads_even_when_gpu_requested()
    {
        var phonon = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Phonon), "int8",
            engineProfile: null, engineMachineNow: null,
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Gpu,
            gpuUnavailable: null, powerState: PowerStates.Ac, gpuOnBattery: true);

        Assert.Equal(ExecutionProviders.Cpu, phonon.Provider);
        Assert.Equal(4, phonon.Threads);
        Assert.Contains("Phonon runs on CPU", phonon.Reason);

        var kokoroInt8 = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Kokoro), "int8",
            engineProfile: null, engineMachineNow: null,
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Gpu,
            gpuUnavailable: null, powerState: PowerStates.Ac, gpuOnBattery: true);

        Assert.Equal(ExecutionProviders.Cpu, kokoroInt8.Provider);
        Assert.Equal(4, kokoroInt8.Threads);
        Assert.Contains("Kokoro INT8 runs on CPU", kokoroInt8.Reason);
    }

    [Fact]
    public void Battery_veto_moves_gpu_eligible_engines_to_cpu_unless_GpuOnBattery_enabled()
    {
        var onBattery = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Kokoro), "fp32",
            engineProfile: null, engineMachineNow: null,
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null, powerState: PowerStates.Battery, gpuOnBattery: false);

        Assert.Equal(ExecutionProviders.Cpu, onBattery.Provider);
        Assert.Equal(4, onBattery.Threads);
        Assert.True(onBattery.SkippedForBattery);
        Assert.Contains("on battery", onBattery.Reason);

        var allowed = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Kokoro), "fp32",
            engineProfile: null, engineMachineNow: null,
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null, powerState: PowerStates.Battery, gpuOnBattery: true);

        Assert.Equal(ExecutionProviders.Cuda, allowed.Provider);
        Assert.False(allowed.SkippedForBattery);
    }

    private static BenchmarkMachine KokoroMachine(string power = PowerStates.Ac) => new(
        MachineId: "machine-1",
        Cpu: "Intel i7-12800H",
        LogicalProcessors: 20,
        ModelSet: "fp-kokoro",
        TotalStep: 8,
        Voice: "af_alloy",
        Language: "en-us",
        PowerState: power,
        IdleCpuPercent: 2.0,
        Engine: EngineCapabilities.Kokoro.Key,
        Precision: EngineCapabilities.PrecisionFp32);

    private static BenchmarkProfile KokoroCpuBeatGpuProfile() => new(
        Threads: 4,
        Provider: ExecutionProviders.Cpu,
        MeasuredUtc: "2026-09-01T12:00:00Z",
        Machine: KokoroMachine(),
        Table:
        [
            new BenchmarkRow("4", 4, ExecutionProviders.Cpu, 400, 0.15, 4.0, 1.6),
            new BenchmarkRow("cuda (2)", 2, ExecutionProviders.Cuda, 900, 0.35, 1.0, 0.9),
        ],
        NotVaried: ["inter-op=1"],
        SampleSeconds: 4.0);

    [Fact]
    public void Auto_respects_benchmark_where_gpu_measured_slower_while_explicit_gpu_overrides()
    {
        var kokoroProfile = KokoroCpuBeatGpuProfile();
        var kokoroMachine = KokoroMachine();

        var auto = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.Kokoro,
            EngineCapabilities.PrecisionFp32,
            kokoroProfile,
            kokoroMachine,
            maxCpuPercent: 20,
            processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null,
            powerState: PowerStates.Ac,
            gpuOnBattery: false);

        Assert.Equal(ExecutionProviders.Cpu, auto.Provider);
        Assert.True(auto.FromProfile);
        Assert.Contains("slower", auto.Reason);

        var forced = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.Kokoro,
            EngineCapabilities.PrecisionFp32,
            kokoroProfile,
            kokoroMachine,
            maxCpuPercent: 20,
            processorCount: 20,
            preference: ProviderPreference.Gpu,
            gpuUnavailable: null,
            powerState: PowerStates.Ac,
            gpuOnBattery: false);

        Assert.Equal(ExecutionProviders.Cuda, forced.Provider);

        // Unrelated Supertonic CPU-beat-GPU profile must NOT hold Kokoro on CPU.
        var unrelatedSupertonic = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Kokoro),
            EngineCapabilities.PrecisionFp32,
            engineProfile: SupertonicCpuBeatGpuProfile(),
            engineMachineNow: kokoroMachine,
            maxCpuPercent: 20,
            processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null,
            powerState: PowerStates.Ac,
            gpuOnBattery: false);

        Assert.Equal(ExecutionProviders.Cuda, unrelatedSupertonic.Provider);
        Assert.False(unrelatedSupertonic.FromProfile);
        Assert.Equal(4, unrelatedSupertonic.Threads);
    }

    [Fact]
    public void Engine_gpu_fallback_reason_and_cpu_preference_keep_engine_on_cpu()
    {
        var fb = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Kokoro), "fp32",
            engineProfile: null, engineMachineNow: null,
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Gpu,
            gpuUnavailable: null, powerState: PowerStates.Ac, gpuOnBattery: false,
            engineGpuFallbackReason: "CUDA failure 2: out of memory");

        Assert.Equal(ExecutionProviders.Cpu, fb.Provider);
        Assert.Contains("GPU fallback", fb.Reason);
        Assert.Contains("out of memory", fb.Reason);

        var cpuPref = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Piper), "fp32",
            engineProfile: null, engineMachineNow: null,
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Cpu,
            gpuUnavailable: null, powerState: PowerStates.Ac, gpuOnBattery: false);

        Assert.Equal(ExecutionProviders.Cpu, cpuPref.Provider);
        Assert.Equal(4, cpuPref.Threads);
    }

    [Fact]
    public void Supertonic_delegates_unchanged_to_ExecutionDecision_and_uses_benchmark_two_threads()
    {
        var decision = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Supertonic), "fp32",
            SupertonicCudaProfile(), SupertonicMachine(PowerStates.Ac),
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null, powerState: PowerStates.Ac, gpuOnBattery: false);

        Assert.Equal(ExecutionProviders.Cuda, decision.Provider);
        Assert.Equal(2, decision.Threads);
        Assert.True(decision.FromProfile);
    }

    [Fact]
    public void Supertonic_honors_engineGpuFallbackReason_when_gpuUnavailable_is_null()
    {
        var decision = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Supertonic), "fp32",
            SupertonicCudaProfile(), SupertonicMachine(PowerStates.Ac),
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null, powerState: PowerStates.Ac, gpuOnBattery: false,
            gpuProvider: ExecutionProviders.Cuda,
            engineGpuFallbackReason: "CUDA failure 100: device reset");

        Assert.Equal(ExecutionProviders.Cpu, decision.Provider);
        Assert.Contains("device reset", decision.Reason);
    }

    [Fact]
    public void DescribeWindowsBenchmarkApplicability_never_claims_yes_for_non_supertonic_engines()
    {
        // Supertonic: unchanged semantics.
        Assert.Equal("yes", EngineExecutionPolicy.DescribeWindowsBenchmarkApplicability(
            VoiceEngine.Supertonic, "fp32", gpuEligible: true, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: false, staleReasons: []));

        string stHand = EngineExecutionPolicy.DescribeWindowsBenchmarkApplicability(
            VoiceEngine.Supertonic, "fp32", gpuEligible: true, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: true, staleReasons: []);
        Assert.Contains("not in force", stHand);
        Assert.Contains("set by hand", stHand);

        string stale = EngineExecutionPolicy.DescribeWindowsBenchmarkApplicability(
            VoiceEngine.Phonon, "int8", gpuEligible: false, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: false, staleReasons: ["CPU changed"]);
        Assert.StartsWith("NO —", stale);

        string unknown = EngineExecutionPolicy.DescribeWindowsBenchmarkApplicability(
            VoiceEngine.Supertonic, "fp32", gpuEligible: true, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: false, staleReasons: ["probe failed"],
            describeFailure: "probe failed");
        Assert.StartsWith("unknown —", unknown);

        // CPU-only non-Supertonic engines (Phonon, Kokoro INT8) MUST NOT say "yes".
        string phonon = EngineExecutionPolicy.DescribeWindowsBenchmarkApplicability(
            VoiceEngine.Phonon, "int8", gpuEligible: false, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: false, staleReasons: []);
        Assert.NotEqual("yes", phonon);
        Assert.StartsWith("no for the active voice", phonon);
        Assert.Contains("Phonon (int8)", phonon);
        Assert.Contains("CPU", phonon);

        string kokoroInt8 = EngineExecutionPolicy.DescribeWindowsBenchmarkApplicability(
            VoiceEngine.Kokoro, "int8", gpuEligible: false, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: false, staleReasons: []);
        Assert.NotEqual("yes", kokoroInt8);
        Assert.StartsWith("no for the active voice", kokoroInt8);
        Assert.Contains("Kokoro (int8)", kokoroInt8);

        // GPU-eligible non-Supertonic engines with DirectML on AC apply provider only, NOT threads.
        string kokoroFp32 = EngineExecutionPolicy.DescribeWindowsBenchmarkApplicability(
            VoiceEngine.Kokoro, "fp32", gpuEligible: true, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: false, staleReasons: []);
        Assert.NotEqual("yes", kokoroFp32);
        Assert.StartsWith("provider only —", kokoroFp32);
        Assert.Contains("Kokoro (fp32)", kokoroFp32);

        // GPU-eligible on battery: calls out battery skip honestly.
        string blueBattery = EngineExecutionPolicy.DescribeWindowsBenchmarkApplicability(
            VoiceEngine.BlueTts, "int8", gpuEligible: true, useDirectMl: true,
            skippedForBattery: true, threadsSetByHand: false, staleReasons: []);
        Assert.StartsWith("provider only on AC", blueBattery);
        Assert.Contains("battery", blueBattery);

        // GPU-eligible with DirectML switched off or threads set by hand: benchmark does not apply.
        string piperDmlOff = EngineExecutionPolicy.DescribeWindowsBenchmarkApplicability(
            VoiceEngine.Piper, "fp32", gpuEligible: true, useDirectMl: false,
            skippedForBattery: false, threadsSetByHand: false, staleReasons: []);
        Assert.StartsWith("no for the active voice", piperDmlOff);
        Assert.Contains("DirectML is switched off", piperDmlOff);

        string blueHand = EngineExecutionPolicy.DescribeWindowsBenchmarkApplicability(
            VoiceEngine.BlueTts, "int8", gpuEligible: true, useDirectMl: true,
            skippedForBattery: false, threadsSetByHand: true, staleReasons: []);
        Assert.StartsWith("no for the active voice", blueHand);
        Assert.Contains("set by hand", blueHand);
    }

    [Theory]
    [InlineData("he", "שלום")]
    [InlineData("he_IL", "שלום")]
    [InlineData("ar", "مرحبا")]
    [InlineData("ru-RU", "Привет")]
    [InlineData("cmn", "你好")]
    [InlineData("zh_CN", "你好")]
    [InlineData("ja", "こんにちは")]
    [InlineData("ko", "안녕")]
    [InlineData("hi", "नमस्ते")]
    [InlineData("en-us", "Hi.")]
    [InlineData(null, "Hi.")]
    public void WarmupWordForLanguage_returns_expected_native_script_word(string? lang, string expected)
    {
        Assert.Equal(expected, VoiceSampleText.WarmupWordForLanguage(lang));
    }

    [Fact]
    public void Per_engine_benchmark_applies_measured_threads_for_cpu_only_engines()
    {
        var phononMachine = new BenchmarkMachine(
            "machine-1", "Intel i7-12800H", 20, "fp-phonon", 8, "phonon:default", "en",
            PowerStates.Ac, 2.0, Engine: EngineCapabilities.Phonon.Key, Precision: "int8");
        var phononProfile = new BenchmarkProfile(
            Threads: 6,
            Provider: ExecutionProviders.Cpu,
            MeasuredUtc: "2026-12-30T10:00:00Z",
            Machine: phononMachine,
            Table:
            [
                new BenchmarkRow("2", 2, ExecutionProviders.Cpu, 900, 0.30, 2.0, 1.8),
                new BenchmarkRow("6", 6, ExecutionProviders.Cpu, 500, 0.17, 5.5, 2.7),
            ],
            NotVaried: ["inter-op=1"],
            SampleSeconds: 3.0);

        var decision = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.Phonon), "int8",
            engineProfile: phononProfile,
            engineMachineNow: phononMachine,
            maxCpuPercent: 20,
            processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null,
            powerState: PowerStates.Ac,
            gpuOnBattery: false,
            gpuProvider: ExecutionProviders.Cuda);

        Assert.Equal(ExecutionProviders.Cpu, decision.Provider);
        Assert.Equal(6, decision.Threads);
        Assert.True(decision.FromProfile);
        Assert.Contains("benchmark 2026-12-30", decision.Reason);
    }

    [Fact]
    public void Per_engine_benchmark_applies_gpu_winner_battery_veto_and_cpu_winner_for_bluetts()
    {
        var blueMachine = new BenchmarkMachine(
            "machine-1", "Intel i7-12800H", 20, "fp-blue", 10, "bluetts:adam", "en",
            PowerStates.Ac, 2.0, Engine: EngineCapabilities.BlueTts.Key, Precision: "int8");
        var blueGpuProfile = new BenchmarkProfile(
            Threads: 3,
            Provider: ExecutionProviders.Cuda,
            MeasuredUtc: "2026-12-30T10:00:00Z",
            Machine: blueMachine,
            Table:
            [
                new BenchmarkRow("3", 3, ExecutionProviders.Cpu, 780, 0.26, 3.0, 2.3),
                new BenchmarkRow("6", 6, ExecutionProviders.Cpu, 850, 0.28, 5.5, 4.7),
                new BenchmarkRow("cuda (3)", 3, ExecutionProviders.Cuda, 180, 0.06, 1.0, 0.2),
            ],
            NotVaried: ["inter-op=1"],
            SampleSeconds: 3.0);

        // On AC: CUDA wins with its measured 3 threads.
        var ac = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.BlueTts), "int8",
            engineProfile: blueGpuProfile, engineMachineNow: blueMachine,
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null, powerState: PowerStates.Ac, gpuOnBattery: false,
            gpuProvider: ExecutionProviders.Cuda);

        Assert.Equal(ExecutionProviders.Cuda, ac.Provider);
        Assert.Equal(3, ac.Threads);
        Assert.True(ac.FromProfile);

        // On battery: vetoes GPU and uses best measured CPU threads (3).
        var battery = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.BlueTts), "int8",
            engineProfile: blueGpuProfile, engineMachineNow: blueMachine with { PowerState = PowerStates.Battery },
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null, powerState: PowerStates.Battery, gpuOnBattery: false,
            gpuProvider: ExecutionProviders.Cuda);

        Assert.Equal(ExecutionProviders.Cpu, battery.Provider);
        Assert.Equal(3, battery.Threads);
        Assert.True(battery.SkippedForBattery);
        Assert.True(battery.FromProfile);
        Assert.Contains("on battery", battery.Reason);

        // Explicit CPU preference honors measured CPU threads (3).
        var cpuPref = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.BlueTts), "int8",
            engineProfile: blueGpuProfile, engineMachineNow: blueMachine,
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Cpu,
            gpuUnavailable: null, powerState: PowerStates.Ac, gpuOnBattery: false,
            gpuProvider: ExecutionProviders.Cuda);

        Assert.Equal(ExecutionProviders.Cpu, cpuPref.Provider);
        Assert.Equal(3, cpuPref.Threads);
        Assert.True(cpuPref.FromProfile);

        // When GPU measured slower for this engine, Auto stays on CPU with measured threads (6).
        var cpuBeatGpu = new BenchmarkProfile(
            Threads: 6,
            Provider: ExecutionProviders.Cpu,
            MeasuredUtc: "2026-12-30T10:00:00Z",
            Machine: blueMachine,
            Table:
            [
                new BenchmarkRow("6", 6, ExecutionProviders.Cpu, 350, 0.12, 5.5, 1.9),
                new BenchmarkRow("cuda (6)", 6, ExecutionProviders.Cuda, 700, 0.24, 1.0, 0.7),
            ],
            NotVaried: ["inter-op=1"],
            SampleSeconds: 3.0);

        var autoCpu = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.BlueTts), "int8",
            engineProfile: cpuBeatGpu, engineMachineNow: blueMachine,
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null, powerState: PowerStates.Ac, gpuOnBattery: false,
            gpuProvider: ExecutionProviders.Cuda);

        Assert.Equal(ExecutionProviders.Cpu, autoCpu.Provider);
        Assert.Equal(6, autoCpu.Threads);
        Assert.True(autoCpu.FromProfile);
    }

    [Fact]
    public void Stale_per_engine_benchmark_falls_back_to_recommended_policy_defaults()
    {
        var measuredMachine = new BenchmarkMachine(
            "machine-1", "Intel i7-12800H", 20, "fp-old", 10, "bluetts:adam", "en",
            PowerStates.Ac, 2.0, Engine: EngineCapabilities.BlueTts.Key, Precision: "int8");
        var currentMachine = measuredMachine with { ModelSet = "fp-new" };
        var staleProfile = new BenchmarkProfile(
            Threads: 6,
            Provider: ExecutionProviders.Cpu,
            MeasuredUtc: "2026-12-30T10:00:00Z",
            Machine: measuredMachine,
            Table: [new BenchmarkRow("6", 6, ExecutionProviders.Cpu, 400, 0.15, 5.0, 2.0)],
            NotVaried: ["inter-op=1"],
            SampleSeconds: 3.0);

        var decision = EngineExecutionPolicy.DecideForEngine(
            EngineCapabilities.For(VoiceEngine.BlueTts), "int8",
            engineProfile: staleProfile, engineMachineNow: currentMachine,
            maxCpuPercent: 20, processorCount: 20,
            preference: ProviderPreference.Auto,
            gpuUnavailable: null, powerState: PowerStates.Ac, gpuOnBattery: false,
            gpuProvider: ExecutionProviders.Cuda);

        Assert.Equal(ExecutionProviders.Cuda, decision.Provider);
        Assert.Equal(4, decision.Threads);
        Assert.False(decision.FromProfile);
    }
}
