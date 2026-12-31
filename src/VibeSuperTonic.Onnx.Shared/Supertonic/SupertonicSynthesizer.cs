using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Onnx.Shared.Supertonic;

public sealed class SupertonicConfig
{
    public int SampleRate { get; init; }
    public int BaseChunkSize { get; init; }
    public int ChunkCompressFactor { get; init; }
    public int LatentDim { get; init; }

    public static SupertonicConfig Load(string onnxDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(onnxDir);
        string cfgPath = Path.Combine(onnxDir, "tts.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
        var root = doc.RootElement;

        return new SupertonicConfig
        {
            SampleRate = root.GetProperty("ae").GetProperty("sample_rate").GetInt32(),
            BaseChunkSize = root.GetProperty("ae").GetProperty("base_chunk_size").GetInt32(),
            ChunkCompressFactor = root.GetProperty("ttl").GetProperty("chunk_compress_factor").GetInt32(),
            LatentDim = root.GetProperty("ttl").GetProperty("latent_dim").GetInt32(),
        };
    }
}

public sealed class SupertonicStyle
{
    public float[] Ttl { get; }
    public long[] TtlShape { get; }
    public float[] Dp { get; }
    public long[] DpShape { get; }
    internal int[] TtlShapeInt { get; }
    internal int[] DpShapeInt { get; }

    public SupertonicStyle(float[] ttl, long[] ttlShape, float[] dp, long[] dpShape)
    {
        Ttl = ttl;
        TtlShape = ttlShape;
        Dp = dp;
        DpShape = dpShape;
        TtlShapeInt = Array.ConvertAll(ttlShape, x => (int)x);
        DpShapeInt = Array.ConvertAll(dpShape, x => (int)x);
    }

    public static SupertonicStyle LoadFromFile(string path) => LoadFromFiles([path]);

    public static SupertonicStyle LoadFromFiles(IReadOnlyList<string> voiceStylePaths)
    {
        if (voiceStylePaths is null || voiceStylePaths.Count == 0)
            throw new ArgumentException("At least one voice style path is required.", nameof(voiceStylePaths));

        int bsz = voiceStylePaths.Count;
        using var firstStream = File.OpenRead(voiceStylePaths[0]);
        using var firstDoc = JsonDocument.Parse(firstStream);
        var firstRoot = firstDoc.RootElement;

        var ttlDims = ParseInt64Array(firstRoot.GetProperty("style_ttl").GetProperty("dims"));
        var dpDims = ParseInt64Array(firstRoot.GetProperty("style_dp").GetProperty("dims"));

        long ttlDim1 = ttlDims[1];
        long ttlDim2 = ttlDims[2];
        long dpDim1 = dpDims[1];
        long dpDim2 = dpDims[2];

        int ttlStride = (int)(ttlDim1 * ttlDim2);
        int dpStride = (int)(dpDim1 * dpDim2);
        var ttlFlat = new float[bsz * ttlStride];
        var dpFlat = new float[bsz * dpStride];

        CopyFloat3DInto(firstRoot.GetProperty("style_ttl").GetProperty("data"), ttlFlat, 0);
        CopyFloat3DInto(firstRoot.GetProperty("style_dp").GetProperty("data"), dpFlat, 0);

        for (int i = 1; i < bsz; i++)
        {
            using var fs = File.OpenRead(voiceStylePaths[i]);
            using var doc = JsonDocument.Parse(fs);
            var root = doc.RootElement;
            CopyFloat3DInto(root.GetProperty("style_ttl").GetProperty("data"), ttlFlat, i * ttlStride);
            CopyFloat3DInto(root.GetProperty("style_dp").GetProperty("data"), dpFlat, i * dpStride);
        }

        return new SupertonicStyle(ttlFlat, [bsz, ttlDim1, ttlDim2], dpFlat, [bsz, dpDim1, dpDim2]);
    }

    private static void CopyFloat3DInto(JsonElement element, float[] dest, int offset)
    {
        int idx = offset;
        foreach (var batch in element.EnumerateArray())
        {
            foreach (var row in batch.EnumerateArray())
            {
                foreach (var val in row.EnumerateArray())
                {
                    dest[idx++] = val.GetSingle();
                }
            }
        }
    }

    private static long[] ParseInt64Array(JsonElement element)
    {
        var result = new List<long>();
        foreach (var val in element.EnumerateArray())
            result.Add(val.GetInt64());
        return result.ToArray();
    }
}

internal sealed partial class SupertonicTextProcessor
{
    public static readonly string[] AvailableLanguages =
    [
        "en", "ko", "ja", "ar", "bg", "cs", "da", "de", "el", "es", "et", "fi", "fr", "hi", "hr",
        "hu", "id", "it", "lt", "lv", "nl", "pl", "pt", "ro", "ru", "sk", "sl", "sv", "tr", "uk",
        "vi", "na",
    ];

