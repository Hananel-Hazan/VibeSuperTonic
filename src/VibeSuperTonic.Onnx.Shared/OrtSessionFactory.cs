using System.Runtime.ExceptionServices;
using Microsoft.ML.OnnxRuntime;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Onnx.Shared;

/// <summary>
/// Parameters for creating an ONNX Runtime <see cref="InferenceSession"/> via
/// <see cref="OrtSessionFactory"/>.
/// </summary>
public sealed record OrtSessionConfig(
    string Provider = ExecutionProviders.Cpu,
    int DeviceId = 0,
    int IntraOpThreads = 0,
    int InterOpThreads = 1,
    bool EnableOptCache = true,
    string? OptCacheDir = null,
    string? CacheOwnerTag = null,
    long MaxOptCacheBytes = OptCacheManager.DefaultMaxBytes,
    bool EnableCpuMemArena = true,
    bool EnableMemoryPattern = true,
    GraphOptimizationLevel GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
    bool AllowGlobalThreadPool = true,
    bool IsBenchmarkSweep = false,
    bool? AllowIntraOpSpinning = null);

/// <summary>
/// Unified ONNX Runtime <see cref="InferenceSession"/> factory shared across all
/// engines (Supertonic, Piper, Phonikud, Kokoro, Phonon, BlueTTS) and both
/// platforms (Linux <c>Onnx.Ort</c> and Windows <c>Engine</c> under
/// <c>#if ORT_DIRECTML</c>).
///
/// <para>Centralizes thread configuration, global <see cref="OrtEnv"/> thread-pool
/// initialization, memory arena/pattern toggles for GPU vs CPU, provider attachment
/// via <see cref="OrtProviders"/>, bounded parallel multi-graph loading, and bounded
/// LRU graph caching via <see cref="OptCacheManager"/> (with automatic external-data
/// safety checks).</para>
/// </summary>
public static class OrtSessionFactory
{
    private static readonly object EnvInitGate = new();
    private static int _globalPoolActive;
    private static int _globalIntraOpThreads = -1;
    private static int _globalInterOpThreads = 1;

    /// <summary>True when <see cref="TryInitializeGlobalThreadPool"/> successfully created the global ORT thread pool.</summary>
    public static bool IsGlobalThreadPoolActive => Volatile.Read(ref _globalPoolActive) != 0;

    /// <summary>Configured intra-op thread count of the active global ORT thread pool, or -1 if inactive.</summary>
    public static int GlobalIntraOpThreads =>
        IsGlobalThreadPoolActive ? Volatile.Read(ref _globalIntraOpThreads) : -1;

    /// <summary>Configured inter-op thread count of the active global ORT thread pool, or 1 if inactive.</summary>
    public static int GlobalInterOpThreads =>
        IsGlobalThreadPoolActive ? Volatile.Read(ref _globalInterOpThreads) : 1;

    /// <summary>
    /// Configure the process-wide <see cref="OrtEnv"/> global thread pool before any
    /// <see cref="InferenceSession"/> or <see cref="OrtEnv.Instance"/> call runs.
    /// Silently returns <c>false</c> if <see cref="OrtEnv"/> was already initialized
    /// (for example in unit test processes).
    /// </summary>
    public static bool TryInitializeGlobalThreadPool(
        int intraOpThreads,
        int interOpThreads = 1,
        bool allowSpinning = true)
    {
        int intra = Math.Max(0, intraOpThreads);
        int inter = Math.Max(1, interOpThreads);

        lock (EnvInitGate)
        {
            if (Volatile.Read(ref _globalPoolActive) != 0)
                return true;

            if (OrtEnv.IsCreated)
                return false;

            try
            {
                using var threadingOptions = new OrtThreadingOptions();
                threadingOptions.GlobalIntraOpNumThreads = intra;
                threadingOptions.GlobalInterOpNumThreads = inter;
                threadingOptions.GlobalSpinControl = allowSpinning;

                var envOptions = new EnvironmentCreationOptions
                {
                    logId = "VibeSuperTonic",
                    logLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING,
                    threadOptions = threadingOptions,
                };
                _ = OrtEnv.CreateInstanceWithOptions(ref envOptions);

                Volatile.Write(ref _globalIntraOpThreads, intra);
                Volatile.Write(ref _globalInterOpThreads, inter);
                Volatile.Write(ref _globalPoolActive, 1);
                return true;
            }
            catch (OnnxRuntimeException)
            {
                return false;
            }
        }
    }

    internal static bool ShouldDisablePerSessionThreads(OrtSessionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        string provider = string.IsNullOrWhiteSpace(config.Provider)
            ? ExecutionProviders.Cpu
            : config.Provider;
        if (!string.Equals(provider, ExecutionProviders.Cpu, StringComparison.Ordinal))
            return false;
        if (config.IsBenchmarkSweep || !config.AllowGlobalThreadPool)
            return false;
        if (!IsGlobalThreadPoolActive)
            return false;

        int intra = Math.Max(0, config.IntraOpThreads);
        return intra == Volatile.Read(ref _globalIntraOpThreads);
    }

