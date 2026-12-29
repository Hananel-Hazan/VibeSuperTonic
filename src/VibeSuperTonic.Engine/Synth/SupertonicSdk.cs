using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Supertonic
{
    // Available languages for multilingual TTS. "na" is upstream's language-agnostic
    // code (used when the input language is unknown; wrapped as <na>...</na> like any
    // other tag). It must be whitelisted here or PreprocessText rejects lang="na" —
    // matches supertone-inc/supertonic csharp/Helper.cs AVAILABLE_LANGS at v3.0.0 (32 entries).
    public static class Languages
    {
        public static readonly string[] Available = { "en", "ko", "ja", "ar", "bg", "cs", "da", "de", "el", "es", "et", "fi", "fr", "hi", "hr", "hu", "id", "it", "lt", "lv", "nl", "pl", "pt", "ro", "ru", "sk", "sl", "sv", "tr", "uk", "vi", "na" };
    }

    // ============================================================================
    // Configuration classes
    // ============================================================================

    public class Config
    {
        public AEConfig AE { get; set; } = null!;
        public TTLConfig TTL { get; set; } = null!;

        public class AEConfig
        {
            public int SampleRate { get; set; }
            public int BaseChunkSize { get; set; }
        }

        public class TTLConfig
        {
            public int ChunkCompressFactor { get; set; }
            public int LatentDim { get; set; }
        }
    }

    // ============================================================================
    // Style class
    // ============================================================================

    public class Style
    {
        public float[] Ttl { get; set; }
        public long[] TtlShape { get; set; }
        public float[] Dp { get; set; }
        public long[] DpShape { get; set; }
        internal int[] TtlShapeInt { get; }
        internal int[] DpShapeInt { get; }

        public Style(float[] ttl, long[] ttlShape, float[] dp, long[] dpShape)
        {
            Ttl = ttl;
            TtlShape = ttlShape;
            Dp = dp;
            DpShape = dpShape;
            TtlShapeInt = Array.ConvertAll(ttlShape, x => (int)x);
            DpShapeInt = Array.ConvertAll(dpShape, x => (int)x);
        }
    }

    // ============================================================================
    // Unicode text processor
    // ============================================================================

    public class UnicodeProcessor
    {
        private static readonly HashSet<string> AvailableLangSet = new(Languages.Available, StringComparer.Ordinal);
        private static readonly Regex CollapseSpacesRegex = new(@"\s+", RegexOptions.Compiled);
        private static readonly Regex EndsWithPunctuationRegex = new(
            @"[.!?;:,'\u0022\u201C\u201D\u2018\u2019)\]}…。」』】〉》›»]$",
            RegexOptions.Compiled);

        private readonly long[] _indexer;

        public UnicodeProcessor(string unicodeIndexerPath)
        {
            var json = File.ReadAllText(unicodeIndexerPath);
            _indexer = JsonSerializer.Deserialize<long[]>(json) ?? throw new Exception("Failed to load indexer");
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

        private string PreprocessText(string text, string lang)
        {
            if (!AvailableLangSet.Contains(lang))
                throw new ArgumentException($"Invalid language: {lang}. Available: {string.Join(", ", Languages.Available)}");

            text = text.Normalize(NormalizationForm.FormKD);

            // Single pass: remove emojis/special symbols and apply all 1:1 char/token
            // replacements without 20+ intermediate string allocations.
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

            // Fix spacing before punctuation and collapse duplicate quotes in one scan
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

            text = CollapseSpacesRegex.Replace(sb.ToString(), " ").Trim();

            if (!EndsWithPunctuationRegex.IsMatch(text))
                text += ".";

            return $"<{lang}>{text}</{lang}>";
        }

        internal (long[] textIds, int maxLen, float[] textMask) CallFlat(List<string> textList, List<string> langList)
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

        public (long[][] textIds, float[][][] textMask) Call(List<string> textList, List<string> langList)
        {
            var processedTexts = new string[textList.Count];
            var textIdsLengths = new long[textList.Count];
            long maxLen = 0;
            for (int i = 0; i < textList.Count; i++)
            {
                string p = PreprocessText(textList[i], langList[i]);
                processedTexts[i] = p;
                textIdsLengths[i] = p.Length;
                if (p.Length > maxLen) maxLen = p.Length;
            }

            var textIds = new long[textList.Count][];
            int indexerLen = _indexer.Length;
            for (int i = 0; i < processedTexts.Length; i++)
            {
                var row = new long[maxLen];
                string p = processedTexts[i];
                for (int j = 0; j < p.Length; j++)
                {
                    int code = p[j];
                    if ((uint)code < (uint)indexerLen)
                        row[j] = _indexer[code];
                }
                textIds[i] = row;
            }

            var textMask = Helper.LengthToMask(textIdsLengths);
            return (textIds, textMask);
        }
    }

    // ============================================================================
    // TextToSpeech class
    // ============================================================================

    public class TextToSpeech : IDisposable
    {
        private readonly Config _cfgs;
        private readonly UnicodeProcessor _textProcessor;
        private readonly InferenceSession _dpOrt;
        private readonly InferenceSession _textEncOrt;
        private readonly InferenceSession _vectorEstOrt;
        private readonly InferenceSession _vocoderOrt;
        // Cached output names per session. Needed for the RunOptions-aware
        // Run overload, which requires IReadOnlyCollection<string> for output
        // names (OutputMetadata.Keys is IEnumerable<string> via the interface
        // declaration, even though the underlying Dictionary's KeyCollection
        // implements IReadOnlyCollection). Cached once to avoid allocating
        // a List on every Run.
        private readonly IReadOnlyCollection<string> _dpOutputNames;
        private readonly IReadOnlyCollection<string> _textEncOutputNames;
        private readonly IReadOnlyCollection<string> _vectorEstOutputNames;
        private readonly IReadOnlyCollection<string> _vocoderOutputNames;
        public readonly int SampleRate;
        private readonly int _baseChunkSize;
        private readonly int _chunkCompressFactor;
        private readonly int _ldim;
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // Each session owns native handles for its ONNX graph + DML command queue;
            // they must be released explicitly. Swallow per-session errors so a bad
            // handle doesn't stop us from releasing the others.
            try { _dpOrt?.Dispose(); } catch { }
            try { _textEncOrt?.Dispose(); } catch { }
            try { _vectorEstOrt?.Dispose(); } catch { }
            try { _vocoderOrt?.Dispose(); } catch { }
        }

        public TextToSpeech(
            Config cfgs,
            UnicodeProcessor textProcessor,
            InferenceSession dpOrt,
            InferenceSession textEncOrt,
            InferenceSession vectorEstOrt,
            InferenceSession vocoderOrt)
        {
            _cfgs = cfgs;
            _textProcessor = textProcessor;
            _dpOrt = dpOrt;
            _textEncOrt = textEncOrt;
            _vectorEstOrt = vectorEstOrt;
            _vocoderOrt = vocoderOrt;
            _dpOutputNames = dpOrt.OutputMetadata.Keys.ToList();
            _textEncOutputNames = textEncOrt.OutputMetadata.Keys.ToList();
            _vectorEstOutputNames = vectorEstOrt.OutputMetadata.Keys.ToList();
            _vocoderOutputNames = vocoderOrt.OutputMetadata.Keys.ToList();
            SampleRate = cfgs.AE.SampleRate;
            _baseChunkSize = cfgs.AE.BaseChunkSize;
            _chunkCompressFactor = cfgs.TTL.ChunkCompressFactor;
            _ldim = cfgs.TTL.LatentDim;
        }

        private (float[] noisyLatent, float[] latentMask, int latentDim, int latentLen) SampleNoisyLatentFlat(float[] duration)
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

            // Generate masked Gaussian noise directly into a flat buffer (zero jagged allocations).
            var random = Random.Shared;
            var noisyLatent = new float[bsz * latentDim * latentLen];
            for (int b = 0; b < bsz; b++)
            {
                int active = latentLengths[b];
                int batchBase = b * latentDim * latentLen;
                for (int d = 0; d < latentDim; d++)
                {
                    int rowBase = batchBase + d * latentLen;
                    for (int t = 0; t < active; t++)
                    {
                        double u1 = 1.0 - random.NextDouble();
                        double u2 = 1.0 - random.NextDouble();
                        noisyLatent[rowBase + t] = (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
                    }
                }
            }

            return (noisyLatent, latentMask, latentDim, latentLen);
        }

        private (float[] wav, float[] duration) _Infer(List<string> textList, List<string> langList, Style style, int totalStep, float speed = 1.05f, CancellationToken cancellationToken = default, RunOptions? runOptions = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int bsz = textList.Count;
            if (bsz != style.TtlShape[0])
            {
                throw new ArgumentException("Number of texts must match number of style vectors");
            }

            // Process text directly into flat tensors (no jagged arrays or intermediate Lists)
            var (textIdsFlat, textMaxLen, textMaskFlat) = _textProcessor.CallFlat(textList, langList);
            var textIdsTensor = new DenseTensor<long>(textIdsFlat, new[] { bsz, textMaxLen });
            var textMaskTensor = new DenseTensor<float>(textMaskFlat, new[] { bsz, 1, textMaxLen });

            var styleTtlTensor = new DenseTensor<float>(style.Ttl, style.TtlShapeInt);
            var styleDpTensor = new DenseTensor<float>(style.Dp, style.DpShapeInt);

            var textIdsValue = NamedOnnxValue.CreateFromTensor("text_ids", textIdsTensor);
            var textMaskValue = NamedOnnxValue.CreateFromTensor("text_mask", textMaskTensor);
            var styleTtlValue = NamedOnnxValue.CreateFromTensor("style_ttl", styleTtlTensor);

            // Run duration predictor
            var dpInputs = new NamedOnnxValue[]
            {
                textIdsValue,
                NamedOnnxValue.CreateFromTensor("style_dp", styleDpTensor),
                textMaskValue,
            };
            using var dpOutputs = runOptions is null
                ? _dpOrt.Run(dpInputs)
                : _dpOrt.Run(dpInputs, _dpOutputNames, runOptions);
            var durOnnx = dpOutputs.First(o => o.Name == "duration").AsTensor<float>().ToArray();

            // Apply speed factor to duration
            for (int i = 0; i < durOnnx.Length; i++)
                durOnnx[i] /= speed;

            // Run text encoder
            var textEncInputs = new NamedOnnxValue[]
            {
                textIdsValue,
                styleTtlValue,
                textMaskValue,
            };
            using var textEncOutputs = runOptions is null
                ? _textEncOrt.Run(textEncInputs)
                : _textEncOrt.Run(textEncInputs, _textEncOutputNames, runOptions);
            var textEmbTensor = textEncOutputs.First(o => o.Name == "text_emb").AsTensor<float>();

            // Sample noisy latent directly into flat buffers
            var (xtFlat, latentMaskFlat, latentDim, latentLen) = SampleNoisyLatentFlat(durOnnx);
            var latentShape = new[] { bsz, latentDim, latentLen };
            var noisyLatentTensor = new DenseTensor<float>(xtFlat, latentShape);
            var latentMaskTensor = new DenseTensor<float>(latentMaskFlat, new[] { bsz, 1, latentLen });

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
                NamedOnnxValue.CreateFromTensor("total_step", new DenseTensor<float>(totalStepArray, new[] { bsz })),
                NamedOnnxValue.CreateFromTensor("current_step", new DenseTensor<float>(currentStepArray, new[] { bsz })),
            };

            // Iterative denoising: update xtFlat and currentStepArray in place across steps
            for (int step = 0; step < totalStep; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Array.Fill(currentStepArray, (float)step);

                using var vectorEstOutputs = runOptions is null
                    ? _vectorEstOrt.Run(vectorEstInputs)
                    : _vectorEstOrt.Run(vectorEstInputs, _vectorEstOutputNames, runOptions);
                var denoisedLatent = vectorEstOutputs.First(o => o.Name == "denoised_latent").AsTensor<float>();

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
            // Run vocoder directly over the updated xtFlat tensor
            var vocoderInputs = new NamedOnnxValue[]
            {
                NamedOnnxValue.CreateFromTensor("latent", noisyLatentTensor),
            };
            using var vocoderOutputs = runOptions is null
                ? _vocoderOrt.Run(vocoderInputs)
                : _vocoderOrt.Run(vocoderInputs, _vocoderOutputNames, runOptions);
            var wavTensor = vocoderOutputs.First(o => o.Name == "wav_tts").AsTensor<float>();

            float[] wavOut;
            if (wavTensor is DenseTensor<float> denseWav)
                wavOut = denseWav.Buffer.ToArray();
            else
                wavOut = wavTensor.ToArray();

            return (wavOut, durOnnx);
        }

        public (float[] wav, float[] duration) Call(string text, string lang, Style style, int totalStep, float speed = 1.05f, float silenceDuration = 0.3f, CancellationToken cancellationToken = default, RunOptions? runOptions = null)
        {
            if (style.TtlShape[0] != 1)
            {
                throw new ArgumentException("Single speaker text to speech only supports single style");
            }

            int maxLen = (lang == "ko" || lang == "ja") ? 120 : 300;
            var textList = Helper.ChunkText(text, maxLen);
            if (textList.Count == 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return _Infer(textList, new List<string> { lang }, style, totalStep, speed, cancellationToken, runOptions);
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
                var (wav, duration) = _Infer(singleText, singleLang, style, totalStep, speed, cancellationToken, runOptions);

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

            return (wavCat.ToArray(), new float[] { durCat });
        }

        public (float[] wav, float[] duration) Batch(List<string> textList, List<string> langList, Style style, int totalStep, float speed = 1.05f, CancellationToken cancellationToken = default)
        {
            return _Infer(textList, langList, style, totalStep, speed, cancellationToken);
        }
    }

    // ============================================================================
    // Persisted optimised graphs
    // ============================================================================

    /// <summary>
    /// ORT's optimised graph, saved beside a model so the next process start skips
    /// the optimisation pass. Shared by the Supertonic loader and the Piper
    /// backend, so there is one rule for when a saved graph may be trusted.
    ///
    /// <para><b>The file name is the key.</b> It folds in the source's file name,
    /// size and last-write time, the ORT version, the process architecture and the
    /// CPU's vector instruction sets (see <see cref="Prefix"/> for the one that is
    /// spelled out rather than hashed).
    /// Until 2026-11-20 the Supertonic cache was trusted whenever its files
    /// existed, so a model replaced by "Repair all" kept running its old graph on
    /// CPU while DirectML ran the new one (review item 10). A changed model now
    /// has a different name, so nothing has to remember to delete the old graph;
    /// the stale one is pruned once the new one is published.</para>
    ///
    /// <para><b>Written under a private temp name, then renamed.</b> ORT writes
    /// the graph during session creation, and two hosts starting together could
    /// otherwise read a half-written file: a protobuf error and a silent
    /// utterance. A rename either shows the whole file or none of it.</para>
    ///
    /// <para>Platform-neutral on purpose: this file is compiled into the Windows
    /// engine as well as the Linux backend.</para>
    /// </summary>
    public static class OptimizedGraphCache
    {
        private static readonly Lazy<string> OrtVersion =
            new(() => OrtEnv.Instance().GetVersionString());

        /// <summary>Temp files older than this belong to a process that died mid-write.</summary>
        private static readonly TimeSpan AbandonedTempAge = TimeSpan.FromHours(1);

        /// <summary>
        /// ORT warns, on every save at ORT_ENABLE_ALL, that the NCHWc layout it
        /// writes "may contain hardware specific optimizations". The instruction
        /// sets MLAS chooses its kernels by are therefore part of the key, so a
        /// portable home carried to another machine re-optimises instead of
        /// running a graph laid out for a different CPU.
        /// </summary>
        private static readonly string CpuFeatures = string.Concat(
            System.Runtime.Intrinsics.X86.Avx.IsSupported ? "avx," : "",
            System.Runtime.Intrinsics.X86.Avx2.IsSupported ? "avx2," : "",
            System.Runtime.Intrinsics.X86.Fma.IsSupported ? "fma," : "",
            System.Runtime.Intrinsics.X86.Avx512F.IsSupported ? "avx512f," : "",
            System.Runtime.Intrinsics.X86.Avx512BW.IsSupported ? "avx512bw," : "",
            System.Runtime.Intrinsics.X86.AvxVnni.IsSupported ? "avxvnni," : "",
            System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported ? "neon," : "");

        /// <summary>16 hex characters naming exactly one (source file, runtime, CPU) triple.</summary>
        public static string Key(string sourcePath)
        {
            var source = new FileInfo(sourcePath);
            string material = string.Join("|",
                source.Name,
                source.Length.ToString(CultureInfo.InvariantCulture),
                source.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                OrtVersion.Value,
                CpuFeatures);
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }

        /// <summary>Where the optimised graph for <paramref name="sourcePath"/> lives now.</summary>
        public static string PathFor(string sourcePath, string cacheDir, string stem) =>
            Path.Combine(cacheDir, Prefix(stem) + Key(sourcePath) + ".onnx");

        /// <summary>
        /// The architecture is in the name rather than the hash so that pruning
        /// stays within one: the Windows x64 and x86 engines share one
        /// <c>models</c> folder, and each would otherwise delete the other's graph
        /// on every load and re-optimise on the next.
        /// </summary>
        private static string Prefix(string stem) =>
            stem + ".optimized-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant() + "-";

        /// <summary>
        /// A session for <paramref name="sourcePath"/>: from the saved graph when it
        /// matches the source, otherwise optimised at <c>ORT_ENABLE_ALL</c> and
        /// saved for next time. <paramref name="newOptions"/> supplies everything
        /// else (threads, memory settings); it is called once per attempt, and the
        /// optimisation level and output path are set here. A cache directory that
        /// cannot be written costs the saving, never the session.
        /// </summary>
        public static InferenceSession Load(
            string sourcePath, string cacheDir, string stem, Func<SessionOptions> newOptions, out bool cacheHit)
        {
            string final = PathFor(sourcePath, cacheDir, stem);

            if (File.Exists(final))
            {
                using var hitOptions = newOptions();
                hitOptions.GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL;
                try
                {
                    var session = new InferenceSession(final, hitOptions);
                    cacheHit = true;
                    return session;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Unreadable despite its key (a disk that filled during an
                    // older release's write). Rebuild it rather than fail forever.
                    TryDelete(final);
                }
            }

            cacheHit = false;
            // #141: on read-only installs (e.g. Program Files), check writability once
            // before calling ORT_ENABLE_ALL so we don't optimize every model twice.
            if (!IsDirWritable(cacheDir))
            {
                using var plainRo = newOptions();
                plainRo.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
                return new InferenceSession(sourcePath, plainRo);
            }

            string temp = final + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N") + ".tmp";

            InferenceSession built;
            try
            {
                using var options = newOptions();
                options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
                options.OptimizedModelFilePath = temp;
                built = new InferenceSession(sourcePath, options);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Most often the directory refused the write. Load without saving;
                // if the model itself is broken this throws the real error.
                // Not narrowed to OnnxRuntimeException: measured with ORT 1.22.1,
                // a refused write carries an error code the managed binding has no
                // name for, and it arrives as a KeyNotFoundException.
                TryDelete(temp);
                using var plain = newOptions();
                plain.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
                return new InferenceSession(sourcePath, plain);
            }

            Publish(temp, final);
            Prune(cacheDir, stem, keep: final);
            return built;
        }

        private static bool IsDirWritable(string dir)
        {
            string probe = Path.Combine(dir, $".vst-write-probe-{Environment.ProcessId}-{Guid.NewGuid():N}.tmp");
            try
            {
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                TryDelete(probe);
            }
        }

        private static void Publish(string temp, string final)
        {
            try
            {
                // No overwrite: a process that published the same key first wrote
                // the same graph, and on Windows a file another host has open
                // cannot be replaced anyway.
                File.Move(temp, final, overwrite: false);
            }
            catch (IOException) { TryDelete(temp); }
            catch (UnauthorizedAccessException) { TryDelete(temp); }
        }

        /// <summary>Removes this stem's graphs for other keys, and temp files nobody is still writing.</summary>
        private static void Prune(string cacheDir, string stem, string keep)
        {
            try
            {
                foreach (string old in Directory.GetFiles(cacheDir, Prefix(stem) + "*.onnx"))
                    if (!string.Equals(Path.GetFullPath(old), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase))
                        TryDelete(old);

                DateTime cutoff = DateTime.UtcNow - AbandonedTempAge;
                foreach (string temp in Directory.GetFiles(cacheDir, Prefix(stem) + "*.tmp"))
                    if (File.GetLastWriteTimeUtc(temp) < cutoff)
                        TryDelete(temp);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // ============================================================================
    // Helper class with utility functions
    // ============================================================================

    public static class Helper
    {
        /// <summary>
        /// Where the SDK's progress lines go. Standard output by default, which is
        /// what the Linux daemon and the spikes have always had. The Windows engine
        /// replaces it before the first model load: loaded in-process by a SAPI
        /// client, its standard output is the HOST's, and a console host streaming
        /// audio there got these lines in the middle of it (review item 67).
        /// </summary>
        public static Action<string> Diagnostic { get; set; } = Console.WriteLine;

        // ============================================================================
        // Utility functions
        // ============================================================================

        public static float[][][] LengthToMask(long[] lengths, long maxLen = -1)
        {
            if (maxLen == -1)
            {
                maxLen = lengths.Max();
            }

            var mask = new float[lengths.Length][][];
            for (int i = 0; i < lengths.Length; i++)
            {
                mask[i] = new float[1][];
                mask[i][0] = new float[maxLen];
                for (int j = 0; j < maxLen; j++)
                {
                    mask[i][0][j] = j < lengths[i] ? 1.0f : 0.0f;
                }
            }
            return mask;
        }

        public static float[][][] GetLatentMask(long[] wavLengths, int baseChunkSize, int chunkCompressFactor)
        {
            int latentSize = baseChunkSize * chunkCompressFactor;
            var latentLengths = wavLengths.Select(len => (len + latentSize - 1) / latentSize).ToArray();
            return LengthToMask(latentLengths);
        }

        // ============================================================================
        // ONNX model loading
        // ============================================================================

        public static InferenceSession LoadOnnx(string onnxPath, SessionOptions opts)
        {
            return new InferenceSession(onnxPath, opts);
        }

        public static (InferenceSession dp, InferenceSession textEnc, InferenceSession vectorEst, InferenceSession vocoder)
            LoadOnnxAll(string onnxDir, SessionOptions opts)
        {
            InferenceSession LoadOne(string name) => LoadOnnx(Path.Combine(onnxDir, name + ".onnx"), opts);
            InferenceSession? dp = null, textEnc = null, vectorEst = null, vocoder = null;
            try
            {
                dp = LoadOne(ModelNames[0]);
                textEnc = LoadOne(ModelNames[1]);
                vectorEst = LoadOne(ModelNames[2]);
                vocoder = LoadOne(ModelNames[3]);
                return (dp, textEnc, vectorEst, vocoder);
            }
            catch
            {
                try { vocoder?.Dispose(); } catch { }
                try { vectorEst?.Dispose(); } catch { }
                try { textEnc?.Dispose(); } catch { }
                try { dp?.Dispose(); } catch { }
                throw;
            }
        }

        private static readonly string[] ModelNames = { "duration_predictor", "text_encoder", "vector_estimator", "vocoder" };

        // ============================================================================
        // Configuration loading
        // ============================================================================

        public static Config LoadCfgs(string onnxDir)
        {
            var cfgPath = Path.Combine(onnxDir, "tts.json");
            var json = File.ReadAllText(cfgPath);
            
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            
            return new Config
            {
                AE = new Config.AEConfig
                {
                    SampleRate = root.GetProperty("ae").GetProperty("sample_rate").GetInt32(),
                    BaseChunkSize = root.GetProperty("ae").GetProperty("base_chunk_size").GetInt32()
                },
                TTL = new Config.TTLConfig
                {
                    ChunkCompressFactor = root.GetProperty("ttl").GetProperty("chunk_compress_factor").GetInt32(),
                    LatentDim = root.GetProperty("ttl").GetProperty("latent_dim").GetInt32()
                }
            };
        }

        public static UnicodeProcessor LoadTextProcessor(string onnxDir)
        {
            var unicodeIndexerPath = Path.Combine(onnxDir, "unicode_indexer.json");
            return new UnicodeProcessor(unicodeIndexerPath);
        }

        // ============================================================================
        // Voice style loading
        // ============================================================================

        public static Style LoadVoiceStyle(List<string> voiceStylePaths, bool verbose = false)
        {
            int bsz = voiceStylePaths.Count;

            // Parse the first file once and reuse its document for index 0.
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

            var ttlShape = new long[] { bsz, ttlDim1, ttlDim2 };
            var dpShape = new long[] { bsz, dpDim1, dpDim2 };

            if (verbose)
            {
                Diagnostic($"Loaded {bsz} voice styles");
            }

            return new Style(ttlFlat, ttlShape, dpFlat, dpShape);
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
            {
                result.Add(val.GetInt64());
            }
            return result.ToArray();
        }

        // ============================================================================
        // TextToSpeech loading
        // ============================================================================

        /// <param name="gpuActive">
        /// True only when the DirectML provider was actually appended.
        ///
        /// <para>Reported rather than assumed, added 2026-08-19 for the thread
        /// sweep. <c>useGpu</c> is a request; this is the answer. The two differ
        /// on any machine without a usable DX12 device, and the difference used to
        /// exist only as a line on the console — so a "DirectML" benchmark row on
        /// such a machine would have been a CPU row wearing the wrong label, which
        /// is the one outcome that makes the GPU question look answered when it
        /// was never asked.</para>
        /// </param>
        public static TextToSpeech LoadTextToSpeech(
            string onnxDir,
            out bool gpuActive,
            bool useGpu = false,
            int intraOpThreads = 0,
            int interOpThreads = 1,
            int directMLDevice = 0,
            Action<SessionOptions, int>? appendGpuProvider = null,
            string? optCacheDir = null,
            Func<string, string, string, Func<SessionOptions>, InferenceSession>? loadCpuSession = null)
        {
            gpuActive = false;
            // When useGpu is true, append the DirectML execution provider for the device.
            // DirectML uses optimization passes specific to the GPU graph, so it cannot
            // share the CPU-optimized cache — we bypass the disk cache when on GPU.
            // Memory pattern + CPU mem arena are CPU-side optimizations; with DML they
            // either help less or interact poorly, so we disable them in that path.

            // Default ORT SessionOptions are conservative — basic graph opt, default threads,
            // memory patterns. For our streaming-TTS workload these defaults leave noticeable
            // CPU on the table. ORT_ENABLE_ALL fuses Conv+BN+ReLU and similar nodes; sequential
            // execution skips the inter-op parallel scheduler we don't need (one model at a
            // time). IntraOp / InterOp 0 = ORT auto-pick.
            //
            // First-run cost: graph optimization adds ~1-3s per model. We persist the optimized
            // graph into models/.optcache/ (via OptCacheManager when supplied by OrtSynthesizer,
            // or OptimizedGraphCache standalone) so subsequent starts skip optimization and all
            // engines share one cache root.
            string optimizedDir = !string.IsNullOrWhiteSpace(optCacheDir)
                ? optCacheDir
                : Path.GetFullPath(Path.Combine(onnxDir, "..", ".optcache"));
            string legacyOptimizedDir = Path.GetFullPath(Path.Combine(onnxDir, "..", "onnx-optimized"));

            SessionOptions NewOptions() => new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                EnableMemoryPattern = !useGpu,
                EnableCpuMemArena = !useGpu,
                InterOpNumThreads = Math.Max(0, interOpThreads),
                IntraOpNumThreads = Math.Max(0, intraOpThreads),
            };

            var cfgs = LoadCfgs(onnxDir);
            InferenceSession? dpOrt = null, textEncOrt = null, vectorEstOrt = null, vocoderOrt = null;

            try
            {
                if (useGpu)
                {
                    using var opts = NewOptions();
#if ORT_DIRECTML
                    // AppendExecutionProvider_DML takes priority — ops it can't run fall back to CPU.
                    // If DML init fails, dispose opts and fall through cleanly to the cached CPU path
                    // (with EnableMemoryPattern=true and EnableCpuMemArena=true) (#141).
                    try
                    {
                        opts.AppendExecutionProvider_DML(directMLDevice);
                        gpuActive = true;
                        Diagnostic($"DirectML provider appended (device {directMLDevice})");
                    }
                    catch (Exception ex)
                    {
                        Diagnostic($"DirectML init failed, falling back to cached CPU path: {ex.Message}");
                        useGpu = false;
                    }
#else
                    if (appendGpuProvider is not null) appendGpuProvider(opts, directMLDevice);
                    else opts.AppendExecutionProvider_CUDA(directMLDevice);
                    gpuActive = true;
                    Diagnostic($"GPU provider appended (device {directMLDevice})");
#endif
                    if (useGpu)
                        (dpOrt, textEncOrt, vectorEstOrt, vocoderOrt) = LoadOnnxAll(onnxDir, opts);
                }

                if (!useGpu)
                {
                    if (loadCpuSession is null)
                    {
                        try { Directory.CreateDirectory(optimizedDir); } catch { /* best-effort; Load copes */ }
                    }

                    InferenceSession LoadCached(string name)
                    {
                        string srcPath = Path.Combine(onnxDir, name + ".onnx");
                        var session = loadCpuSession is not null
                            ? loadCpuSession(srcPath, optimizedDir, name, NewOptions)
                            : OptimizedGraphCache.Load(srcPath, optimizedDir, name, NewOptions, out _);
                        // Clean up both unkeyed and keyed legacy graphs from earlier releases
                        // (`models/onnx-optimized/`, superseded by `models/.optcache/`).
                        try
                        {
                            string legacyUnkeyed = Path.Combine(legacyOptimizedDir, name + ".onnx");
                            if (File.Exists(legacyUnkeyed)) File.Delete(legacyUnkeyed);
                            if (Directory.Exists(legacyOptimizedDir))
                            {
                                foreach (string legacyKeyed in Directory.EnumerateFiles(legacyOptimizedDir, name + ".optimized-*.onnx"))
                                {
                                    try { File.Delete(legacyKeyed); }
                                    catch (IOException) { }
                                    catch (UnauthorizedAccessException) { }
                                }
                            }
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                        return session;
                    }

                    dpOrt = LoadCached(ModelNames[0]);
                    textEncOrt = LoadCached(ModelNames[1]);
                    vectorEstOrt = LoadCached(ModelNames[2]);
                    vocoderOrt = LoadCached(ModelNames[3]);

                    try
                    {
                        if (Directory.Exists(legacyOptimizedDir)
                            && !Directory.EnumerateFileSystemEntries(legacyOptimizedDir).Any())
                        {
                            Directory.Delete(legacyOptimizedDir);
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }

                var textProcessor = LoadTextProcessor(onnxDir);
                return new TextToSpeech(cfgs, textProcessor, dpOrt!, textEncOrt!, vectorEstOrt!, vocoderOrt!);
            }
            catch
            {
                try { vocoderOrt?.Dispose(); } catch { }
                try { vectorEstOrt?.Dispose(); } catch { }
                try { textEncOrt?.Dispose(); } catch { }
                try { dpOrt?.Dispose(); } catch { }
                throw;
            }
        }

        // ============================================================================
        // WAV file writing
        // ============================================================================

        public static void WriteWavFile(string filename, float[] audioData, int sampleRate)
        {
            using var writer = new BinaryWriter(File.Open(filename, FileMode.Create));

            int numChannels = 1;
            int bitsPerSample = 16;
            int byteRate = sampleRate * numChannels * bitsPerSample / 8;
            short blockAlign = (short)(numChannels * bitsPerSample / 8);
            int dataSize = audioData.Length * bitsPerSample / 8;

            // RIFF header
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + dataSize);
            writer.Write(Encoding.ASCII.GetBytes("WAVE"));

            // fmt chunk
            writer.Write(Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16); // fmt chunk size
            writer.Write((short)1); // audio format (PCM)
            writer.Write((short)numChannels);
            writer.Write(sampleRate);
            writer.Write(byteRate);
            writer.Write(blockAlign);
            writer.Write((short)bitsPerSample);

            // data chunk
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(dataSize);

            // Write audio data
            foreach (var sample in audioData)
            {
                float clamped = Math.Max(-1.0f, Math.Min(1.0f, sample));
                short intSample = (short)(clamped * 32767);
                writer.Write(intSample);
            }
        }

        // ============================================================================
        // Tensor conversion utilities
        // ============================================================================

        public static DenseTensor<float> ArrayToTensor(float[][][] array, long[] dims)
        {
            var flat = new List<float>();
            foreach (var batch in array)
            {
                foreach (var row in batch)
                {
                    flat.AddRange(row);
                }
            }
            return new DenseTensor<float>(flat.ToArray(), dims.Select(x => (int)x).ToArray());
        }

        public static DenseTensor<long> IntArrayToTensor(long[][] array, long[] dims)
        {
            var flat = new List<long>();
            foreach (var row in array)
            {
                flat.AddRange(row);
            }
            return new DenseTensor<long>(flat.ToArray(), dims.Select(x => (int)x).ToArray());
        }

        // ============================================================================
        // Timer utility
        // ============================================================================

        public static T Timer<T>(string name, Func<T> func)
        {
            var start = DateTime.Now;
            Diagnostic($"{name}...");
            var result = func();
            var elapsed = (DateTime.Now - start).TotalSeconds;
            Diagnostic($"  -> {name} completed in {elapsed:F2} sec");
            return result;
        }

        public static string SanitizeFilename(string text, int maxLen)
        {
            var result = new StringBuilder();
            int count = 0;
            foreach (char c in text)
            {
                if (count >= maxLen) break;
                if (char.IsLetterOrDigit(c))
                {
                    result.Append(c);
                }
                else
                {
                    result.Append('_');
                }
                count++;
            }
            return result.ToString();
        }

        // ============================================================================
        // Chunk text
        // ============================================================================

        private static readonly Regex ParagraphRegex = new(@"\n\s*\n+", RegexOptions.Compiled);
        private static readonly Regex SentenceRegex = new(
            @"(?<!Mr\.|Mrs\.|Ms\.|Dr\.|Prof\.|Sr\.|Jr\.|Ph\.D\.|etc\.|e\.g\.|i\.e\.|vs\.|Inc\.|Ltd\.|Co\.|Corp\.|St\.|Ave\.|Blvd\.)(?<!\b[A-Z]\.)(?<=[.!?])\s+",
            RegexOptions.Compiled);

        public static List<string> ChunkText(string text, int maxLen = 300)
        {
            string trimmed = text.Trim();
            if (trimmed.Length <= maxLen && !trimmed.Contains('\n'))
                return new List<string>(1) { trimmed };

            var chunks = new List<string>();

            var paragraphs = ParagraphRegex.Split(trimmed)
                .Select(p => p.Trim())
                .Where(p => !string.IsNullOrEmpty(p));

            foreach (var paragraph in paragraphs)
            {
                var sentences = SentenceRegex.Split(paragraph);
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
    }
}