    private static readonly HashSet<string> AvailableLangSet = new(AvailableLanguages, StringComparer.Ordinal);
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex CollapseSpacesRegex();

    [GeneratedRegex(@"[.!?;:,'\u0022\u201C\u201D\u2018\u2019)\]}…。」』】〉》›»]$", RegexOptions.CultureInvariant)]
    private static partial Regex EndsWithPunctuationRegex();

    private readonly long[] _indexer;

    public SupertonicTextProcessor(string unicodeIndexerPath)
    {
        var json = File.ReadAllText(unicodeIndexerPath);
        _indexer = JsonSerializer.Deserialize<long[]>(json)
            ?? throw new InvalidDataException($"Failed to load Supertonic unicode indexer from '{unicodeIndexerPath}'.");
    }

    private static bool IsEmojiCodePoint(int codePoint) =>
        (codePoint >= 0x1F600 && codePoint <= 0x1F64F) ||
        (codePoint >= 0x1F300 && codePoint <= 0x1F5FF) ||
        (codePoint >= 0x1F680 && codePoint <= 0x1F6FF) ||
        (codePoint >= 0x1F700 && codePoint <= 0x1F77F) ||
        (codePoint >= 0x1F780 && codePoint <= 0x1F7FF) ||
        (codePoint >= 0x1F800 && codePoint <= 0x1F8FF) ||
        (codePoint >= 0x1F900 && codePoint <= 0x1F9FF) ||
        (codePoint >= 0x1FA00 && codePoint <= 0x1FA6F) ||
        (codePoint >= 0x1FA70 && codePoint <= 0x1FAFF) ||
        (codePoint >= 0x2600 && codePoint <= 0x26FF) ||
        (codePoint >= 0x2700 && codePoint <= 0x27BF) ||
        (codePoint >= 0x1F1E6 && codePoint <= 0x1F1FF);

    private static string PreprocessText(string text, string lang)
    {
        if (!AvailableLangSet.Contains(lang))
            throw new ArgumentException($"Invalid language: {lang}. Available: {string.Join(", ", AvailableLanguages)}");

        text = text.Normalize(NormalizationForm.FormKD);

        var sb = new StringBuilder(text.Length + 16);
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                int cp = char.ConvertToUtf32(ch, text[i + 1]);
                if (!IsEmojiCodePoint(cp))
                {
                    sb.Append(ch);
                    sb.Append(text[i + 1]);
                }
                i++;
                continue;
            }

            if (IsEmojiCodePoint(ch)) continue;

            switch (ch)
            {
                case '–':
                case '‑':
                case '—':
                    sb.Append('-'); break;
                case '_':
                case '[':
                case ']':
                case '|':
                case '/':
                case '#':
                case '→':
                case '←':
                    sb.Append(' '); break;
                case '\u201C':
                case '\u201D':
                    sb.Append('"'); break;
                case '\u2018':
                case '\u2019':
                case '´':
                case '`':
                    sb.Append('\''); break;
                case '♥':
                case '☆':
                case '♡':
                case '©':
                case '\\':
                    break;
                case '@':
                    sb.Append(" at "); break;
                default:
                    sb.Append(ch); break;
            }
        }

        text = sb.ToString();
        if (text.Contains("e.g.,", StringComparison.Ordinal))
            text = text.Replace("e.g.,", "for example, ", StringComparison.Ordinal);
        if (text.Contains("i.e.,", StringComparison.Ordinal))
            text = text.Replace("i.e.,", "that is, ", StringComparison.Ordinal);

        sb.Clear();
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == ' ' && i + 1 < text.Length && text[i + 1] is ',' or '.' or '!' or '?' or ';' or ':' or '\'')
                continue;
            if ((ch == '"' || ch == '\'') && sb.Length > 0 && sb[^1] == ch)
                continue;
            sb.Append(ch);
        }

        text = CollapseSpacesRegex().Replace(sb.ToString(), " ").Trim();

        if (!EndsWithPunctuationRegex().IsMatch(text))
            text += ".";

        return $"<{lang}>{text}</{lang}>";
    }

    public (long[] TextIds, int MaxLen, float[] TextMask) CallFlat(List<string> textList, List<string> langList)
    {
        int bsz = textList.Count;
        var processed = new string[bsz];
        int maxLen = 0;
        for (int i = 0; i < bsz; i++)
        {
            string p = PreprocessText(textList[i], langList[i]);
            processed[i] = p;
            if (p.Length > maxLen) maxLen = p.Length;
        }

        var textIds = new long[bsz * maxLen];
        var textMask = new float[bsz * maxLen];
        int indexerLen = _indexer.Length;
        for (int i = 0; i < bsz; i++)
        {
            string p = processed[i];
            int rowOffset = i * maxLen;
            for (int j = 0; j < p.Length; j++)
            {
                int code = p[j];
                if ((uint)code < (uint)indexerLen)
                    textIds[rowOffset + j] = _indexer[code];
                textMask[rowOffset + j] = 1.0f;
            }
        }

        return (textIds, maxLen, textMask);
    }
}

