using VibeSuperTonic.Core.Models;

namespace VibeSuperTonic.Core.Synthesis.BlueTts;

/// <summary>
/// Canonical on-disk paths, model parameters, and language helpers for BlueTTS V3
/// (<c>notmax123/BlueV3-onnx</c>) and its optional on-demand Hebrew frontend
/// (<c>notmax123/RenikudPlus</c>).
/// </summary>
public static class BlueTtsAssets
{
    public const string FolderName = "bluetts";
    public const string VoicesFolderName = "voices";
    public const string Polyg2pDataFolderName = "polyg2p_data";
    public const string RenikudFolderName = "renikud";

    public const string DurationPredictorFileName = "duration_predictor_style.onnx";
    public const string TextEncoderFileName = "text_encoder.onnx";
    public const string VectorEstimatorInt8FileName = "vector_estimator.int8.onnx";
    public const string VectorEstimatorFp32FileName = "vector_estimator.onnx";
    public const string VocoderFileName = "vocoder.onnx";
    public const string TtsConfigFileName = "tts.json";
    public const string VocabFileName = "vocab.json";
    public const string ReferenceEncoderFileName = "reference_encoder.onnx";
    public const string RenikudInt8FileName = "model_int8.onnx";

    public const string PrecisionInt8 = "int8";
    public const string PrecisionFp32 = "fp32";

    public const string ExpectedModelTag = "bluev3-702000";

    public const int SampleRate = 44100;
    public const int BaseChunkSize = 512;
    public const int ChunkCompressFactor = 6;
    public const int LatentDim = 24;
    public const int FrameLen = BaseChunkSize * ChunkCompressFactor; // 3072
    public const int LatentChannels = LatentDim * ChunkCompressFactor; // 144
    public const int DefaultSteps = 8;
    public const float DefaultCfgScale = 4.0f;
    public const float DefaultJoinSilenceSec = 0.1f;
    public const float DefaultPeakLimit = 0.95f;
    public const int DefaultMaxChunkTokens = 300;

    /// <summary>
    /// Empirical stability ceiling for BlueTTS V3 (<c>bluev3-702000</c>) flow-matching
    /// chunks. Upstream <c>tts.json</c> specifies 300 tokens, but single chunks above
    /// ~175–220 IPA tokens (especially at 12 diffusion steps) or ~160 latent frames
    /// intermittently emit a loud 15–30 ms high-frequency scratch/click impulse right
    /// before the model's zero-padded end-of-utterance tail. Capping at 160 tokens
    /// keeps chunks out of that instability zone; paired with
    /// <c>BlueTtsSynthesizer.DeclickSilPadTail</c>, tail clicks drop to 0%.
    /// </summary>
    public const int SafeMaxChunkTokens = 160;

    /// <summary>Minimum token ceiling when scaling down for slow <c>EngineSpeed</c>.</summary>
    public const int MinScaledChunkTokens = 64;

    /// <summary>
    /// Compute the effective per-chunk IPA token cap for BlueTTS V3, capping
    /// <paramref name="configuredMaxTokens"/> at <see cref="SafeMaxChunkTokens"/> and
    /// scaling down proportionally when <paramref name="effectiveSpeed"/> is below 1.0x
    /// so latent frame duration stays safely below the ~170-frame stability cliff.
    /// </summary>
    public static int EffectiveMaxChunkTokens(int configuredMaxTokens, float effectiveSpeed = 1.0f)
    {
        int baseCap = configuredMaxTokens > 0
            ? Math.Min(configuredMaxTokens, SafeMaxChunkTokens)
            : SafeMaxChunkTokens;
        if (!float.IsFinite(effectiveSpeed) || effectiveSpeed >= 1.0f)
            return baseCap;
        float clamped = Math.Clamp(effectiveSpeed, 0.25f, 1.0f);
        return Math.Clamp((int)MathF.Floor(baseCap * clamped), MinScaledChunkTokens, baseCap);
    }

    /// <summary>Estimated resident RAM for BlueTTS V3 INT8 (4 graphs, EN/non-HE only).</summary>
    public const int DefaultEstimatedRamMbInt8 = 475;

    /// <summary>Estimated resident RAM for BlueTTS V3 FP32 (4 graphs, EN/non-HE only).</summary>
    public const int DefaultEstimatedRamMbFp32 = 720;

    /// <summary>Estimated resident RAM for the lazy-loaded RenikudPlus INT8 Hebrew frontend.</summary>
    public const int RenikudEstimatedRamMb = 350;

    /// <summary>Core shared ONNX + config filenames required by every BlueTTS V3 precision.</summary>
    public static readonly string[] SharedCoreFiles =
    [
        DurationPredictorFileName,
        TextEncoderFileName,
        VocoderFileName,
        TtsConfigFileName,
        VocabFileName,
    ];

    /// <summary>
    /// Permissive Apache-2.0 / BSD-2-Clause / MIT data files from upstream
    /// <c>frontend/polyg2p_data_nolex/</c>. Deliberately excludes CC-BY-SA
    /// <c>de.lex</c> and <c>it.lex</c>.
    /// </summary>
    public static readonly string[] Polyg2pNolexFiles =
    [
        "en.lex",
        "en.g2p",
        "en-large.g2p",
        "ru_accents.lex",
        "ru_homographs.lex",
        "ru_suffix.lex",
        "ru_yo.lex",
        "ru_yo_homographs.lex",
    ];

    /// <summary>Built-in BlueTTS V3 language tags handled by BlueTtsSynthesizer.</summary>
    public static readonly string[] SupportedLanguages = ["he", "en", "es", "it", "de", "ru"];

