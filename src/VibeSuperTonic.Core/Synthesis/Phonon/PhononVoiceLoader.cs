using System.Buffers.Binary;

namespace VibeSuperTonic.Core.Synthesis.Phonon;

/// <summary>
/// Decoded Phonon voice prompt embedding tensor in ONNX input layout
/// <c>[1, Frames, 512]</c> (<see cref="PhononConstants.VoicePromptDim"/>).
/// </summary>
/// <param name="Data">Contiguous <c>Frames * 512</c> float32 values in <c>[frame, dim]</c> row-major order.</param>
/// <param name="Frames">Number of voice prompt frames (125 for standard Phonon catalog voices).</param>
/// <param name="Dim">Embedding dimension per frame (512).</param>
public sealed record PhononVoicePrompt(float[] Data, int Frames, int Dim);

/// <summary>
/// Pure-C# loader for Phonon <c>.bin</c> voice prompt embeddings.
///
/// <para>Upstream <c>onnx-community/phonon-31m-en-ONNX</c> stores each voice file as raw
/// little-endian float32 data in <c>[VoicePromptDim, Frames]</c> (<c>[512, 125]</c>) order.
/// <c>model_int8.onnx</c> and <c>model.onnx</c> expect <c>audio_prompt_latents</c> in
/// <c>[1, Frames, VoicePromptDim]</c> (<c>[1, 125, 512]</c>) order, so this loader
/// validates byte count and finiteness and performs the exact <c>[512, F] -&gt; [F, 512]</c>
/// transpose.</para>
/// </summary>
public static class PhononVoiceLoader
{
    /// <summary>Maximum allowed voice file size (16 MiB — 64x a standard 256 KB voice prompt).</summary>
    public const int MaxVoiceFileBytes = 16 * 1024 * 1024;

    /// <summary>Load and transpose a Phonon <c>.bin</c> voice file from disk.</summary>
    public static PhononVoicePrompt LoadFromFile(string path, int dim = PhononConstants.VoicePromptDim)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Phonon voice prompt file not found: '{path}'.", path);

        var fi = new FileInfo(path);
        if (fi.Length <= 0 || fi.Length > MaxVoiceFileBytes)
            throw new InvalidDataException(
                $"Phonon voice file '{Path.GetFileName(path)}' has invalid size {fi.Length} bytes (expected 2048..{MaxVoiceFileBytes}).");

        byte[] raw = File.ReadAllBytes(path);
        return ParseFromBytes(raw, dim);
    }

    /// <summary>
    /// Parse raw little-endian float32 <c>[dim, frames]</c> bytes and transpose to
    /// contiguous <c>[frames, dim]</c> row-major layout.
    /// </summary>
    public static PhononVoicePrompt ParseFromBytes(
        ReadOnlySpan<byte> bytes,
        int dim = PhononConstants.VoicePromptDim,
        bool transposeFromChannelFirst = true)
    {
        if (dim <= 0)
            throw new ArgumentOutOfRangeException(nameof(dim), dim, "Voice embedding dimension must be > 0.");

        int bytesPerFrame = checked(dim * sizeof(float));
        if (bytes.IsEmpty || bytes.Length > MaxVoiceFileBytes || bytes.Length % bytesPerFrame != 0)
            throw new InvalidDataException(
                $"Phonon voice prompt byte length {bytes.Length} must be a non-empty multiple of {bytesPerFrame} bytes.");

        int frames = bytes.Length / bytesPerFrame;
        int totalFloats = checked(frames * dim);
        var output = new float[totalFloats];

        if (transposeFromChannelFirst)
        {
            // Upstream layout: src[d * frames + f] -> dst[f * dim + d]
            for (int d = 0; d < dim; d++)
            {
                int srcRowBase = d * frames;
                for (int f = 0; f < frames; f++)
                {
                    float val = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice((srcRowBase + f) * 4, 4));
                    if (!float.IsFinite(val))
                        throw new InvalidDataException($"Phonon voice prompt contains non-finite float at ({d}, {f}).");
                    output[f * dim + d] = val;
                }
            }
        }
        else
        {
            for (int i = 0; i < totalFloats; i++)
            {
                float val = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(i * 4, 4));
                if (!float.IsFinite(val))
                    throw new InvalidDataException($"Phonon voice prompt contains non-finite float at index {i}.");
                output[i] = val;
            }
        }

        return new PhononVoicePrompt(output, frames, dim);
    }
}
