using VibeSuperTonic.Core.Models;

namespace VibeSuperTonic.Core.Synthesis.Phonon;

/// <summary>
/// Architectural constants and on-disk asset paths for Phonon 31M Streaming
/// English TTS (Apache 2.0, 24 kHz, <c>onnx-community/phonon-31m-en-ONNX</c>).
/// </summary>
public static class PhononConstants
{
    /// <summary>Native output audio sample rate in Hz.</summary>
    public const int SampleRate = 24000;

    /// <summary>Mimi latent frame rate in frames per second (80 ms per frame).</summary>
    public const double FrameRate = 12.5;

    /// <summary>PCM samples produced by Mimi per latent frame (24000 / 12.5 = 1920).</summary>
    public const int SamplesPerFrame = 1920;

    /// <summary>Audio latent dimensionality per frame.</summary>
    public const int LatentDim = 32;

    /// <summary>Voice prompt embedding dimensionality per frame.</summary>
    public const int VoicePromptDim = 512;

    /// <summary>Standard voice prompt length in frames (125 * 512 * 4 = 256,000 bytes).</summary>
    public const int DefaultVoicePromptFrames = 125;

    /// <summary>Expected byte size of one standard 125-frame Phonon voice .bin file.</summary>
    public const int StandardVoiceBinBytes = DefaultVoicePromptFrames * VoicePromptDim * sizeof(float);

    /// <summary>Unrolled latent frames generated per LM ONNX step (8 * 80 ms = 640 ms).</summary>
    public const int DefaultBlockFrames = 8;

    /// <summary>Number of transformer decoder layers in the Phonon 31M backbone.</summary>
    public const int NumLayers = 6;

    /// <summary>Number of KV attention heads per layer.</summary>
    public const int NumKvHeads = 8;

    /// <summary>Attention head dimensionality.</summary>
    public const int HeadDim = 64;

    /// <summary>
    /// Sliding causal lookbehind window in frames fed into stateless <c>mimi_decoder.onnx</c>
    /// when streaming 8-frame blocks. Empirically verified across diverse English sentences:
    /// 32 frames achieves &gt;98 dB SNR vs full batch decoding (&lt;= 1 LSB in 16-bit PCM, zero seam clicks).
    /// </summary>
    public const int DefaultMimiContextFrames = 32;

    /// <summary>Soft token cap per text sub-chunk matching upstream <c>PocketTTSProcessor.split_text</c>.</summary>
    public const int MaxTokensPerSubChunk = 50;

    /// <summary>Default EOS logit threshold (<c>eos_logits &gt; EosThreshold</c> triggers tail countdown).</summary>
    public const float DefaultEosThreshold = 4.0f;

    /// <summary>Default hard safety cap on generated audio frames (500 * 80 ms = 40 s).</summary>
    public const int DefaultMaxFrames = 500;

    /// <summary>Word-count cutoff for short-text EOS tail extension (from upstream preprocessor_config.json).</summary>
    public const int ShortTextMaxWords = 4;

    /// <summary>Extra frames retained after EOS for short text (&lt;= 4 words).</summary>
    public const int FramesAfterEosShortText = 3;

    /// <summary>Extra frames retained after EOS for regular text (&gt; 4 words).</summary>
    public const int FramesAfterEosDefault = 1;

    /// <summary>Audio prompt placeholder token string stripped from user text.</summary>
    public const string AudioPromptToken = "<|audio_prompt|>";

    /// <summary>Audio BOS placeholder token string stripped from user text.</summary>
    public const string AudioBosToken = "<|audio_bos|>";

    /// <summary>Audio latent placeholder token string stripped from user text.</summary>
    public const string AudioLatentToken = "<|audio_latent|>";
}

/// <summary>
/// Canonical on-disk filenames and directory layout under <c>models/phonon/</c>.
/// Single owner shared by <see cref="PhononCatalog"/>, <see cref="PhononVoiceInstaller"/>,
/// <c>PhononVoiceStore</c>, and <c>PhononSynthesizer</c>.
/// </summary>
public static class PhononAssets
{
    public const string FolderName = "phonon";
    public const string VoicesSubfolder = "voices";
    public const string Int8DependencyId = "phonon-int8";
    public const string Fp32DependencyId = "phonon-fp32";

    public const string Int8ModelFileName = "model_int8.onnx";
    public const string Int8ModelDataFileName = "model_int8.onnx_data";
    public const string Fp32ModelFileName = "model.onnx";
    public const string Fp32ModelDataFileName = "model.onnx_data";
    public const string MimiDecoderFileName = "mimi_decoder.onnx";
    public const string MimiDecoderDataFileName = "mimi_decoder.onnx_data";
    public const string TokenizerFileName = "tokenizer.json";

    public static string DirectoryFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName);

    public static string VoicesDirectoryFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, VoicesSubfolder);

    public static string? VoicePathFor(string modelsRoot, string voiceId)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot) || !StorePath.IsSafeVoiceId(voiceId))
            return null;
        return StorePath.Under(VoicesDirectoryFor(modelsRoot), voiceId.Trim() + ".bin");
    }

    public static string Int8ModelPathFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, Int8ModelFileName);

    public static string Int8ModelDataPathFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, Int8ModelDataFileName);

    public static string Fp32ModelPathFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, Fp32ModelFileName);

    public static string Fp32ModelDataPathFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, Fp32ModelDataFileName);

    public static string MimiDecoderPathFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, MimiDecoderFileName);

    public static string MimiDecoderDataPathFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, MimiDecoderDataFileName);

    public static string TokenizerPathFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, TokenizerFileName);

    /// <summary>
    /// True when the shared ONNX graphs, external data files (unless disabled), and
    /// <c>tokenizer.json</c> for <paramref name="precision"/> (<c>"int8"</c> or <c>"fp32"</c>)
    /// are all present on disk under <paramref name="modelsRoot"/>.
    /// </summary>
    public static bool HasPrecisionAssets(string modelsRoot, string precision, bool requireExternalData = true)
    {
        if (string.IsNullOrWhiteSpace(modelsRoot)) return false;

        bool isFp32 = string.Equals(precision?.Trim(), EngineCapabilities.PrecisionFp32, StringComparison.OrdinalIgnoreCase);
        string lmPath = isFp32 ? Fp32ModelPathFor(modelsRoot) : Int8ModelPathFor(modelsRoot);
        string lmData = isFp32 ? Fp32ModelDataPathFor(modelsRoot) : Int8ModelDataPathFor(modelsRoot);

        if (!File.Exists(lmPath) || !File.Exists(MimiDecoderPathFor(modelsRoot)) || !File.Exists(TokenizerPathFor(modelsRoot)))
            return false;

        if (!requireExternalData)
            return true;

        return File.Exists(lmData) && File.Exists(MimiDecoderDataPathFor(modelsRoot));
    }

    /// <summary>True when either INT8 or FP32 Phonon model assets are complete on disk.</summary>
    public static bool HasAnyModelAssets(string modelsRoot, bool requireExternalData = true) =>
        HasPrecisionAssets(modelsRoot, EngineCapabilities.PrecisionInt8, requireExternalData)
        || HasPrecisionAssets(modelsRoot, EngineCapabilities.PrecisionFp32, requireExternalData);
}
