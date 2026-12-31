namespace VibeSuperTonic.Core.Synthesis;

/// <summary>
/// Cross-platform execution policy (provider + intra-op thread count) per
/// <see cref="VoiceEngine"/> and precision.
///
/// <para><b>Why this exists alongside <see cref="ExecutionDecision"/>.</b>
/// <see cref="ExecutionDecision.Decide"/> governs Supertonic (which has a machine
/// benchmark sweep). Passing Supertonic's CUDA thread count (e.g. 2 threads) and
/// hardcoding all other engines to CPU caused two regressions at once: Kokoro FP32,
/// Piper, and BlueTTS lost 2–10x GPU acceleration on machines with a GPU provider
/// installed, while CPU-only engines (Phonon, Kokoro INT8, Phonikud, RenikudPlus)
/// inherited Supertonic's tiny 2-thread GPU helper count on 20-thread CPUs.</para>
///
/// <para><b>Empirically validated defaults (i7-12800H + RTX A2000 8 GB CUDA):</b></para>
/// <list type="bullet">
///   <item><b>Supertonic (FP32):</b> GPU eligible (~8–9.5x faster on CUDA); governed by <see cref="ExecutionDecision.Decide"/>.</item>
///   <item><b>Kokoro FP32:</b> GPU eligible (~8.8–9.9x faster on CUDA, 0.996 waveform correlation); CPU 4 threads when on CPU.</item>
///   <item><b>Kokoro INT8:</b> CPU-only (INT8 QDQ ops bounce to CPU on CUDA, wasting ~720 MB RAM + 376 MB VRAM for no gain).</item>
///   <item><b>Piper (VITS FP32):</b> GPU eligible (~2.1–2.9x faster end-to-end with Phonikud on CPU, 0.9999 correlation).</item>
///   <item><b>BlueTTS (FP32 &amp; INT8):</b> GPU eligible (~1.6x faster EN TTFA on INT8 CUDA, and full FP32 diffusion+vocoder acceleration).</item>
///   <item><b>Phonon (31M streaming):</b> CPU-only (fails at runtime on CUDA SM80 Cutlass FMHA; CPU 4 threads already delivers ~53 ms TTFA and RTF ~0.12).</item>
///   <item><b>Phonikud &amp; RenikudPlus (INT8 G2P):</b> always CPU (4 threads beats CUDA on both while saving ~450 MB RAM and 136 MB VRAM).</item>
/// </list>
/// </summary>
public static class EngineExecutionPolicy
{
    /// <summary>
    /// True when <paramref name="engine"/> at <paramref name="precision"/> empirically
    /// benefits from GPU execution on <paramref name="gpuProvider"/> without known
    /// operator failures or INT8 CPU-bounce regressions.
    /// </summary>
    public static bool IsGpuEligible(VoiceEngine engine, string? precision, string gpuProvider)
    {
        if (!ExecutionProviders.IsGpu(gpuProvider))
            return false;

        string resolvedPrecision = EngineCapabilities.For(engine).ResolvePrecision(precision);
        return engine switch
        {
            VoiceEngine.Supertonic or VoiceEngine.Unspecified => true,
            VoiceEngine.Piper => true,
            VoiceEngine.BlueTts => true,
            VoiceEngine.Kokoro => !string.Equals(
                resolvedPrecision, EngineCapabilities.PrecisionInt8, StringComparison.OrdinalIgnoreCase),
            VoiceEngine.Phonon => false,
            _ => false,
        };
    }

