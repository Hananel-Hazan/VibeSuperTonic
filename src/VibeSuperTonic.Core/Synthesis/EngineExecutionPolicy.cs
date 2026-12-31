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
        var desc = EngineCapabilities.ForOrNull(engine);
        return desc is not null && desc.IsGpuEligible(precision, gpuProvider);
    }

    /// <summary>
    /// Descriptor-driven overload of <see cref="IsGpuEligible(VoiceEngine, string?, string)"/>.
    /// </summary>
    public static bool IsGpuEligible(EngineDescriptor descriptor, string? precision, string? provider)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return descriptor.IsGpuEligible(precision, provider);
    }

    /// <summary>
    /// Resolve the active <see cref="ExecutionDecision"/> (provider, intra-op threads,
    /// and truthful reason) uniformly for any <see cref="EngineDescriptor"/> without
    /// cross-engine profile leakage.
    /// </summary>
    public static ExecutionDecision DecideForEngine(
        EngineDescriptor descriptor,
        string? precision,
        BenchmarkProfile? engineProfile,
        BenchmarkMachine? engineMachineNow,
        int maxCpuPercent,
        int processorCount,
        string? preference,
        string? gpuUnavailable,
        string powerState,
        bool gpuOnBattery,
        string? gpuProvider = null,
        string? engineGpuFallbackReason = null,
        bool threadsSetByHand = false,
        int explicitThreads = 0)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        int safeProcs = Math.Max(1, processorCount);
        string resolvedGpuProvider = !string.IsNullOrWhiteSpace(gpuProvider) && ExecutionProviders.IsGpu(gpuProvider)
            ? gpuProvider
            : ExecutionProviders.Cuda;

        string pref = string.IsNullOrWhiteSpace(preference)
            ? ProviderPreference.Auto
            : preference.Trim().ToLowerInvariant();
        if (!ProviderPreference.IsKnown(pref))
            pref = ProviderPreference.Auto;

        string resolvedPrecision = descriptor.ResolvePrecision(precision);
        int threads = threadsSetByHand
            ? (explicitThreads > 0 ? explicitThreads : CpuBudget.Auto)
            : (descriptor.UsesCpuPercentBaseline
                ? CpuBudget.IntraOpThreads(maxCpuPercent, safeProcs)
                : CpuBudget.WorkerIntraOpThreads(maxCpuPercent, safeProcs));

        string threadNote = threadsSetByHand
            ? (explicitThreads > 0 ? $"{explicitThreads} manual threads" : "manual auto threads")
            : (!descriptor.UsesCpuPercentBaseline && maxCpuPercent == CpuBudget.DefaultMaxCpuPercent
                ? "default"
                : $"{maxCpuPercent}% of {safeProcs} logical processors");

        bool hasEngineProfile = !threadsSetByHand
            && engineProfile is not null
            && engineMachineNow is not null
            && engineProfile.StalenessAgainst(engineMachineNow).Count == 0;

        string measuredDate = "";
        int? profileCpuThreads = null;
        int? profileGpuThreads = null;
        if (hasEngineProfile && engineProfile is not null)
        {
            string rawDate = engineProfile.MeasuredUtc ?? "";
            measuredDate = rawDate.Length >= 10 ? rawDate[..10] : rawDate;
            profileCpuThreads = ExecutionDecision.ThreadsFor(engineProfile, ExecutionProviders.Cpu, safeProcs);
            profileGpuThreads = ExecutionDecision.ThreadsFor(engineProfile, resolvedGpuProvider, safeProcs);
        }

        // 1. Engine/precision-level GPU eligibility (e.g. Phonon, Kokoro INT8 stay on CPU).
        if (!descriptor.IsGpuEligible(resolvedPrecision, resolvedGpuProvider))
        {
            bool precisionSpecificCpuOnly = descriptor.SupportsPrecisionOverride
                && descriptor.SupportsGpuFp32
                && !descriptor.SupportsGpuInt8
                && string.Equals(resolvedPrecision, EngineCapabilities.PrecisionInt8, StringComparison.OrdinalIgnoreCase);
            string subject = precisionSpecificCpuOnly
                ? $"{descriptor.DisplayName} INT8"
                : descriptor.DisplayName;

            if (profileCpuThreads is { } measuredCpuThreads)
            {
                return new ExecutionDecision(
                    measuredCpuThreads,
                    ExecutionProviders.Cpu,
                    $"{subject} runs on CPU (benchmark {measuredDate})",
                    FromProfile: true);
            }

            return new ExecutionDecision(
                threads,
                ExecutionProviders.Cpu,
                $"{subject} runs on CPU ({threadNote})",
                FromProfile: false);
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

        // Determine whether this call actually intends to run on GPU (before GPU-specific vetoes).
        bool profilePickedGpu = hasEngineProfile
            && engineProfile is not null
            && string.Equals(engineProfile.Provider, resolvedGpuProvider, StringComparison.Ordinal);
        bool profilePickedOtherGpu = hasEngineProfile
            && engineProfile is not null
            && ExecutionProviders.IsGpu(engineProfile.Provider)
            && !string.Equals(engineProfile.Provider, resolvedGpuProvider, StringComparison.Ordinal);

        bool wantsGpu = pref == ProviderPreference.Gpu
            || (pref == ProviderPreference.Auto && (hasEngineProfile
                ? (profilePickedGpu || (profilePickedOtherGpu && !descriptor.AutoRequiresBenchmarkForGpu))
                : !descriptor.AutoRequiresBenchmarkForGpu));

        if (!wantsGpu)
        {
            if (hasEngineProfile && engineProfile is not null)
            {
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

                if (profilePickedOtherGpu)
                {
                    int cpuThreads = profileCpuThreads ?? threads;
                    string why = profileCpuThreads.HasValue
                        ? $"benchmark measured {ExecutionProviders.Display(engineProfile.Provider)} but this machine has the {ExecutionProviders.Display(resolvedGpuProvider)} pack — benchmark again, benchmark {measuredDate}"
                        : $"benchmark measured {ExecutionProviders.Display(engineProfile.Provider)} but this machine has the {ExecutionProviders.Display(resolvedGpuProvider)} pack — benchmark again, {threadNote}";
                    return new ExecutionDecision(cpuThreads, ExecutionProviders.Cpu, why, FromProfile: profileCpuThreads.HasValue);
                }
            }

            string fallback = engineProfile is null
                ? $"{threadNote}, never benchmarked"
                : $"{threadNote}, stored benchmark does not apply";
            return new ExecutionDecision(threads, ExecutionProviders.Cpu, fallback, FromProfile: false);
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
        if (string.Equals(powerState, PowerStates.Battery, StringComparison.Ordinal) && !gpuOnBattery)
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
            return new ExecutionDecision(gpuThreads, resolvedGpuProvider, why, FromProfile: profileGpuThreads.HasValue);
        }

        // 7. Auto + valid GPU benchmark for this engine.
        if (profilePickedGpu && engineProfile is not null)
        {
            int gpuThreads = profileGpuThreads ?? engineProfile.Threads;
            return new ExecutionDecision(gpuThreads, resolvedGpuProvider, $"benchmark {measuredDate}", FromProfile: true);
        }

        // 8. Auto + unbenchmarked GPU-eligible worker engine.
        return new ExecutionDecision(threads, resolvedGpuProvider, "GPU pack active", FromProfile: false);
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

        var descriptor = EngineCapabilities.ForOrNull(activeEngine);
        if (descriptor is null || descriptor.UsesCpuPercentBaseline)
        {
            return threadsSetByHand
                ? "yes, but it is not in force — ONNX threads is set by hand, which wins by design"
                : "yes";
        }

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
