using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Onnx.Shared;

/// <summary>
/// Single place that knows how each <see cref="ExecutionProviders"/> name is
/// appended to ONNX Runtime <see cref="SessionOptions"/> and probed on the host.
///
/// <para>Compiled into both Linux (<c>VibeSuperTonic.Onnx.Ort</c>, CUDA/OpenVINO/WebGPU)
/// and Windows (<c>VibeSuperTonic.Engine</c>, <c>#if ORT_DIRECTML</c>) so all engines
/// share one provider policy with zero silent fallbacks.</para>
/// </summary>
public static class OrtProviders
{
    /// <summary>
    /// True when <paramref name="provider"/> is a GPU execution provider supported
    /// by this build.
    /// </summary>
    public static bool IsGpu(string provider) =>
        ExecutionProviders.IsGpu(provider)
        || string.Equals(provider, ExecutionProviders.DirectMl, StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="provider"/> is accepted by <see cref="Append"/>
    /// on this target (<c>cpu</c> + <c>directml</c> under <c>ORT_DIRECTML</c>;
    /// <c>cpu</c> + Linux GPU packs otherwise).
    /// </summary>
    public static bool IsSupported(string provider) =>
#if ORT_DIRECTML
        provider is ExecutionProviders.Cpu or ExecutionProviders.DirectMl;
#else
        ExecutionProviders.IsKnown(provider);
#endif

    private static readonly object ProviderAppendGate = new();

    /// <summary>
    /// Ask <paramref name="options"/> to run on <paramref name="provider"/>.
    /// The CPU needs no call (it is ORT's default), so it appends nothing.
    /// GPU execution provider registration is synchronized so parallel multi-graph
    /// session loads never race lazy provider-pack initialization.
    /// </summary>
    public static void Append(SessionOptions options, string provider, int device = 0)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.Equals(provider, ExecutionProviders.Cpu, StringComparison.Ordinal))
            return;

        lock (ProviderAppendGate)
        {
            switch (provider)
            {
#if ORT_DIRECTML
                case ExecutionProviders.DirectMl:
                    options.AppendExecutionProvider_DML(device);
                    return;
#else
                case ExecutionProviders.Cuda:
                    options.AppendExecutionProvider_CUDA(device);
                    return;
                case ExecutionProviders.OpenVino:
                    options.AppendExecutionProvider("OpenVINO", OpenVinoOptions(device));
                    return;
                case ExecutionProviders.WebGpu:
                    options.AppendExecutionProvider("WebGPU", WebGpuOptions());
                    return;
#endif
                default:
                    throw new ArgumentException($"unknown execution provider '{provider}'", nameof(provider));
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="provider"/> can be initialised on this machine —
    /// null when it can, and one sentence on why not otherwise.
    /// </summary>
    public static string? Probe(string provider, int device = 0)
    {
        if (provider == ExecutionProviders.Cpu) return null;
        try
        {
            using var probe = new SessionOptions();
            Append(probe, provider, device);
            return null;
        }
        catch (Exception ex)
        {
            string reason = $"{ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}";
            if (provider == ExecutionProviders.OpenVino)
            {
                reason += reason.Contains("not supported in this build", StringComparison.Ordinal)
                    ? " (the OpenVINO pack is not in use; install-openvino.sh adds it)"
                    : " (OpenVINO found no usable Intel GPU: it needs the distribution's " +
                      "OpenCL / Level Zero compute runtime, e.g. intel-opencl-icd)";
            }
            else if (provider == ExecutionProviders.WebGpu)
            {
                reason += reason.Contains("adapter", StringComparison.OrdinalIgnoreCase)
                    ? " (WebGPU found no usable Vulkan GPU: it needs libvulkan.so.1 and a Vulkan " +
                      "driver for the GPU, e.g. mesa-vulkan-drivers)"
                    : " (the WebGPU pack is not in use; install-webgpu.sh adds it)";
            }
            return reason;
        }
    }

#if !ORT_DIRECTML
    private static Dictionary<string, string> WebGpuOptions() => new()
    {
        ["dawnBackendType"] = "Vulkan",
        ["powerPreference"] = "high-performance",
    };

    private static Dictionary<string, string> OpenVinoOptions(int device)
    {
        string deviceType = GpuPacks.OpenVinoDeviceType(
            device, Environment.GetEnvironmentVariable("VST_OPENVINO_DEVICE"), out string? ignored);
        if (ignored is not null) Console.Error.WriteLine($"openvino: {ignored}");
        return new Dictionary<string, string> { ["device_type"] = deviceType };
    }
#endif

    private static int _runtimeSet;

    /// <summary>
    /// Make this process load <c>libonnxruntime.so</c> (or <c>onnxruntime.dll</c>)
    /// from <paramref name="packDirectory"/> instead of beside the executable.
    /// Must run before the first ONNX Runtime call in the process.
    /// </summary>
    /// <returns>Null on success, or why the pack's runtime is not in use.</returns>
    public static string? UseRuntimeFrom(string packDirectory)
    {
        string libName = OperatingSystem.IsWindows() ? "onnxruntime.dll" : "libonnxruntime.so";
        string lib = Path.Combine(packDirectory, libName);
        if (!File.Exists(lib)) return $"{lib} does not exist";

        IntPtr handle;
        try
        {
            handle = NativeLibrary.Load(lib);
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }

        if (Interlocked.Exchange(ref _runtimeSet, 1) == 1)
        {
            NativeLibrary.Free(handle);
            return "an ONNX Runtime resolver is already installed";
        }

        try
        {
            NativeLibrary.SetDllImportResolver(typeof(SessionOptions).Assembly, (name, _, _) =>
                name == "onnxruntime" ? handle : IntPtr.Zero);
            return null;
        }
        catch (Exception ex)
        {
            NativeLibrary.Free(handle);
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }
}