    /// <summary>
    /// Resolve the active <see cref="ExecutionDecision"/> (provider, intra-op threads,
    /// and truthful reason) for <paramref name="engine"/> at <paramref name="precision"/>.
    ///
    /// <para>For <see cref="VoiceEngine.Supertonic"/> this delegates straight to
    /// <see cref="ExecutionDecision.Decide"/> so every existing benchmark/staleness rule
    /// stays unchanged. For all other engines it chooses an independent thread count
    /// via <see cref="CpuBudget.NonSupertonicIntraOpThreads"/> and applies GPU eligibility,
    /// per-engine runtime fallback latches, provider preference, and the battery rule.</para>
    /// </summary>
    public static ExecutionDecision DecideForEngine(
        VoiceEngine engine,
        string? precision,
        BenchmarkProfile? storedSupertonicProfile,
        BenchmarkMachine? supertonicMachineNow,
        int maxCpuPercent,
        int processorCount,
        string preference = ProviderPreference.Auto,
        string? gpuUnavailable = null,
        string powerState = PowerStates.Unknown,
        bool gpuOnBattery = false,
        string gpuProvider = ExecutionProviders.Cuda,
        string? engineGpuFallbackReason = null,
        BenchmarkProfile? engineProfile = null,
        BenchmarkMachine? engineMachineNow = null)
    {
        if (!ExecutionProviders.IsGpu(gpuProvider))
            gpuProvider = ExecutionProviders.Cuda;

        string pref = string.IsNullOrWhiteSpace(preference)
            ? ProviderPreference.Auto
            : preference.Trim().ToLowerInvariant();
        if (!ProviderPreference.IsKnown(pref))
            pref = ProviderPreference.Auto;

        if (engine is VoiceEngine.Supertonic or VoiceEngine.Unspecified)
        {
            string? effectiveGpuUnavailable = gpuUnavailable
                ?? (string.IsNullOrWhiteSpace(engineGpuFallbackReason) ? null : engineGpuFallbackReason);
            if (supertonicMachineNow is not null)
            {
                return ExecutionDecision.Decide(
                    storedSupertonicProfile,
                    supertonicMachineNow,
                    maxCpuPercent,
                    processorCount,
                    pref,
                    effectiveGpuUnavailable,
                    powerState,
                    gpuOnBattery,
                    gpuProvider);
            }

            // Defensive fallback when a caller has no machine fingerprint.
            var fallbackMachine = new BenchmarkMachine(
                "", "", Math.Max(1, processorCount), "", 8, "M1", "en", powerState, 0,
                EngineCapabilities.Supertonic.Key, EngineCapabilities.Supertonic.DefaultPrecision);
            return ExecutionDecision.Decide(
                stored: null,
                fallbackMachine,
                maxCpuPercent,
                processorCount,
                pref,
                effectiveGpuUnavailable,
                powerState,
                gpuOnBattery,
                gpuProvider);
        }

        var descriptor = EngineCapabilities.For(engine);
        string resolvedPrecision = descriptor.ResolvePrecision(precision);
        int threads = CpuBudget.NonSupertonicIntraOpThreads(maxCpuPercent, processorCount);
        string threadNote = maxCpuPercent == CpuBudget.DefaultMaxCpuPercent
            ? "default"
            : $"{maxCpuPercent}% of {Math.Max(1, processorCount)} logical processors";

        bool hasEngineProfile = engineProfile is not null
            && engineMachineNow is not null
            && engineProfile.StalenessAgainst(engineMachineNow).Count == 0;
        string measuredDate = "";
        int? profileCpuThreads = null;
        int? profileGpuThreads = null;
        if (hasEngineProfile && engineProfile is not null)
        {
            string rawDate = engineProfile.MeasuredUtc ?? "";
            measuredDate = rawDate.Length >= 10 ? rawDate[..10] : rawDate;
            profileCpuThreads = ExecutionDecision.ThreadsFor(engineProfile, ExecutionProviders.Cpu, processorCount);
            profileGpuThreads = ExecutionDecision.ThreadsFor(engineProfile, gpuProvider, processorCount);
        }

        // 1. Engine/precision-level GPU eligibility (Phonon, Kokoro INT8 stay on CPU).
        if (!IsGpuEligible(engine, resolvedPrecision, gpuProvider))
        {
            if (profileCpuThreads is { } measuredCpuThreads)
            {
                string measuredNote = engine == VoiceEngine.Kokoro
                    ? $"Kokoro INT8 runs on CPU (benchmark {measuredDate})"
                    : $"{descriptor.DisplayName} runs on CPU (benchmark {measuredDate})";
                return new ExecutionDecision(measuredCpuThreads, ExecutionProviders.Cpu, measuredNote, FromProfile: true);
            }
            string cpuOnlyReason = engine == VoiceEngine.Kokoro
                ? $"Kokoro INT8 runs on CPU ({threadNote})"
                : $"{descriptor.DisplayName} runs on CPU ({threadNote})";
            return new ExecutionDecision(threads, ExecutionProviders.Cpu, cpuOnlyReason, FromProfile: false);
        }

        // 2. Per-engine runtime GPU failure latch.
        if (!string.IsNullOrWhiteSpace(engineGpuFallbackReason))
        {
            int cpuThreads = profileCpuThreads ?? threads;
            string why = profileCpuThreads.HasValue
                ? $"GPU fallback — {engineGpuFallbackReason}, benchmark {measuredDate}"
                : $"GPU fallback — {engineGpuFallbackReason}";
            return new ExecutionDecision(cpuThreads, ExecutionProviders.Cpu, why, FromProfile: profileCpuThreads.HasValue);
        }

        // 3. Explicit CPU preference overrides everything.
        if (pref == ProviderPreference.Cpu)
        {
            int cpuThreads = profileCpuThreads ?? threads;
            string why = profileCpuThreads.HasValue
                ? $"cpu requested, benchmark {measuredDate}"
                : $"cpu requested ({threadNote})";
            return new ExecutionDecision(cpuThreads, ExecutionProviders.Cpu, why, FromProfile: profileCpuThreads.HasValue);
        }

        // 4. Machine-level GPU unavailability.
        if (gpuUnavailable is not null)
        {
            int cpuThreads = profileCpuThreads ?? threads;
            string why = pref == ProviderPreference.Gpu
                ? $"GPU requested but unavailable — {gpuUnavailable}"
                : $"no GPU available — {gpuUnavailable}";
            if (profileCpuThreads.HasValue)
                why += $", benchmark {measuredDate}";
            return new ExecutionDecision(cpuThreads, ExecutionProviders.Cpu, why, FromProfile: profileCpuThreads.HasValue);
        }

        // 5. Battery veto (unless GpuOnBattery is enabled).
        if (powerState == PowerStates.Battery && !gpuOnBattery)
        {
            int cpuThreads = profileCpuThreads ?? threads;
            string why = profileCpuThreads.HasValue
                ? $"on battery, benchmark {measuredDate}"
                : $"on battery ({threadNote})";
            return new ExecutionDecision(cpuThreads, ExecutionProviders.Cpu, why, FromProfile: profileCpuThreads.HasValue)
            {
                SkippedForBattery = true,
            };
        }

        // 6. Explicit GPU preference.
        if (pref == ProviderPreference.Gpu)
        {
            int gpuThreads = profileGpuThreads ?? threads;
            string why = profileGpuThreads.HasValue
                ? $"gpu requested, benchmark {measuredDate}"
                : "gpu requested";
            return new ExecutionDecision(gpuThreads, gpuProvider, why, FromProfile: profileGpuThreads.HasValue);
        }

        // 7. Under `auto`, a valid per-engine benchmark governs BOTH provider and threads.
        if (hasEngineProfile && engineProfile is not null)
        {
            if (string.Equals(engineProfile.Provider, gpuProvider, StringComparison.Ordinal))
            {
                int gpuThreads = profileGpuThreads ?? engineProfile.Threads;
                return new ExecutionDecision(gpuThreads, gpuProvider, $"benchmark {measuredDate}", FromProfile: true);
            }

            if (string.Equals(engineProfile.Provider, ExecutionProviders.Cpu, StringComparison.Ordinal))
            {
                int cpuThreads = profileCpuThreads ?? engineProfile.Threads;
                bool gpuTriedAndLost = engineProfile.Table is { Count: > 0 }
                    && engineProfile.Table.Any(r => !r.Failed && ExecutionProviders.IsGpu(r.Provider));
                string why = gpuTriedAndLost
                    ? $"benchmark {measuredDate}, GPU measured slower"
                    : $"benchmark {measuredDate}";
                return new ExecutionDecision(cpuThreads, ExecutionProviders.Cpu, why, FromProfile: true);
            }
            // If engineProfile measured a different GPU provider (e.g. OpenVINO vs CUDA),
            // fall through to the installed GPU pack honestly without claiming FromProfile.
        }

        // 8. Under `auto` with no per-engine benchmark yet, if a valid Supertonic machine
        //    benchmark specifically measured this GPU provider and found it slower than CPU,
        //    respect that measurement.
        bool profileValid = storedSupertonicProfile is not null
            && supertonicMachineNow is not null
            && storedSupertonicProfile.StalenessAgainst(supertonicMachineNow).Count == 0;

        if (profileValid && storedSupertonicProfile is not null)
        {
            bool gpuMeasuredAndLost =
                string.Equals(storedSupertonicProfile.Provider, ExecutionProviders.Cpu, StringComparison.Ordinal)
                && storedSupertonicProfile.Table is { Count: > 0 }
                && storedSupertonicProfile.Table.Any(r =>
                    !r.Failed && string.Equals(r.Provider, gpuProvider, StringComparison.Ordinal));
            if (gpuMeasuredAndLost)
            {
                return new ExecutionDecision(
                    threads,
                    ExecutionProviders.Cpu,
                    $"benchmark measured {ExecutionProviders.Display(gpuProvider)} slower ({threadNote})",
                    FromProfile: false);
            }
        }

        // 9. GPU enabled!
        string gpuReason = profileValid && storedSupertonicProfile is not null
            && string.Equals(storedSupertonicProfile.Provider, gpuProvider, StringComparison.Ordinal)
            ? "GPU active (benchmark verified)"
            : "GPU pack active";

        return new ExecutionDecision(threads, gpuProvider, gpuReason, FromProfile: false);
    }