    internal static bool ShouldDisableIntraOpSpinning(OrtSessionConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        string provider = string.IsNullOrWhiteSpace(config.Provider)
            ? ExecutionProviders.Cpu
            : config.Provider;
        if (!string.Equals(provider, ExecutionProviders.Cpu, StringComparison.Ordinal))
            return false;
        if (config.AllowIntraOpSpinning.HasValue)
            return !config.AllowIntraOpSpinning.Value;

        return string.Equals(
            Environment.GetEnvironmentVariable("VST_ORT_ALLOW_SPINNING"),
            "0",
            StringComparison.Ordinal);
    }

    internal static int ParallelDegreeFor(int graphCount) =>
        graphCount <= 1 ? 1 : Math.Min(graphCount, Math.Max(2, Environment.ProcessorCount / 2));

    /// <summary>
    /// Create an <see cref="InferenceSession"/> for <paramref name="modelPath"/>
    /// according to <paramref name="config"/>.
    /// </summary>
    public static InferenceSession Create(string modelPath, OrtSessionConfig config) =>
        Create(modelPath, config, out _);

    /// <inheritdoc cref="Create(string, OrtSessionConfig)"/>
    public static InferenceSession Create(string modelPath, OrtSessionConfig config, out bool cacheHit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentNullException.ThrowIfNull(config);

        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"ONNX model file not found: {modelPath}", modelPath);

        string provider = string.IsNullOrWhiteSpace(config.Provider)
            ? ExecutionProviders.Cpu
            : config.Provider;
        bool isCpu = string.Equals(provider, ExecutionProviders.Cpu, StringComparison.Ordinal);
        bool isGpu = OrtProviders.IsGpu(provider);

        int intra = Math.Max(0, config.IntraOpThreads);
        int inter = Math.Max(0, config.InterOpThreads);
        bool disablePerSessionThreads = ShouldDisablePerSessionThreads(config);
        bool disableIntraOpSpinning = ShouldDisableIntraOpSpinning(config);

        SessionOptions NewOptions()
        {
#if ORT_DIRECTML
            // DirectML invariant: memory pattern planning MUST remain disabled on GPU sessions.
            bool enableMemoryPattern = !isGpu && config.EnableMemoryPattern;
#else
            bool enableMemoryPattern = !isGpu && config.EnableMemoryPattern;
#endif
            var opts = new SessionOptions
            {
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                EnableMemoryPattern = enableMemoryPattern,
                EnableCpuMemArena = config.EnableCpuMemArena,
                IntraOpNumThreads = intra,
                InterOpNumThreads = inter,
            };
            try
            {
                if (disablePerSessionThreads)
                    opts.DisablePerSessionThreads();
                if (disableIntraOpSpinning)
                    opts.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
                return opts;
            }
            catch
            {
                opts.Dispose();
                throw;
            }
        }

        if (isCpu
            && config.EnableOptCache
            && config.MaxOptCacheBytes > 0
            && !string.IsNullOrWhiteSpace(config.OptCacheDir))
        {
            string stem = Path.GetFileNameWithoutExtension(modelPath);
            return OptCacheManager.Load(
                modelPath,
                config.OptCacheDir,
                stem,
                NewOptions,
                out cacheHit,
                config.CacheOwnerTag,
                config.MaxOptCacheBytes,
                config.GraphOptimizationLevel);
        }

        cacheHit = false;
        using var options = NewOptions();
        options.GraphOptimizationLevel = config.GraphOptimizationLevel;
        if (!isCpu)
            OrtProviders.Append(options, provider, config.DeviceId);

        return new InferenceSession(modelPath, options);
    }

    internal static void CreateParallel(
        IReadOnlyList<string> modelPaths,
        IReadOnlyList<OrtSessionConfig> configs,
        InferenceSession?[] sessionsOut,
        bool[] cacheHitsOut,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelPaths);
        ArgumentNullException.ThrowIfNull(configs);
        ArgumentNullException.ThrowIfNull(sessionsOut);
        ArgumentNullException.ThrowIfNull(cacheHitsOut);

        int count = modelPaths.Count;
        if (configs.Count != count || sessionsOut.Length < count || cacheHitsOut.Length < count)
            throw new ArgumentException("Parallel session load arrays must match model count.");

        if (count == 0)
            return;

        cancellationToken.ThrowIfCancellationRequested();
        _ = OrtEnv.Instance();

        if (count == 1)
        {
            sessionsOut[0] = Create(modelPaths[0], configs[0], out cacheHitsOut[0]);
            return;
        }

        int maxDegree = ParallelDegreeFor(count);
        try
        {
            Parallel.For(
                0,
                count,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = maxDegree,
                    CancellationToken = cancellationToken,
                },
                i =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    sessionsOut[i] = Create(modelPaths[i], configs[i], out cacheHitsOut[i]);
                });
        }
        catch (AggregateException ag)
        {
            DisposeSessions(sessionsOut, count);
            var flat = ag.Flatten();
            if (flat.InnerExceptions.Count > 0)
                ExceptionDispatchInfo.Capture(flat.InnerExceptions[0]).Throw();
            throw;
        }
        catch
        {
            DisposeSessions(sessionsOut, count);
            throw;
        }
    }

    private static void DisposeSessions(InferenceSession?[] sessions, int count)
    {
        for (int i = 0; i < count; i++)
        {
            try { sessions[i]?.Dispose(); } catch { }
            sessions[i] = null;
        }
    }
}