public sealed partial class SupertonicPipeline : IDisposable
{
    private static readonly string[] ModelNames =
        ["duration_predictor", "text_encoder", "vector_estimator", "vocoder"];

    [GeneratedRegex(@"\n\s*\n+", RegexOptions.CultureInvariant)]
    private static partial Regex ParagraphRegex();

    [GeneratedRegex(
        @"(?<!Mr\.|Mrs\.|Ms\.|Dr\.|Prof\.|Sr\.|Jr\.|Ph\.D\.|etc\.|e\.g\.|i\.e\.|vs\.|Inc\.|Ltd\.|Co\.|Corp\.|St\.|Ave\.|Blvd\.)(?<!\b[A-Z]\.)(?<=[.!?])\s+",
        RegexOptions.CultureInvariant)]
    private static partial Regex SentenceRegex();

    private readonly SupertonicTextProcessor _textProcessor;
    private readonly InferenceSession _dpOrt;
    private readonly InferenceSession _textEncOrt;
    private readonly InferenceSession _vectorEstOrt;
    private readonly InferenceSession _vocoderOrt;
    private readonly string[] _dpOutputNames;
    private readonly string[] _textEncOutputNames;
    private readonly string[] _vectorEstOutputNames;
    private readonly string[] _vocoderOutputNames;
    private readonly int _dpDurationIndex;
    private readonly int _textEncEmbIndex;
    private readonly int _vectorEstLatentIndex;
    private readonly int _vocoderWavIndex;
    private readonly int _baseChunkSize;
    private readonly int _chunkCompressFactor;
    private readonly int _ldim;
    private bool _disposed;

    public int SampleRate { get; }

    internal SupertonicPipeline(
        SupertonicConfig cfgs,
        SupertonicTextProcessor textProcessor,
        InferenceSession dpOrt,
        InferenceSession textEncOrt,
        InferenceSession vectorEstOrt,
        InferenceSession vocoderOrt)
    {
        _textProcessor = textProcessor;
        _dpOrt = dpOrt;
        _textEncOrt = textEncOrt;
        _vectorEstOrt = vectorEstOrt;
        _vocoderOrt = vocoderOrt;
        _dpOutputNames = dpOrt.OutputMetadata.Keys.ToArray();
        _textEncOutputNames = textEncOrt.OutputMetadata.Keys.ToArray();
        _vectorEstOutputNames = vectorEstOrt.OutputMetadata.Keys.ToArray();
        _vocoderOutputNames = vocoderOrt.OutputMetadata.Keys.ToArray();
        _dpDurationIndex = Array.IndexOf(_dpOutputNames, "duration");
        _textEncEmbIndex = Array.IndexOf(_textEncOutputNames, "text_emb");
        _vectorEstLatentIndex = Array.IndexOf(_vectorEstOutputNames, "denoised_latent");
        _vocoderWavIndex = Array.IndexOf(_vocoderOutputNames, "wav_tts");
        SampleRate = cfgs.SampleRate;
        _baseChunkSize = cfgs.BaseChunkSize;
        _chunkCompressFactor = cfgs.ChunkCompressFactor;
        _ldim = cfgs.LatentDim;
    }

    public static SupertonicPipeline Load(
        string onnxDir,
        string provider,
        int deviceId,
        int intraOpThreads,
        int interOpThreads,
        string? optCacheDir,
        long maxOptCacheBytes) =>
        Load(onnxDir, provider, deviceId, intraOpThreads, interOpThreads, optCacheDir, maxOptCacheBytes, CancellationToken.None);

    internal static SupertonicPipeline Load(
        string onnxDir,
        string provider,
        int deviceId,
        int intraOpThreads,
        int interOpThreads,
        string? optCacheDir,
        long maxOptCacheBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(onnxDir))
            throw new DirectoryNotFoundException(
                $"ONNX model directory not found: {onnxDir}. Models download on first run.");