    public static string DirectoryFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName);

    public static string VoicesDirectoryFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, VoicesFolderName);

    public static string Polyg2pDataDirectoryFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, Polyg2pDataFolderName);

    public static string RenikudDirectoryFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, RenikudFolderName);

    public static string RenikudModelPathFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, RenikudFolderName, RenikudInt8FileName);

    public static string ReferenceEncoderPathFor(string modelsRoot) =>
        Path.Combine(modelsRoot, FolderName, ReferenceEncoderFileName);

    public static string VoicePathFor(string modelsRoot, string voiceId)
    {
        string bare = VoiceId.Parse(voiceId).Bare;
        if (!StorePath.IsSafeVoiceId(bare))
            throw new ArgumentException($"'{voiceId}' is not a safe BlueTTS voice id.", nameof(voiceId));
        return StorePath.Under(VoicesDirectoryFor(modelsRoot), bare + ".json")
            ?? throw new ArgumentException($"'{voiceId}' resolves outside the BlueTTS voices directory.", nameof(voiceId));
    }

    public static string VectorEstimatorFileFor(string precision) =>
        string.Equals(precision, PrecisionFp32, StringComparison.OrdinalIgnoreCase)
            ? VectorEstimatorFp32FileName
            : VectorEstimatorInt8FileName;

    public static string NormalizePrecision(string? precision)
    {
        if (string.IsNullOrWhiteSpace(precision) ||
            string.Equals(precision, "auto", StringComparison.OrdinalIgnoreCase))
            return PrecisionInt8; // INT8 default: 12-16x RT on CPU, 475 MB RAM
        if (string.Equals(precision, PrecisionFp32, StringComparison.OrdinalIgnoreCase))
            return PrecisionFp32;
        return PrecisionInt8;
    }

    /// <summary>
    /// True when all 4 ONNX graphs (for <paramref name="precision"/> or either precision when
    /// <c>null</c>/<c>"auto"</c>) plus <c>tts.json</c> and <c>vocab.json</c> are present on disk.
    /// </summary>
    public static bool IsCoreInstalled(string modelsRoot, string? precision = null) =>
        ResolveInstalledPrecision(modelsRoot, precision) is not null;

    /// <summary>
    /// Resolve which BlueTTS precision (<c>"int8"</c> or <c>"fp32"</c>) is completely installed
    /// under <paramref name="modelsRoot"/>, honoring <paramref name="requestedPrecision"/> when
    /// available and falling back to the other precision if only one is on disk.
    /// </summary>
    public static string? ResolveInstalledPrecision(string modelsRoot, string? requestedPrecision = null)
    {
        string dir = DirectoryFor(modelsRoot);
        if (!Directory.Exists(dir)) return null;

        foreach (string f in SharedCoreFiles)
        {
            if (!File.Exists(Path.Combine(dir, f)))
                return null;
        }

        bool hasInt8 = File.Exists(Path.Combine(dir, VectorEstimatorInt8FileName));
        bool hasFp32 = File.Exists(Path.Combine(dir, VectorEstimatorFp32FileName));
        if (!hasInt8 && !hasFp32) return null;

        string preferred = NormalizePrecision(requestedPrecision);
        if (preferred == PrecisionFp32)
            return hasFp32 ? PrecisionFp32 : (hasInt8 ? PrecisionInt8 : null);
        return hasInt8 ? PrecisionInt8 : (hasFp32 ? PrecisionFp32 : null);
    }

    /// <summary>True when the optional on-demand RenikudPlus Hebrew ONNX model is present.</summary>
    public static bool HasHebrewPack(string modelsRoot) =>
        File.Exists(RenikudModelPathFor(modelsRoot));

    /// <summary>True when the optional Stage 4B voice-cloning reference encoder is present.</summary>
    public static bool HasReferenceEncoder(string modelsRoot) =>
        File.Exists(ReferenceEncoderPathFor(modelsRoot));

    /// <summary>
    /// Normalize a BCP-47 or alias language tag to the BlueTTS V3 model language code
    /// (<c>he</c>, <c>en</c>, <c>es</c>, <c>it</c>, <c>de</c>, <c>ru</c>).
    /// </summary>
    public static string NormalizeModelLanguage(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return "en";
        string norm = lang.Trim().ToLowerInvariant().Replace('_', '-');
        string primary = norm.Split('-')[0];
        return primary switch
        {
            "he" or "heb" or "iw" or "yi" or "yid" => "he",
            "en" or "eng" => "en",
            "es" or "spa" => "es",
            "it" or "ita" => "it",
            "de" or "ge" or "deu" or "ger" => "de",
            "ru" or "rus" => "ru",
            _ => "en",
        };
    }

    /// <summary>
    /// Resolve the <c>polyg2p</c> dialect tag for <paramref name="lang"/> (preserving
    /// <c>es-419</c> / Latin-American Spanish variants while keeping the model tag <c>&lt;es&gt;</c>).
    /// </summary>
    public static string ResolvePolyg2pLanguage(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return "en";
        string norm = lang.Trim().ToLowerInvariant().Replace('_', '-');
        if (norm is "es-419" or "es-la" or "es-mx" or "es-ar" or "es-us" or "es-co" or "es-cl" or "es-pe" or "es-ve")
            return "es-419";
        return NormalizeModelLanguage(norm);
    }

    public static bool IsSupportedLanguage(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return false;
        string primary = lang.Trim().ToLowerInvariant().Replace('_', '-').Split('-')[0];
        return primary is "he" or "heb" or "iw" or "yi" or "yid" or "en" or "eng" or "es" or "spa" or "it" or "ita" or "de" or "ge" or "deu" or "ger" or "ru" or "rus";
    }
}
