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
    bool EnableMemoryPattern = true);

/// <summary>
/// Unified ONNX Runtime <see cref="InferenceSession"/> factory shared across all
/// engines (Supertonic, Piper, Phonikud, Kokoro, Phonon, BlueTTS) and both
/// platforms (Linux <c>Onnx.Ort</c> and Windows <c>Engine</c> under
/// <c>#if ORT_DIRECTML</c>).
///
/// <para>Centralizes thread configuration, memory arena/pattern toggles for GPU
/// vs CPU, provider attachment via <see cref="OrtProviders"/>, and bounded LRU
/// graph caching via <see cref="OptCacheManager"/> (with automatic external-data
/// safety checks).</para>
/// </summary>
public static class OrtSessionFactory
{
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
        bool isGpu = OrtProviders.IsGpu(provider);

        int intra = Math.Max(0, config.IntraOpThreads);
        int inter = Math.Max(0, config.InterOpThreads);

        SessionOptions NewOptions() => new()
        {
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableMemoryPattern = !isGpu && config.EnableMemoryPattern,
            EnableCpuMemArena = !isGpu && config.EnableCpuMemArena,
            IntraOpNumThreads = intra,
            InterOpNumThreads = inter,
        };

        if (!isGpu
            && config.EnableOptCache
            && !string.IsNullOrWhiteSpace(config.OptCacheDir)
            && !OptCacheManager.HasExternalData(modelPath))
        {
            string stem = Path.GetFileNameWithoutExtension(modelPath);
            return OptCacheManager.Load(
                modelPath,
                config.OptCacheDir,
                stem,
                NewOptions,
                out cacheHit,
                config.CacheOwnerTag,
                config.MaxOptCacheBytes);
        }

        cacheHit = false;
        using var options = NewOptions();
        options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        if (isGpu)
            OrtProviders.Append(options, provider, config.DeviceId);
        else if (!string.Equals(provider, ExecutionProviders.Cpu, StringComparison.Ordinal))
            OrtProviders.Append(options, provider, config.DeviceId);

        return new InferenceSession(modelPath, options);
    }
}
