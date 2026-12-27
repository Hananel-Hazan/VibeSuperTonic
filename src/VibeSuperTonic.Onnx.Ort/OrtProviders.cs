using Microsoft.ML.OnnxRuntime;

namespace VibeSuperTonic.Onnx.Ort;

/// <summary>
/// Backwards-compatible façade forwarding to <see cref="Shared.OrtProviders"/>.
/// Kept so existing callers importing <c>VibeSuperTonic.Onnx.Ort.OrtProviders</c>
/// continue compiling untouched while both Linux and Windows share one source file.
/// </summary>
public static class OrtProviders
{
    public static bool IsGpu(string provider) =>
        Shared.OrtProviders.IsGpu(provider);

    public static bool IsSupported(string provider) =>
        Shared.OrtProviders.IsSupported(provider);

    public static void Append(SessionOptions options, string provider, int device = 0) =>
        Shared.OrtProviders.Append(options, provider, device);

    public static string? Probe(string provider, int device = 0) =>
        Shared.OrtProviders.Probe(provider, device);

    public static string? UseRuntimeFrom(string packDirectory) =>
        Shared.OrtProviders.UseRuntimeFrom(packDirectory);
}