        var cfgs = SupertonicConfig.Load(onnxDir);
        string resolvedOptDir = string.IsNullOrWhiteSpace(optCacheDir)
            ? OptCacheManager.CacheDirectoryFor(Path.GetFullPath(Path.Combine(onnxDir, "..")))
            : optCacheDir;

        bool isCpu = string.Equals(provider, ExecutionProviders.Cpu, StringComparison.Ordinal);
        var sessionConfig = new OrtSessionConfig(
            Provider: provider,
            DeviceId: deviceId,
            IntraOpThreads: Math.Max(0, intraOpThreads),
            InterOpThreads: Math.Max(0, interOpThreads),
            EnableOptCache: isCpu && maxOptCacheBytes > 0,
            OptCacheDir: resolvedOptDir,
            CacheOwnerTag: EngineCapabilities.Supertonic.OptCacheOwnerPrefix,
            MaxOptCacheBytes: maxOptCacheBytes);

        string[] paths =
        [
            Path.Combine(onnxDir, ModelNames[0] + ".onnx"),
            Path.Combine(onnxDir, ModelNames[1] + ".onnx"),
            Path.Combine(onnxDir, ModelNames[2] + ".onnx"),
            Path.Combine(onnxDir, ModelNames[3] + ".onnx"),
        ];
        OrtSessionConfig[] configs = [sessionConfig, sessionConfig, sessionConfig, sessionConfig];
        var sessions = new InferenceSession?[4];
        var hits = new bool[4];

        OrtSessionFactory.CreateParallel(paths, configs, sessions, hits, cancellationToken);