    /// <summary>
    /// Honest human-readable description for Windows <c>InferenceReport</c>'s
    /// <c>Benchmark -> Applies here?</c> row so non-Supertonic engines using their own
    /// execution policy (e.g. Phonon or Kokoro INT8 on CPU, or GPU-eligible engines using
    /// their own thread defaults) never misleadingly report plain <c>"yes"</c>.
    /// </summary>
    public static string DescribeWindowsBenchmarkApplicability(
        VoiceEngine activeEngine,
        string? precision,
        bool gpuEligible,
        bool useDirectMl,
        bool skippedForBattery,
        bool threadsSetByHand,
        IReadOnlyList<string> staleReasons,
        string? describeFailure = null)
    {
        if (staleReasons is { Count: > 0 })
        {
            return describeFailure is null
                ? $"NO — {string.Join("; ", staleReasons)}"
                : $"unknown — {staleReasons[0]}";
        }

        if (activeEngine is VoiceEngine.Supertonic or VoiceEngine.Unspecified)
        {
            return threadsSetByHand
                ? "yes, but it is not in force — ONNX threads is set by hand, which wins by design"
                : "yes";
        }

        var descriptor = EngineCapabilities.For(activeEngine);
        string resolvedPrecision = descriptor.ResolvePrecision(precision);
        string engineLabel = $"{descriptor.DisplayName} ({resolvedPrecision})";

        if (!gpuEligible)
            return $"no for the active voice — {engineLabel} runs on CPU with its own thread policy (benchmark applies to Supertonic voices)";

        if (!useDirectMl)
            return $"no for the active voice — DirectML is switched off and {engineLabel} uses its own thread policy (benchmark applies to Supertonic voices)";

        if (threadsSetByHand)
            return $"no for the active voice — ONNX threads is set by hand and {engineLabel} uses its own thread policy (benchmark applies to Supertonic when ONNX threads is 0)";

        if (skippedForBattery)
            return $"provider only on AC (DirectML skipped on battery) — {engineLabel} uses its own thread policy (full benchmark applies to Supertonic voices)";

        return $"provider only — {engineLabel} uses its own thread policy (full benchmark applies to Supertonic voices)";
    }
}