        InferenceSession dp = sessions[0]!;
        InferenceSession enc = sessions[1]!;
        InferenceSession vf = sessions[2]!;
        InferenceSession voc = sessions[3]!;
        try
        {
            if (isCpu)
                CleanupLegacyOptimizedDir(onnxDir);

            var textProcessor = new SupertonicTextProcessor(Path.Combine(onnxDir, "unicode_indexer.json"));
            return new SupertonicPipeline(cfgs, textProcessor, dp, enc, vf, voc);
        }
        catch
        {
            try { voc.Dispose(); } catch { }
            try { vf.Dispose(); } catch { }
            try { enc.Dispose(); } catch { }
            try { dp.Dispose(); } catch { }
            throw;
        }
    }

    private static void CleanupLegacyOptimizedDir(string onnxDir)
    {
        string legacyOptimizedDir = Path.GetFullPath(Path.Combine(onnxDir, "..", "onnx-optimized"));
        if (!Directory.Exists(legacyOptimizedDir))
            return;

        try
        {
            foreach (string name in ModelNames)
            {
                string legacyUnkeyed = Path.Combine(legacyOptimizedDir, name + ".onnx");
                if (File.Exists(legacyUnkeyed))
                {
                    try { File.Delete(legacyUnkeyed); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                foreach (string legacyKeyed in Directory.EnumerateFiles(legacyOptimizedDir, name + ".optimized-*.onnx"))
                {
                    try { File.Delete(legacyKeyed); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            if (!Directory.EnumerateFileSystemEntries(legacyOptimizedDir).Any())
                Directory.Delete(legacyOptimizedDir);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public (float[] Wav, float[] Duration) Call(
        string text,
        string lang,
        SupertonicStyle style,
        int totalStep,
        float speed = 1.05f,
        float silenceDuration = 0.3f,
        CancellationToken cancellationToken = default,
        RunOptions? runOptions = null)
    {
        if (style.TtlShape[0] != 1)
            throw new ArgumentException("Single speaker text to speech only supports single style");

        int maxLen = (lang == "ko" || lang == "ja") ? 120 : 300;
        var textList = ChunkText(text, maxLen);
        if (textList.Count == 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Infer(textList, [lang], style, totalStep, speed, cancellationToken, runOptions);
        }

        float clampedSilence = float.IsFinite(silenceDuration) && silenceDuration > 0f ? silenceDuration : 0f;
        int silenceLen = (int)(clampedSilence * SampleRate);
        float[]? silence = silenceLen > 0 ? new float[silenceLen] : null;

        var wavCat = new List<float>();
        float durCat = 0.0f;
        var singleText = new List<string>(1) { "" };
        var singleLang = new List<string>(1) { lang };

        foreach (var chunk in textList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            singleText[0] = chunk;
            var (wav, duration) = Infer(singleText, singleLang, style, totalStep, speed, cancellationToken, runOptions);

            if (wavCat.Count == 0)
            {
                wavCat.AddRange(wav);
                durCat = duration[0];
            }
            else
            {
                if (silence is not null) wavCat.AddRange(silence);
                wavCat.AddRange(wav);
                durCat += duration[0] + clampedSilence;
            }
        }

        return (wavCat.ToArray(), [durCat]);
    }

    internal (short[] Pcm, float[] Duration) CallPcm16(
        string text,
        string lang,
        SupertonicStyle style,
        int totalStep,
        float speed = 1.05f,
        float silenceDuration = 0.3f,
        CancellationToken cancellationToken = default,
        RunOptions? runOptions = null)
    {
        if (style.TtlShape[0] != 1)
            throw new ArgumentException("Single speaker text to speech only supports single style");

        int maxLen = (lang == "ko" || lang == "ja") ? 120 : 300;
        var textList = ChunkText(text, maxLen);
        if (textList.Count == 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return InferPcm16(textList, [lang], style, totalStep, speed, cancellationToken, runOptions);
        }

        float clampedSilence = float.IsFinite(silenceDuration) && silenceDuration > 0f ? silenceDuration : 0f;
        int silenceLen = (int)(clampedSilence * SampleRate);

        var pieces = new List<short[]>(textList.Count);
        int totalSamples = 0;
        float durCat = 0.0f;
        var singleText = new List<string>(1) { "" };
        var singleLang = new List<string>(1) { lang };

        foreach (var chunk in textList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            singleText[0] = chunk;
            var (pcm, duration) = InferPcm16(singleText, singleLang, style, totalStep, speed, cancellationToken, runOptions);

            if (pieces.Count == 0)
            {
                pieces.Add(pcm);
                totalSamples = pcm.Length;
                durCat = duration[0];
            }
            else
            {
                if (silenceLen > 0)
                    totalSamples += silenceLen;
                pieces.Add(pcm);
                totalSamples += pcm.Length;
                durCat += duration[0] + clampedSilence;
            }
        }

        if (pieces.Count == 0)
            return ([], [durCat]);
        if (pieces.Count == 1)
            return (pieces[0], [durCat]);

        var combined = new short[totalSamples];
        int offset = 0;
        for (int i = 0; i < pieces.Count; i++)
        {
            if (i > 0 && silenceLen > 0)
                offset += silenceLen;
            short[] piece = pieces[i];
            piece.CopyTo(combined.AsSpan(offset));
            offset += piece.Length;
        }
        return (combined, [durCat]);
    }

    private (float[] Wav, float[] Duration) Infer(
        List<string> textList,
        List<string> langList,
        SupertonicStyle style,
        int totalStep,
        float speed,
        CancellationToken cancellationToken,
        RunOptions? runOptions)
    {
        using var vocoderOutputs = RunPipelineToVocoder(
            textList, langList, style, totalStep, speed, cancellationToken, runOptions, out float[] durOnnx);
        var wavTensor = GetOutputTensor(vocoderOutputs, _vocoderWavIndex, "wav_tts");

        float[] wavOut = wavTensor is DenseTensor<float> denseWav
            ? denseWav.Buffer.ToArray()
            : wavTensor.ToArray();

        return (wavOut, durOnnx);
    }

    private (short[] Pcm, float[] Duration) InferPcm16(
        List<string> textList,
        List<string> langList,
        SupertonicStyle style,
        int totalStep,
        float speed,
        CancellationToken cancellationToken,
        RunOptions? runOptions)
    {
        using var vocoderOutputs = RunPipelineToVocoder(
            textList, langList, style, totalStep, speed, cancellationToken, runOptions, out float[] durOnnx);
        var wavTensor = GetOutputTensor(vocoderOutputs, _vocoderWavIndex, "wav_tts");

        short[] pcmOut = wavTensor is DenseTensor<float> denseWav
            ? AudioBuffer.FloatToPcm16(denseWav.Buffer.Span)
            : AudioBuffer.FloatToPcm16(wavTensor.ToArray());

        return (pcmOut, durOnnx);
    }

    private IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunPipelineToVocoder(
        List<string> textList,
        List<string> langList,
        SupertonicStyle style,
        int totalStep,
        float speed,
        CancellationToken cancellationToken,
        RunOptions? runOptions,
        out float[] durOnnx)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int bsz = textList.Count;
        if (bsz != style.TtlShape[0])
            throw new ArgumentException("Number of texts must match number of style vectors");

        var (textIdsFlat, textMaxLen, textMaskFlat) = _textProcessor.CallFlat(textList, langList);
        var textIdsTensor = new DenseTensor<long>(textIdsFlat, [bsz, textMaxLen]);
        var textMaskTensor = new DenseTensor<float>(textMaskFlat, [bsz, 1, textMaxLen]);

        var styleTtlTensor = new DenseTensor<float>(style.Ttl, style.TtlShapeInt);
        var styleDpTensor = new DenseTensor<float>(style.Dp, style.DpShapeInt);

        var textIdsValue = NamedOnnxValue.CreateFromTensor("text_ids", textIdsTensor);
        var textMaskValue = NamedOnnxValue.CreateFromTensor("text_mask", textMaskTensor);
        var styleTtlValue = NamedOnnxValue.CreateFromTensor("style_ttl", styleTtlTensor);

        var dpInputs = new NamedOnnxValue[]
        {
            textIdsValue,
            NamedOnnxValue.CreateFromTensor("style_dp", styleDpTensor),
            textMaskValue,
        };
        using var dpOutputs = runOptions is null
            ? _dpOrt.Run(dpInputs)
            : _dpOrt.Run(dpInputs, _dpOutputNames, runOptions);
        durOnnx = GetOutputTensor(dpOutputs, _dpDurationIndex, "duration").ToArray();

        for (int i = 0; i < durOnnx.Length; i++)
            durOnnx[i] /= speed;

        var textEncInputs = new NamedOnnxValue[]
        {
            textIdsValue,
            styleTtlValue,
            textMaskValue,
        };
        using var textEncOutputs = runOptions is null
            ? _textEncOrt.Run(textEncInputs)
            : _textEncOrt.Run(textEncInputs, _textEncOutputNames, runOptions);
        var textEmbTensor = GetOutputTensor(textEncOutputs, _textEncEmbIndex, "text_emb");

        var (xtFlat, latentMaskFlat, latentDim, latentLen) = SampleNoisyLatentFlat(durOnnx);
        var noisyLatentTensor = new DenseTensor<float>(xtFlat, [bsz, latentDim, latentLen]);
        var latentMaskTensor = new DenseTensor<float>(latentMaskFlat, [bsz, 1, latentLen]);

        var totalStepArray = new float[bsz];
        Array.Fill(totalStepArray, (float)totalStep);
        var currentStepArray = new float[bsz];

        var vectorEstInputs = new NamedOnnxValue[]
        {
            NamedOnnxValue.CreateFromTensor("noisy_latent", noisyLatentTensor),
            NamedOnnxValue.CreateFromTensor("text_emb", textEmbTensor),
            styleTtlValue,
            textMaskValue,
            NamedOnnxValue.CreateFromTensor("latent_mask", latentMaskTensor),
            NamedOnnxValue.CreateFromTensor("total_step", new DenseTensor<float>(totalStepArray, [bsz])),
            NamedOnnxValue.CreateFromTensor("current_step", new DenseTensor<float>(currentStepArray, [bsz])),
        };

        for (int step = 0; step < totalStep; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            float stepF = step;
            for (int b = 0; b < bsz; b++)
                currentStepArray[b] = stepF;

            using var vectorEstOutputs = runOptions is null
                ? _vectorEstOrt.Run(vectorEstInputs)
                : _vectorEstOrt.Run(vectorEstInputs, _vectorEstOutputNames, runOptions);
            var denoisedLatent = GetOutputTensor(vectorEstOutputs, _vectorEstLatentIndex, "denoised_latent");

            if (denoisedLatent is DenseTensor<float> dense)
            {
                dense.Buffer.Span.CopyTo(xtFlat);
            }
            else
            {
                for (int i = 0; i < xtFlat.Length; i++)
                    xtFlat[i] = denoisedLatent.GetValue(i);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var vocoderInputs = new NamedOnnxValue[]
        {
            NamedOnnxValue.CreateFromTensor("latent", noisyLatentTensor),
        };
        return runOptions is null
            ? _vocoderOrt.Run(vocoderInputs)
            : _vocoderOrt.Run(vocoderInputs, _vocoderOutputNames, runOptions);
    }

    private static Tensor<float> GetOutputTensor(
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs,
        int index,
        string name)
    {
        if ((uint)index >= (uint)outputs.Count)
            throw new InvalidOperationException($"Supertonic ONNX model is missing expected output '{name}'.");
        return outputs[index].AsTensor<float>();
    }

    private (float[] NoisyLatent, float[] LatentMask, int LatentDim, int LatentLen) SampleNoisyLatentFlat(float[] duration)
    {
        int bsz = duration.Length;
        int chunkSize = _baseChunkSize * _chunkCompressFactor;
        var latentLengths = new int[bsz];
        int latentLen = 1;
        for (int b = 0; b < bsz; b++)
        {
            float d = duration[b];
            long wavLen = float.IsFinite(d) && d > 0f ? (long)(d * SampleRate) : 1L;
            if (wavLen < 1) wavLen = 1;
            int lat = (int)((wavLen + chunkSize - 1) / chunkSize);
            if (lat < 1) lat = 1;
            latentLengths[b] = lat;
            if (lat > latentLen) latentLen = lat;
        }

        int latentDim = _ldim * _chunkCompressFactor;
        var latentMask = new float[bsz * latentLen];
        for (int b = 0; b < bsz; b++)
        {
            int active = latentLengths[b];
            int row = b * latentLen;
            for (int t = 0; t < active; t++) latentMask[row + t] = 1.0f;
        }

        var random = Random.Shared;
        var noisyLatent = new float[bsz * latentDim * latentLen];
        for (int b = 0; b < bsz; b++)
        {
            int active = latentLengths[b];
            int batchBase = b * latentDim * latentLen;
            for (int d = 0; d < latentDim; d++)
            {
                int rowBase = batchBase + d * latentLen;
                int t = 0;
                for (; t + 1 < active; t += 2)
                {
                    float u1 = MathF.Max(1e-7f, 1.0f - (float)random.NextDouble());
                    float u2 = (float)random.NextDouble();
                    float r = MathF.Sqrt(-2.0f * MathF.Log(u1));
                    float theta = 2.0f * MathF.PI * u2;
                    var (sin, cos) = MathF.SinCos(theta);
                    noisyLatent[rowBase + t] = r * cos;
                    noisyLatent[rowBase + t + 1] = r * sin;
                }
                if (t < active)
                {
                    float u1 = MathF.Max(1e-7f, 1.0f - (float)random.NextDouble());
                    float u2 = (float)random.NextDouble();
                    float r = MathF.Sqrt(-2.0f * MathF.Log(u1));
                    float theta = 2.0f * MathF.PI * u2;
                    noisyLatent[rowBase + t] = r * MathF.Cos(theta);
                }
            }
        }

        return (noisyLatent, latentMask, latentDim, latentLen);
    }

    private static List<string> ChunkText(string text, int maxLen = 300)
    {
        string trimmed = text.Trim();
        if (trimmed.Length <= maxLen && !trimmed.Contains('\n'))
            return [trimmed];

        var chunks = new List<string>();
        var paragraphs = ParagraphRegex().Split(trimmed)
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p));

        foreach (var paragraph in paragraphs)
        {
            var sentences = SentenceRegex().Split(paragraph);
            string currentChunk = "";

            foreach (var sentence in sentences)
            {
                if (string.IsNullOrEmpty(sentence)) continue;

                if (currentChunk.Length + sentence.Length + 1 <= maxLen)
                {
                    if (!string.IsNullOrEmpty(currentChunk))
                        currentChunk += " ";
                    currentChunk += sentence;
                }
                else
                {
                    if (!string.IsNullOrEmpty(currentChunk))
                        chunks.Add(currentChunk.Trim());
                    currentChunk = sentence;
                }
            }

            if (!string.IsNullOrEmpty(currentChunk))
                chunks.Add(currentChunk.Trim());
        }

        if (chunks.Count == 0)
            chunks.Add(trimmed);

        return chunks;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _dpOrt.Dispose(); } catch { }
        try { _textEncOrt.Dispose(); } catch { }
        try { _vectorEstOrt.Dispose(); } catch { }
        try { _vocoderOrt.Dispose(); } catch { }
    }
}

/// <summary>
/// Unified Supertonic 3 neural synthesizer shared identically across Linux
/// (<c>VibeSuperTonic.Onnx.Ort</c>) and Windows (<c>VibeSuperTonic.Engine</c> under
/// <c>#if ORT_DIRECTML</c>).
/// </summary>
public sealed class SupertonicSynthesizer : ISynthesizer
{
    private const int MaxCachedStyles = 64;

    private readonly string _onnxDir;
    private readonly string _voiceStylesDir;
    private readonly string _provider;
    private readonly int _deviceId;
    private readonly int _intraOpThreads;
    private readonly int _interOpThreads;
    private readonly string _optCacheDir;
    private readonly long _maxOptCacheBytes;

    private readonly UnloadableOnnxSession<SupertonicPipeline> _session;
    private readonly VoiceCache<SupertonicStyle> _styles = new(MaxCachedStyles, StringComparer.OrdinalIgnoreCase);
    private int _sampleRate;

    public static Action<string> Diagnostic { get; set; } = Console.WriteLine;

    public bool IsLoaded => _session.IsLoaded;

    internal TimeSpan DrainTimeout
    {
        get => _session.DrainTimeout;
        set => _session.DrainTimeout = value;
    }

    internal Action? BeforeCallForTest
    {
        get => _session.BeforeCallForTest;
        set => _session.BeforeCallForTest = value;
    }

    internal int NativeDisposals => _session.NativeDisposals;

    public SupertonicSynthesizer(
        string modelsRoot,
        string provider = ExecutionProviders.Cpu,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        string? optCacheDir = null,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes,
        int deviceId = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        if (!OrtProviders.IsSupported(provider))
            throw new ArgumentException(
                $"unknown or unsupported execution provider '{provider}'", nameof(provider));

        _onnxDir = Path.Combine(modelsRoot, EngineCapabilities.Supertonic.OnnxFolderName);
        _voiceStylesDir = Path.Combine(modelsRoot, EngineCapabilities.Supertonic.StoreFolderName);
        _provider = provider;
        _deviceId = deviceId;
        _intraOpThreads = Math.Max(0, intraOpThreads);
        _interOpThreads = Math.Max(0, interOpThreads);
        _optCacheDir = string.IsNullOrWhiteSpace(optCacheDir)
            ? OptCacheManager.CacheDirectoryFor(modelsRoot)
            : optCacheDir;
        _maxOptCacheBytes = maxOptCacheBytes;

        _session = new UnloadableOnnxSession<SupertonicPipeline>(
            this,
            CreatePipeline,
            _ => _styles.Clear());
    }

    public string Provider => _provider;

    public static string? ProbeCuda() => OrtProviders.Probe(ExecutionProviders.Cuda);

    public static string? ProbeGpu(string provider, int deviceId = 0) => OrtProviders.Probe(provider, deviceId);

    public int SampleRate
    {
        get
        {
            ObjectDisposedException.ThrowIf(_session.IsDisposed, this);

            int cached = Volatile.Read(ref _sampleRate);
            if (cached > 0) return cached;

            if (!Directory.Exists(_onnxDir))
                throw new DirectoryNotFoundException(
                    $"ONNX model directory not found: {_onnxDir}. Models download on first run.");

            int rate = SupertonicConfig.Load(_onnxDir).SampleRate;
            Volatile.Write(ref _sampleRate, rate);
            return rate;
        }
    }

    public short[] Synthesize(
        string text,
        SynthesisOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opts = options.Require<SupertonicOptions>("Supertonic");
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text)) return [];

        try
        {
            return _session.RunWithSession((pipeline, runOptions) =>
            {
                SupertonicStyle style = LoadStyle(opts.VoiceId);
                var (pcm, _) = pipeline.CallPcm16(
                    text, opts.Language, style,
                    opts.TotalStep, opts.Speed, opts.SilenceSeconds,
                    cancellationToken, runOptions);

                cancellationToken.ThrowIfCancellationRequested();
                return pcm;
            }, cancellationToken);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                "Synthesis cancelled: ONNX Run terminated.", cancellationToken);
        }
    }

    public Task PreloadAsync(CancellationToken cancellationToken = default) =>
        _session.PreloadAsync(cancellationToken);

    public bool TryUnloadWhenIdle(Func<bool>? canUnload = null) =>
        _session.TryUnloadWhenIdle(canUnload);

    public SupertonicStyle LoadStyle(string voiceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceId);
        ObjectDisposedException.ThrowIf(_session.IsDisposed, this);

        string bare = VoiceId.Parse(voiceId.Trim()).Bare;
        if (!StorePath.IsSafeVoiceId(bare))
            throw new ArgumentException($"'{voiceId}' is not a safe Supertonic voice id.", nameof(voiceId));

        string? path = StorePath.Under(_voiceStylesDir, bare + ".json");
        var fi = path is null ? null : new FileInfo(path);
        if (fi is null || !fi.Exists)
            throw new FileNotFoundException($"Voice style not found for '{voiceId}'", path ?? Path.Combine(_voiceStylesDir, bare + ".json"));

        return _styles.GetOrAdd(
            bare,
            fi.LastWriteTimeUtc.Ticks,
            fi.Length,
            () => SupertonicStyle.LoadFromFile(fi.FullName));
    }

    public bool DropStyle(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId) || _session.IsDisposed)
            return false;

        string bare = VoiceId.Parse(voiceId.Trim()).Bare;
        return _styles.Remove(bare);
    }

    private SupertonicPipeline CreatePipeline(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pipeline = SupertonicPipeline.Load(
            _onnxDir,
            _provider,
            _deviceId,
            _intraOpThreads,
            _interOpThreads,
            _optCacheDir,
            _maxOptCacheBytes,
            cancellationToken);
        Volatile.Write(ref _sampleRate, pipeline.SampleRate);
        return pipeline;
    }

    public void Dispose()
    {
        _session.Dispose();
        _styles.Clear();
    }
}
