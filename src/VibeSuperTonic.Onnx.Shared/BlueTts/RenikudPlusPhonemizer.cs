using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Onnx.Shared.BlueTts;

/// <summary>
/// Pure-C# Hebrew grapheme-to-phoneme (G2P) frontend for BlueTTS V3 running
/// <c>notmax123/RenikudPlus</c> (<c>model_int8.onnx</c>, Apache-2.0) directly via
/// ONNX Runtime.
///
/// <para><b>Attribution:</b> Adapted and ported to C# from <c>renikud_onnx</c> in
/// <c>maxmelichov/RenikudPlus</c> (<see href="https://github.com/maxmelichov/RenikudPlus"/>,
/// CC BY 4.0 / Apache-2.0) and ONNX weights from <c>notmax123/RenikudPlus</c>
/// (<see href="https://huggingface.co/notmax123/RenikudPlus"/>, Apache-2.0).
/// Modifications include porting the character tokenizer, niqqud constraint parser,
/// exact structured-cascade MAP decoder, and long-input windowing to pure C#, and
/// integrating <see cref="OrtDrainGate"/>, <see cref="RunOptions.Terminate"/>, and
/// idle/LRU session unloading.</para>
///
/// <para><b>Shared across Linux and Windows:</b> lives in <c>VibeSuperTonic.Onnx.Shared</c>
/// with zero reference to <c>VibeSuperTonic.Piper</c>, compiling cleanly into Linux
/// <c>Onnx.Ort</c> and Windows <c>Engine</c> (<c>#if ORT_DIRECTML</c>).</para>
///
/// <para><b>Lazy &amp; unloadable:</b> construction performs zero I/O (0 MB startup RSS).
/// The ~297 MB INT8 model loads lazily on first Hebrew utterance outside <c>_gate</c>
/// and unloads cleanly via <see cref="TryUnloadWhenIdle"/>.</para>
/// </summary>
public sealed partial class RenikudPlusPhonemizer : IBlueTtsHebrewPhonemizer
{
    public const int SafeChunkChars = 2046; // 2048 - [CLS] - [SEP]
    public const int DefaultEstimatedRamMb = BlueTtsAssets.RenikudEstimatedRamMb;

    private const char Alef = 'א';
    private const char Tav = 'ת';
    private const char StressMark = 'ˈ';
    private const float NegInf = -1e30f;

    private const char PointPatah = '\u05B7';
    private const char PointHatafPatah = '\u05B2';
    private const char PointQamats = '\u05B8';
    private const char PointQamatsQatan = '\u05C7';
    private const char PointHatafQamats = '\u05B3';
    private const char PointSegol = '\u05B6';
    private const char PointTsere = '\u05B5';
    private const char PointHatafSegol = '\u05B1';
    private const char PointHiriq = '\u05B4';
    private const char PointHolam = '\u05B9';
    private const char PointHolamHaser = '\u05BA';
    private const char PointQubuts = '\u05BB';
    private const char PointSheva = '\u05B0';
    private const char PointDagesh = '\u05BC';
    private const char PointShinDot = '\u05C1';
    private const char PointSinDot = '\u05C2';

    private const int RegexTimeoutMs = 2000;

    [GeneratedRegex(@"[׳'`´]", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex GereshNormRx();

    [GeneratedRegex(@"[״""“”]", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex GershayimNormRx();

    [GeneratedRegex(@"\S+", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex NonWhitespaceRx();

    private static readonly Dictionary<char, string[]> PointVowels = new()
    {
        [PointPatah] = ["a"],
        [PointHatafPatah] = ["a"],
        [PointQamats] = ["a", "o"],
        [PointQamatsQatan] = ["o"],
        [PointHatafQamats] = ["o"],
        [PointSegol] = ["e"],
        [PointTsere] = ["e"],
        [PointHatafSegol] = ["e"],
        [PointHiriq] = ["i"],
        [PointHolam] = ["o"],
        [PointHolamHaser] = ["o"],
        [PointQubuts] = ["u"],
        [PointSheva] = ["∅", "e"],
    };

    private static readonly Dictionary<char, string> DageshHard = new()
    {
        ['ב'] = "b", ['כ'] = "k", ['ך'] = "k", ['פ'] = "p", ['ף'] = "p",
    };

    private static readonly Dictionary<char, string> DageshSoft = new()
    {
        ['ב'] = "v", ['כ'] = "χ", ['ך'] = "χ", ['פ'] = "f", ['ף'] = "f",
    };

    private const string SentenceEnds = ".!?;\n\r…׃";
    private const string ClauseEnds = ",:–—";

    internal readonly record struct NiqqudConstraint(string[]? Consonants, string[]? Vowels);

    private sealed class ModelMetadataCache
    {
        public Dictionary<string, int> Vocab { get; init; } = new(StringComparer.Ordinal);
        public int UnkId { get; init; }
        public int ClsId { get; init; }
        public int SepId { get; init; }
        public Dictionary<int, string> ConsonantVocab { get; init; } = new();
        public Dictionary<int, string> VowelVocab { get; init; } = new();
        public Dictionary<string, int> ConsonantIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> VowelIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<char, int[]> LetterConstraints { get; init; } = new();
        public Dictionary<char, string> GereshMap { get; init; } = new();
        public bool SupportsGender { get; init; }
        public bool SupportsExactMap { get; init; }
        public bool CondSoftmax { get; init; }
        public int NumConsonants { get; init; }
        public int NumVowels { get; init; }
        public int NumStress { get; init; }
        public float[] WvC { get; init; } = []; // [C * V]
        public float[] WsC { get; init; } = []; // [C * S]
        public float[] WsV { get; init; } = []; // [V * S]
        public bool[] Forbidden { get; init; } = []; // [27 * C]
    }

    private sealed class LoadedModel : IDisposable
    {
        public InferenceSession Session { get; }
        public ModelMetadataCache Meta { get; }
        public string[] OutputNames { get; }
        public int ConsonantIndex { get; }
        public int VowelIndex { get; }
        public int StressIndex { get; }

        public LoadedModel(InferenceSession session)
        {
            Session = session;
            OutputNames = ["consonant_logits", "vowel_logits", "stress_logits"];
            foreach (string req in OutputNames)
            {
                if (!session.OutputMetadata.ContainsKey(req))
                {
                    session.Dispose();
                    throw new InvalidDataException(
                        $"RenikudPlus ONNX model is missing required output '{req}'.");
                }
            }
            ConsonantIndex = 0;
            VowelIndex = 1;
            StressIndex = 2;

            try
            {
                Meta = ParseMetadata(session);
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        public void Dispose() => Session.Dispose();
    }

    private readonly string _modelPath;
    private readonly string _provider;
    private readonly int _intraOpThreads;
    private readonly int _interOpThreads;
    private readonly string? _optCacheDir;
    private readonly bool _enableOptCache;
    private readonly long _maxOptCacheBytes;
    private readonly GraphOptimizationLevel _graphOptimizationLevel;

    private readonly UnloadableOnnxSession<LoadedModel> _session;

    internal TimeSpan DrainTimeout
    {
        get => _session.DrainTimeout;
        set => _session.DrainTimeout = value;
    }
    internal Action? BeforeRunForTest
    {
        get => _session.BeforeCallForTest;
        set => _session.BeforeCallForTest = value;
    }
    internal int NativeDisposals => _session.NativeDisposals;
    internal int LoadCount => _session.LoadCount;

    public bool IsLoaded => _session.IsLoaded;
    public int ResidentRamMb => IsLoaded ? DefaultEstimatedRamMb : 0;

    public RenikudPlusPhonemizer(
        string modelPath,
        string provider = ExecutionProviders.Cpu,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        string? optCacheDir = null,
        bool enableOptCache = false,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes,
        // ORT_ENABLE_BASIC avoids ORT 1.22.1/1.29.0 INT8 extended-fusion drift on
        // RenikudPlus model_int8.onnx (matching PhonikudPhonemizer in Stage 1): loads
        // ~210 ms faster (369 ms vs 582 ms), eliminates pronunciation flips on words
        // like ומבורך / הגייה / בבדיקת, and achieves 99.95% char agreement across ORT
        // versions with 100/100 bit-exact ExactMap + ParseNiqqud parity.
        GraphOptimizationLevel graphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        if (!OrtProviders.IsSupported(provider))
            throw new ArgumentException($"Unknown execution provider '{provider}'.", nameof(provider));

        _modelPath = modelPath;
        _provider = provider;
        _intraOpThreads = Math.Max(0, intraOpThreads);
        _interOpThreads = Math.Max(0, interOpThreads);
        _optCacheDir = optCacheDir;
        _enableOptCache = enableOptCache;
        _maxOptCacheBytes = maxOptCacheBytes;
        _graphOptimizationLevel = graphOptimizationLevel;
        _session = new UnloadableOnnxSession<LoadedModel>(this, CreateLoadedModel);
    }

    public static RenikudPlusPhonemizer FromModelsRoot(
        string modelsRoot,
        string provider = ExecutionProviders.Cpu,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        string? optCacheDir = null,
        bool enableOptCache = false,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes,
        GraphOptimizationLevel graphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        return new RenikudPlusPhonemizer(
            BlueTtsAssets.RenikudModelPathFor(modelsRoot),
            provider,
            intraOpThreads,
            interOpThreads,
            optCacheDir ?? OptCacheManager.CacheDirectoryFor(modelsRoot),
            enableOptCache,
            maxOptCacheBytes,
            graphOptimizationLevel);
    }

    string IBlueTtsHebrewPhonemizer.Phonemize(string text, CancellationToken cancellationToken) =>
        Phonemize(text, useNiqqud: false, normalizeNumbers: false, speaker: 0, targetSpeaker: 0,
            exactMap: null, cancellationToken: cancellationToken);

    /// <summary>
    /// Convert Hebrew text to IPA matching <c>renikud_onnx.G2P.phonemize</c>.
    /// </summary>
    public string Phonemize(
        string text,
        bool useNiqqud = false,
        bool normalizeNumbers = false,
        int speaker = 0,
        int targetSpeaker = 0,
        bool? exactMap = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(text)) return string.Empty;

        string working = normalizeNumbers
            ? HebrewTextNormalizer.Normalize(text, preserveLatinSpans: false)
            : text;

        working = NormalizeGraphemes(working);
        string nfd = working.Normalize(NormalizationForm.FormD);

        string bare;
        Dictionary<int, NiqqudConstraint>? constraints;
        if (useNiqqud)
        {
            (bare, constraints) = ParseNiqqud(nfd);
        }
        else
        {
            bare = StripNiqqud(nfd);
            constraints = null;
        }

        if (bare.Length == 0)
            return string.Empty;

        List<string> windows = SplitForDecode(bare, SafeChunkChars);
        try
        {
            return _session.RunWithSession((model, runOptions) =>
            {
                if (windows.Count == 1)
                    return PhonemizeWindow(model, windows[0], constraints, speaker, targetSpeaker, exactMap, runOptions, cancellationToken);

                var sb = new StringBuilder(bare.Length * 2);
                int offset = 0;
                foreach (string w in windows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Dictionary<int, NiqqudConstraint>? winConstraints = null;
                    if (constraints is not null && constraints.Count > 0)
                    {
                        winConstraints = new Dictionary<int, NiqqudConstraint>();
                        foreach (var (idx, c) in constraints)
                        {
                            if (idx >= offset && idx < offset + w.Length)
                                winConstraints[idx - offset] = c;
                        }
                    }
                    sb.Append(PhonemizeWindow(model, w, winConstraints, speaker, targetSpeaker, exactMap, runOptions, cancellationToken));
                    offset += w.Length;
                }
                return sb.ToString();
            }, cancellationToken);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("RenikudPlus inference cancelled: ONNX Run terminated.", cancellationToken);
        }
    }

    public Task PreloadAsync(CancellationToken cancellationToken = default) =>
        _session.PreloadAsync(cancellationToken);

    public bool TryUnloadWhenIdle(Func<bool>? canUnload = null) =>
        _session.TryUnloadWhenIdle(canUnload);

    public void Dispose() => _session.Dispose();

    // -------------------------------------------------------- public helpers for testing

    public static string NormalizeGraphemes(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string s = GereshNormRx().Replace(text, "'");
        s = GershayimNormRx().Replace(s, "\"");
        return s;
    }

    public static bool IsNiqqudMark(char c) =>
        (c >= '\u0591' && c <= '\u05BD') ||
        c == '\u05BF' ||
        c == '\u05C1' ||
        c == '\u05C2' ||
        c == '\u05C4' ||
        c == '\u05C5' ||
        c == '\u05C7';

    public static bool IsHebrewLetter(char c) => c >= Alef && c <= Tav;

    public static string StripNiqqud(string nfdText)
    {
        if (string.IsNullOrEmpty(nfdText)) return string.Empty;
        var sb = new StringBuilder(nfdText.Length);
        foreach (char c in nfdText)
        {
            if (!IsNiqqudMark(c))
                sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Exact port of <c>renikud_onnx.parse_niqqud</c>: strips niqqud marks from an NFD string
    /// and returns per-letter consonant/vowel constraints including matres lectionis resolution.
    /// </summary>
    internal static (string BareText, Dictionary<int, NiqqudConstraint> Constraints) ParseNiqqud(string nfdText)
    {
        var bare = new StringBuilder(nfdText.Length);
        var letters = new List<(int BareIdx, char Letter, List<char> Marks)>();

        foreach (char ch in nfdText)
        {
            if (IsNiqqudMark(ch))
            {
                if (letters.Count > 0 && letters[^1].BareIdx == bare.Length - 1)
                    letters[^1].Marks.Add(ch);
                continue;
            }
            if (IsHebrewLetter(ch))
                letters.Add((bare.Length, ch, new List<char>(3)));
            bare.Append(ch);
        }

        string textBare = bare.ToString();
        var wordOf = new int[textBare.Length];
        var wordPointed = new HashSet<int>();
        int word = 0;
        for (int i = 0; i < textBare.Length; i++)
        {
            if (char.IsWhiteSpace(textBare[i])) word++;
            wordOf[i] = word;
        }
        foreach (var (idx, _, marks) in letters)
        {
            foreach (char m in marks)
            {
                if (PointVowels.ContainsKey(m))
                {
                    wordPointed.Add(wordOf[idx]);
                    break;
                }
            }
        }

        var cons = new Dictionary<int, string[]>();
        var vows = new Dictionary<int, string[]>();
        var mater = new List<(int RecIdx, string Quality)>();

        for (int r = 0; r < letters.Count; r++)
        {
            var (idx, letter, marks) = letters[r];
            var signs = new List<char>(marks.Count);
            bool dagesh = false;
            bool shinDot = false;
            bool sinDot = false;
            foreach (char m in marks)
            {
                if (PointVowels.ContainsKey(m)) signs.Add(m);
                if (m == PointDagesh) dagesh = true;
                else if (m == PointShinDot) shinDot = true;
                else if (m == PointSinDot) sinDot = true;
            }

            if (letter == 'ש')
            {
                if (shinDot) cons[idx] = ["ʃ"];
                else if (sinDot) cons[idx] = ["s"];
            }
            else if (letter == 'ה' && dagesh)
            {
                cons[idx] = ["h"];
            }
            else if (DageshHard.TryGetValue(letter, out string? hard))
            {
                if (dagesh) cons[idx] = [hard];
                else if (signs.Count > 0) cons[idx] = [DageshSoft[letter]];
            }

            if (letter == 'ו' && signs.Count == 0 && dagesh)
            {
                mater.Add((r, "u"));
                continue;
            }
            if (letter == 'ו' && signs.Count == 1 && PointVowels[signs[0]].Length == 1 && PointVowels[signs[0]][0] == "o")
            {
                mater.Add((r, "o"));
                continue;
            }
            if (signs.Count > 0)
            {
                var allowed = new HashSet<string>(PointVowels[signs[0]], StringComparer.Ordinal);
                for (int s = 1; s < signs.Count; s++)
                    allowed.IntersectWith(PointVowels[signs[s]]);
                if (allowed.Count > 0)
                {
                    var arr = allowed.ToArray();
                    Array.Sort(arr, StringComparer.Ordinal);
                    vows[idx] = arr;
                }
            }
        }

        // Unmarked letters inside a pointed word.
        for (int r = 0; r < letters.Count; r++)
        {
            var (idx, letter, marks) = letters[r];
            if (marks.Count > 0 || !wordPointed.Contains(wordOf[idx]))
                continue;
            bool hasPrev = r > 0;
            int prevIdx = hasPrev ? letters[r - 1].BareIdx : -1;
            bool sameWordNext = r + 1 < letters.Count && wordOf[letters[r + 1].BareIdx] == wordOf[idx];

            if (letter == 'ו')
            {
                cons[idx] = ["v", "w"];
            }
            else if (letter == 'י' && hasPrev && prevIdx == idx - 1
                     && vows.TryGetValue(prevIdx, out string[]? pv)
                     && pv.Length == 1 && (pv[0] == "i" || pv[0] == "e"))
            {
                cons[idx] = ["∅"];
                vows[idx] = ["∅"];
            }
            else if ((letter == 'א' || letter == 'ה') && !sameWordNext)
            {
                cons[idx] = ["∅"];
            }
        }

        foreach (var (r, quality) in mater)
        {
            int idx = letters[r].BareIdx;
            if (r > 0 && letters[r - 1].BareIdx == idx - 1 && !vows.ContainsKey(letters[r - 1].BareIdx))
            {
                vows[letters[r - 1].BareIdx] = [quality];
                vows[idx] = ["∅"];
            }
            else
            {
                vows[idx] = [quality];
            }
            cons[idx] = ["∅"];
        }

        var result = new Dictionary<int, NiqqudConstraint>();
        foreach (int k in cons.Keys)
            result[k] = new NiqqudConstraint(cons[k], vows.GetValueOrDefault(k));
        foreach (int k in vows.Keys)
        {
            if (!result.ContainsKey(k))
                result[k] = new NiqqudConstraint(null, vows[k]);
        }

        return (textBare, result);
    }

    /// <summary>Lossless window splitter matching <c>renikud_onnx.split_for_decode</c>.</summary>
    public static List<string> SplitForDecode(string text, int limit = SafeChunkChars)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        if (text.Length <= limit) return [text];

        var result = new List<string>();
        foreach (string sent in PackPieces(SplitAfter(text, SentenceEnds), limit))
        {
            if (sent.Length <= limit) { result.Add(sent); continue; }
            foreach (string clause in PackPieces(SplitAfter(sent, ClauseEnds), limit))
            {
                if (clause.Length <= limit) { result.Add(clause); continue; }
                foreach (string word in PackPieces(SplitWords(clause), limit))
                {
                    if (word.Length <= limit) { result.Add(word); continue; }
                    for (int i = 0; i < word.Length;)
                    {
                        int len = Math.Min(limit, word.Length - i);
                        if (i + len < word.Length && char.IsHighSurrogate(word[i + len - 1]))
                            len = Math.Max(1, len - 1);
                        result.Add(word.Substring(i, len));
                        i += len;
                    }
                }
            }
        }
        return result;
    }

    // -------------------------------------------------------- window inference

    [ThreadStatic]
    private static DecodeScratch? t_scratch;

    private sealed class DecodeScratch
    {
        public (int Start, int End)[] Offsets = [];
        public int[] ArgU = [];
        public int[] ArgS = [];
        public float[] BestU = [];
        public float[] BestS = [];
        public float[] Gain = [];
        public float[] CondC = [];
        public float[] CondV = [];
        public float[] BaseV = [];
        public float[] BaseS = [];
        public float[] LogC = [];
        public float[] TmpV = [];
        public float[] TmpS = [];
        public float[] EU = [];
        public float[] ES = [];
        public float[] SavedU = [];
        public float[] SavedS = [];
        public bool[] KeepC = [];
        public bool[] KeepV = [];
        public int[] CharToTok = [];
        public int[] ConsPreds = [];
        public int[] VowPreds = [];
        public readonly Dictionary<int, NiqqudConstraint> TokConstraints = new();
        public readonly HashSet<int> Stressed = new();

        public void PrepareWindow(int seqLen, int textLen, int numC, int numV, int numS)
        {
            EnsureCapacity(ref Offsets, seqLen);
            EnsureCapacity(ref ConsPreds, seqLen);
            EnsureCapacity(ref VowPreds, seqLen);
            EnsureCapacity(ref CharToTok, textLen);
            Array.Fill(CharToTok, -1, 0, textLen);
            Stressed.Clear();

            EnsureCapacity(ref ArgU, seqLen);
            EnsureCapacity(ref ArgS, seqLen);
            EnsureCapacity(ref BestU, seqLen);
            EnsureCapacity(ref BestS, seqLen);
            EnsureCapacity(ref Gain, seqLen);

            EnsureCapacity(ref CondC, numC);
            EnsureCapacity(ref CondV, numV);
            EnsureCapacity(ref BaseV, numV);
            EnsureCapacity(ref BaseS, numS);
            EnsureCapacity(ref LogC, numC);
            EnsureCapacity(ref TmpV, numV);
            EnsureCapacity(ref TmpS, numS);
            EnsureCapacity(ref KeepC, numC);
            EnsureCapacity(ref KeepV, numV);

            int cvCount = numC * numV;
            EnsureCapacity(ref EU, cvCount);
            EnsureCapacity(ref ES, cvCount);
            EnsureCapacity(ref SavedU, cvCount);
            EnsureCapacity(ref SavedS, cvCount);

            TokConstraints.Clear();
        }

        private static void EnsureCapacity<T>(ref T[] arr, int needed)
        {
            if (arr.Length < needed)
                arr = new T[needed];
        }
    }

    private static DecodeScratch GetScratch() => t_scratch ??= new DecodeScratch();

    private string PhonemizeWindow(
        LoadedModel model,
        string nfd,
        Dictionary<int, NiqqudConstraint>? constraints,
        int speaker,
        int targetSpeaker,
        bool? exactMap,
        RunOptions runOptions,
        CancellationToken cancellationToken)
    {
        ModelMetadataCache meta = model.Meta;
        // Caller guarantees input is already NFD (normalized once at Phonemize entry).
        int n = nfd.Length;
        int seqLen = n + 2;
        DecodeScratch scratch = GetScratch();
        scratch.PrepareWindow(seqLen, n, meta.NumConsonants, meta.NumVowels, meta.NumStress);

        long[] inputIds = ArrayPool<long>.Shared.Rent(seqLen);
        long[] attentionMask = ArrayPool<long>.Shared.Rent(seqLen);
        try
        {
            var offsets = scratch.Offsets;

            inputIds[0] = meta.ClsId;
            attentionMask[0] = 1;
            offsets[0] = (0, 0);

            var vocabLookup = meta.Vocab.GetAlternateLookup<ReadOnlySpan<char>>();
            for (int i = 0; i < n; i++)
            {
                inputIds[i + 1] = vocabLookup.TryGetValue(nfd.AsSpan(i, 1), out int id) ? id : meta.UnkId;
                attentionMask[i + 1] = 1;
                offsets[i + 1] = (i, i + 1);
            }

            inputIds[seqLen - 1] = meta.SepId;
            attentionMask[seqLen - 1] = 1;
            offsets[seqLen - 1] = (0, 0);

            var feeds = new List<NamedOnnxValue>(4)
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds.AsMemory(0, seqLen), [1, seqLen])),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask.AsMemory(0, seqLen), [1, seqLen])),
            };
            if (meta.SupportsGender)
            {
                feeds.Add(NamedOnnxValue.CreateFromTensor("speaker", new DenseTensor<long>(new long[] { speaker }, new[] { 1 })));
                feeds.Add(NamedOnnxValue.CreateFromTensor("target_speaker", new DenseTensor<long>(new long[] { targetSpeaker }, new[] { 1 })));
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var results = model.Session.Run(feeds, model.OutputNames, runOptions);
            cancellationToken.ThrowIfCancellationRequested();

            var consTensor = results[model.ConsonantIndex].AsTensor<float>();
            var vowTensor = results[model.VowelIndex].AsTensor<float>();
            var strTensor = results[model.StressIndex].AsTensor<float>();

            int numC = consTensor.Dimensions[2];
            int numV = vowTensor.Dimensions[2];
            int numS = strTensor.Dimensions[2];

            ReadOnlySpan<float> consLogits = GetSpan(consTensor);
            ReadOnlySpan<float> vowLogits = GetSpan(vowTensor);
            ReadOnlySpan<float> strLogits = GetSpan(strTensor);

            bool useExact = exactMap ?? meta.SupportsExactMap;
            if (constraints is not null && constraints.Count > 0 && !useExact)
                throw new InvalidOperationException("niqqud=\"use\" requires exact_map decoding.");
            if (useExact && !meta.SupportsExactMap)
                useExact = false;

            int[] consPreds = scratch.ConsPreds;
            int[] vowPreds = scratch.VowPreds;
            HashSet<int> stressed = scratch.Stressed;

            if (useExact)
            {
                ExactMap(
                    meta, scratch, offsets, nfd, seqLen, numC, numV, numS,
                    consLogits, vowLogits, strLogits, constraints);
            }
            else
            {
                for (int t = 0; t < seqLen; t++)
                {
                    consPreds[t] = ArgMax(consLogits.Slice(t * numC, numC));
                    vowPreds[t] = ArgMax(vowLogits.Slice(t * numV, numV));
                }
                BestStressPerWord(meta, scratch, offsets, seqLen, nfd, strLogits, numS, vowPreds);
            }

            var sb = new StringBuilder(n * 2);
            int prevEnd = 0;
            for (int tokIdx = 0; tokIdx < seqLen; tokIdx++)
            {
                var (start, end) = offsets[tokIdx];
                if (end - start != 1)
                {
                    if (end > start) prevEnd = end;
                    continue;
                }
                if (start > prevEnd)
                    sb.Append(nfd, prevEnd, start - prevEnd);

                char ch = nfd[start];
                prevEnd = end;

                if (!IsHebrewLetter(ch))
                {
                    if (ch != '\'' && ch != '"')
                        sb.Append(ch);
                    continue;
                }

                int cid = consPreds[tokIdx];
                if (meta.LetterConstraints.TryGetValue(ch, out int[]? allowed) && allowed.Length > 0
                    && Array.IndexOf(allowed, cid) < 0)
                {
                    int best = allowed[0];
                    float bestScore = consLogits[tokIdx * numC + best];
                    for (int a = 1; a < allowed.Length; a++)
                    {
                        float sc = consLogits[tokIdx * numC + allowed[a]];
                        if (sc > bestScore) { bestScore = sc; best = allowed[a]; }
                    }
                    cid = best;
                }

                string consonant = meta.ConsonantVocab.GetValueOrDefault(cid, "∅");
                string vowel = meta.VowelVocab.GetValueOrDefault(vowPreds[tokIdx], "∅");

                if (meta.GereshMap.TryGetValue(ch, out string? gCons) && end < nfd.Length && nfd[end] == '\'')
                    consonant = gCons;

                bool stress = stressed.Contains(tokIdx);
                bool wordFinal = end >= nfd.Length || !char.IsLetter(nfd[end]);

                if (ch == 'ח' && wordFinal && vowel == "a")
                {
                    if (stress) sb.Append(StressMark);
                    sb.Append("aχ");
                }
                else
                {
                    if (consonant != "∅") sb.Append(consonant);
                    if (stress && vowel != "∅") sb.Append(StressMark);
                    if (vowel != "∅") sb.Append(vowel);
                }
            }

            if (prevEnd < nfd.Length)
                sb.Append(nfd, prevEnd, nfd.Length - prevEnd);

            return sb.ToString();
        }
        finally
        {
            ArrayPool<long>.Shared.Return(inputIds);
            ArrayPool<long>.Shared.Return(attentionMask);
        }
    }

    private static void ExactMap(
        ModelMetadataCache meta,
        DecodeScratch scratch,
        (int Start, int End)[] offsets,
        string text,
        int seqLen,
        int numC,
        int numV,
        int numS,
        ReadOnlySpan<float> consLogits,
        ReadOnlySpan<float> vowLogits,
        ReadOnlySpan<float> strLogits,
        Dictionary<int, NiqqudConstraint>? constraints)
    {
        int[] argU = scratch.ArgU;
        int[] argS = scratch.ArgS;
        float[] bestU = scratch.BestU;
        float[] bestS = scratch.BestS;
        float[] gain = scratch.Gain;

        float[] condC = scratch.CondC;
        float[] condV = scratch.CondV;
        float[] baseV = scratch.BaseV;
        float[] baseS = scratch.BaseS;
        float[] logC = scratch.LogC;
        float[] tmpV = scratch.TmpV;
        float[] tmpS = scratch.TmpS;

        int[] charToTok = scratch.CharToTok;
        for (int t = 0; t < seqLen; t++)
        {
            var (start, end) = offsets[t];
            if (end - start == 1)
                charToTok[start] = t;
        }

        Dictionary<int, NiqqudConstraint>? tokConstraints = null;
        if (constraints is not null && constraints.Count > 0)
        {
            tokConstraints = scratch.TokConstraints;
            foreach (var (idx, c) in constraints)
            {
                if ((uint)idx < (uint)text.Length)
                {
                    int tok = charToTok[idx];
                    if (tok >= 0)
                        tokConstraints[tok] = c;
                }
            }
        }

        int cvCount = numC * numV;
        float[] eU = scratch.EU;
        float[] eS = scratch.ES;
        float[] savedU = scratch.SavedU;
        float[] savedS = scratch.SavedS;

        for (int t = 0; t < seqLen; t++)
        {
            ReadOnlySpan<float> cRow = consLogits.Slice(t * numC, numC);
            ReadOnlySpan<float> vRow = vowLogits.Slice(t * numV, numV);
            ReadOnlySpan<float> sRow = strLogits.Slice(t * numS, numS);

            if (meta.CondSoftmax)
            {
                Softmax(cRow, condC.AsSpan(0, numC));
                Softmax(vRow, condV.AsSpan(0, numV));
            }
            else
            {
                Array.Clear(condC, 0, numC);
                condC[ArgMax(cRow)] = 1f;
                Array.Clear(condV, 0, numV);
                condV[ArgMax(vRow)] = 1f;
            }

            // base_v = vowel_logits - cond_c @ wv_c
            for (int v = 0; v < numV; v++)
            {
                float dot = 0f;
                for (int c = 0; c < numC; c++)
                    dot += condC[c] * meta.WvC[c * numV + v];
                baseV[v] = vRow[v] - dot;
            }

            // base_s = stress_logits - cond_c @ ws_c - cond_v @ ws_v
            for (int s = 0; s < numS; s++)
            {
                float dot = 0f;
                for (int c = 0; c < numC; c++)
                    dot += condC[c] * meta.WsC[c * numS + s];
                for (int v = 0; v < numV; v++)
                    dot += condV[v] * meta.WsV[v * numS + s];
                baseS[s] = sRow[s] - dot;
            }

            LogSoftmax(cRow, logC.AsSpan(0, numC));

            bool isHeb = offsets[t].End - offsets[t].Start == 1 && IsHebrewLetter(text[offsets[t].Start]);
            int hebRow = isHeb ? (text[offsets[t].Start] - Alef) * numC : -1;

            for (int c = 0; c < numC; c++)
            {
                bool forbiddenC = hebRow >= 0 && meta.Forbidden[hebRow + c];
                if (forbiddenC)
                {
                    int rowBase = c * numV;
                    for (int v = 0; v < numV; v++)
                    {
                        eU[rowBase + v] = NegInf;
                        eS[rowBase + v] = NegInf;
                    }
                    continue;
                }

                // logv[c, :] = log_softmax(base_v + wv_c[c, :])
                int wvcBase = c * numV;
                for (int v = 0; v < numV; v++)
                    tmpV[v] = baseV[v] + meta.WvC[wvcBase + v];
                LogSoftmaxInPlace(tmpV.AsSpan(0, numV));

                int wscBase = c * numS;
                int rowOff = c * numV;
                if (numS == 2)
                {
                    float baseS0 = baseS[0] + meta.WsC[wscBase];
                    float baseS1 = baseS[1] + meta.WsC[wscBase + 1];
                    for (int v = 0; v < numV; v++)
                    {
                        int wsvBase = v * 2;
                        float a = baseS0 + meta.WsV[wsvBase];
                        float b = baseS1 + meta.WsV[wsvBase + 1];
                        float m = MathF.Max(a, b);
                        float logZ = m + MathF.Log(MathF.Exp(a - m) + MathF.Exp(b - m));
                        float s0 = a - logZ;
                        float s1 = b - logZ;

                        float baseE = logC[c] + tmpV[v];
                        eU[rowOff + v] = baseE + s0;
                        eS[rowOff + v] = v == 0 ? NegInf : (baseE + s1); // E[:, :, 0, 1] = NEG
                    }
                }
                else
                {
                    for (int v = 0; v < numV; v++)
                    {
                        int wsvBase = v * numS;
                        for (int s = 0; s < numS; s++)
                            tmpS[s] = baseS[s] + meta.WsC[wscBase + s] + meta.WsV[wsvBase + s];
                        LogSoftmaxInPlace(tmpS.AsSpan(0, numS));

                        float baseE = logC[c] + tmpV[v];
                        eU[rowOff + v] = baseE + tmpS[0];
                        eS[rowOff + v] = v == 0 ? NegInf : (baseE + tmpS[1]); // E[:, :, 0, 1] = NEG
                    }
                }
            }

            // Apply niqqud constraints with conflict rollback matching renikud_onnx lines 981-1003.
            if (tokConstraints is not null && tokConstraints.TryGetValue(t, out var constraint))
            {
                Array.Copy(eU, savedU, cvCount);
                Array.Copy(eS, savedS, cvCount);

                if (constraint.Consonants is not null)
                {
                    bool[] keepC = scratch.KeepC;
                    Array.Clear(keepC, 0, numC);
                    foreach (string cname in constraint.Consonants)
                        if (meta.ConsonantIds.TryGetValue(cname, out int cid) && cid >= 0 && cid < numC)
                            keepC[cid] = true;
                    for (int c = 0; c < numC; c++)
                    {
                        if (!keepC[c])
                        {
                            int rowOff = c * numV;
                            for (int v = 0; v < numV; v++) { eU[rowOff + v] = NegInf; eS[rowOff + v] = NegInf; }
                        }
                    }
                }

                if (constraint.Vowels is not null)
                {
                    bool[] keepV = scratch.KeepV;
                    Array.Clear(keepV, 0, numV);
                    foreach (string vname in constraint.Vowels)
                        if (meta.VowelIds.TryGetValue(vname, out int vid) && vid >= 0 && vid < numV)
                            keepV[vid] = true;
                    for (int c = 0; c < numC; c++)
                    {
                        int rowOff = c * numV;
                        for (int v = 0; v < numV; v++)
                        {
                            if (!keepV[v]) { eU[rowOff + v] = NegInf; eS[rowOff + v] = NegInf; }
                        }
                    }
                }

                float maxVal = NegInf;
                for (int i = 0; i < cvCount; i++)
                {
                    if (eU[i] > maxVal) maxVal = eU[i];
                    if (eS[i] > maxVal) maxVal = eS[i];
                }
                if (maxVal < NegInf / 2f)
                {
                    Array.Copy(savedU, eU, cvCount);
                    Array.Copy(savedS, eS, cvCount);
                }
            }

            int bUIdx = 0;
            float bUVal = eU[0];
            int bSIdx = 0;
            float bSVal = eS[0];
            for (int i = 1; i < cvCount; i++)
            {
                if (eU[i] > bUVal) { bUVal = eU[i]; bUIdx = i; }
                if (eS[i] > bSVal) { bSVal = eS[i]; bSIdx = i; }
            }
            argU[t] = bUIdx;
            argS[t] = bSIdx;
            bestU[t] = bUVal;
            bestS[t] = bSVal;
            gain[t] = bSVal - bUVal;
        }

        HashSet<int> stressed = scratch.Stressed;
        foreach (ValueMatch m in NonWhitespaceRx().EnumerateMatches(text))
        {
            int bestTok = -1;
            float bestGain = float.NegativeInfinity;
            int end = m.Index + m.Length;
            for (int i = m.Index; i < end; i++)
            {
                int tok = charToTok[i];
                if (tok >= 0 && IsHebrewLetter(text[i]) && bestS[tok] > NegInf / 2f)
                {
                    if (gain[tok] > bestGain)
                    {
                        bestGain = gain[tok];
                        bestTok = tok;
                    }
                }
            }
            if (bestTok >= 0)
                stressed.Add(bestTok);
        }

        int[] consPreds = scratch.ConsPreds;
        int[] vowPreds = scratch.VowPreds;
        for (int t = 0; t < seqLen; t++)
        {
            int flat = stressed.Contains(t) ? argS[t] : argU[t];
            consPreds[t] = flat / numV;
            vowPreds[t] = flat % numV;
        }
    }

    private static void BestStressPerWord(
        ModelMetadataCache meta,
        DecodeScratch scratch,
        (int Start, int End)[] offsets,
        int seqLen,
        string text,
        ReadOnlySpan<float> stressLogits,
        int numS,
        int[] vowelPreds)
    {
        int[] charToTok = scratch.CharToTok;
        for (int t = 0; t < seqLen; t++)
        {
            if (offsets[t].End - offsets[t].Start == 1)
                charToTok[offsets[t].Start] = t;
        }

        HashSet<int> stressed = scratch.Stressed;
        foreach (ValueMatch m in NonWhitespaceRx().EnumerateMatches(text))
        {
            int bestTok = -1;
            float bestMargin = float.NegativeInfinity;
            int end = m.Index + m.Length;
            for (int i = m.Index; i < end; i++)
            {
                int tok = charToTok[i];
                if (tok < 0) continue;
                if (meta.VowelVocab.GetValueOrDefault(vowelPreds[tok], "∅") == "∅") continue;
                float margin = stressLogits[tok * numS + 1] - stressLogits[tok * numS];
                if (margin > bestMargin) { bestMargin = margin; bestTok = tok; }
            }
            if (bestTok >= 0)
                stressed.Add(bestTok);
        }
    }

    // -------------------------------------------------------- session loading & metadata

    private LoadedModel CreateLoadedModel(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(_modelPath))
            throw new FileNotFoundException(
                $"RenikudPlus Hebrew G2P model not found at '{_modelPath}'. " +
                "Download the BlueTTS Hebrew pack from the Voices tab first.",
                _modelPath);

        var sessionConfig = new OrtSessionConfig(
            Provider: _provider,
            DeviceId: 0,
            IntraOpThreads: _intraOpThreads,
            InterOpThreads: _interOpThreads,
            EnableOptCache: _enableOptCache,
            OptCacheDir: _optCacheDir,
            CacheOwnerTag: "bluetts-renikud",
            MaxOptCacheBytes: _maxOptCacheBytes,
            GraphOptimizationLevel: _graphOptimizationLevel);

        var createdSession = OrtSessionFactory.Create(_modelPath, sessionConfig, out _);
        return new LoadedModel(createdSession);
    }

    private static ModelMetadataCache ParseMetadata(InferenceSession session)
    {
        IReadOnlyDictionary<string, string> custom = session.ModelMetadata.CustomMetadataMap;
        string Require(string key) =>
            custom.TryGetValue(key, out string? v) && !string.IsNullOrEmpty(v)
                ? v
                : throw new InvalidDataException($"RenikudPlus ONNX metadata missing required key '{key}'.");

        var rawVocab = JsonSerializer.Deserialize<Dictionary<string, int>>(Require("vocab"))
            ?? throw new InvalidDataException("RenikudPlus vocab metadata is null.");
        var vocab = new Dictionary<string, int>(rawVocab, StringComparer.Ordinal);

        var consRaw = JsonSerializer.Deserialize<Dictionary<string, string>>(Require("consonant_vocab"))
            ?? throw new InvalidDataException("RenikudPlus consonant_vocab metadata is null.");
        var vowRaw = JsonSerializer.Deserialize<Dictionary<string, string>>(Require("vowel_vocab"))
            ?? throw new InvalidDataException("RenikudPlus vowel_vocab metadata is null.");

        var consVocab = new Dictionary<int, string>(consRaw.Count);
        var consIds = new Dictionary<string, int>(consRaw.Count, StringComparer.Ordinal);
        foreach (var (k, v) in consRaw)
        {
            int id = int.Parse(k, CultureInfo.InvariantCulture);
            consVocab[id] = v;
            consIds[v] = id;
        }

        var vowVocab = new Dictionary<int, string>(vowRaw.Count);
        var vowIds = new Dictionary<string, int>(vowRaw.Count, StringComparer.Ordinal);
        foreach (var (k, v) in vowRaw)
        {
            int id = int.Parse(k, CultureInfo.InvariantCulture);
            vowVocab[id] = v;
            vowIds[v] = id;
        }

        int clsId = int.Parse(Require("cls_token_id"), CultureInfo.InvariantCulture);
        int sepId = int.Parse(Require("sep_token_id"), CultureInfo.InvariantCulture);
        int unkId = vocab.GetValueOrDefault("[UNK]", 0);

        var constraintsRaw = JsonSerializer.Deserialize<Dictionary<string, int[]>>(Require("letter_consonant_constraints"))
            ?? new Dictionary<string, int[]>();
        var letterConstraints = new Dictionary<char, int[]>(constraintsRaw.Count);
        foreach (var (k, arr) in constraintsRaw)
        {
            if (k.Length == 1) letterConstraints[k[0]] = arr;
        }

        var gereshMap = new Dictionary<char, string>();
        if (custom.TryGetValue("geresh_map", out string? gJson) && !string.IsNullOrWhiteSpace(gJson))
        {
            var gRaw = JsonSerializer.Deserialize<Dictionary<string, string>>(gJson);
            if (gRaw is not null)
            {
                foreach (var (k, v) in gRaw)
                    if (k.Length == 1) gereshMap[k[0]] = v;
            }
        }

        bool supportsGender = session.InputMetadata.ContainsKey("speaker")
                              && session.InputMetadata.ContainsKey("target_speaker");

        bool hasExact = custom.ContainsKey("vowel_cond_consonant")
                        && custom.ContainsKey("stress_cond_consonant")
                        && custom.ContainsKey("stress_cond_vowel");

        float[] wvC = [], wsC = [], wsV = [];
        bool[] forbidden = [];
        int numC = consVocab.Count, numV = vowVocab.Count, numS = 2;
        bool condSoftmax = true;

        if (hasExact)
        {
            float[][] wvC2d = JsonSerializer.Deserialize<float[][]>(custom["vowel_cond_consonant"])!;
            float[][] wsC2d = JsonSerializer.Deserialize<float[][]>(custom["stress_cond_consonant"])!;
            float[][] wsV2d = JsonSerializer.Deserialize<float[][]>(custom["stress_cond_vowel"])!;

            numC = wvC2d.Length;
            numV = wvC2d[0].Length;
            numS = wsC2d[0].Length;

            wvC = Flatten(wvC2d, numC, numV);
            wsC = Flatten(wsC2d, numC, numS);
            wsV = Flatten(wsV2d, numV, numS);

            condSoftmax = !custom.TryGetValue("cascade_cond", out string? mode)
                          || string.Equals(mode, "softmax", StringComparison.OrdinalIgnoreCase);

            int numLetters = Tav - Alef + 1;
            forbidden = new bool[numLetters * numC];
            Array.Fill(forbidden, true);
            foreach (var (letter, allowed) in letterConstraints)
            {
                if (!IsHebrewLetter(letter)) continue;
                int row = (letter - Alef) * numC;
                foreach (int cid in allowed)
                {
                    if (cid >= 0 && cid < numC)
                        forbidden[row + cid] = false;
                }
            }
        }

        return new ModelMetadataCache
        {
            Vocab = vocab,
            UnkId = unkId,
            ClsId = clsId,
            SepId = sepId,
            ConsonantVocab = consVocab,
            VowelVocab = vowVocab,
            ConsonantIds = consIds,
            VowelIds = vowIds,
            LetterConstraints = letterConstraints,
            GereshMap = gereshMap,
            SupportsGender = supportsGender,
            SupportsExactMap = hasExact,
            CondSoftmax = condSoftmax,
            NumConsonants = numC,
            NumVowels = numV,
            NumStress = numS,
            WvC = wvC,
            WsC = wsC,
            WsV = wsV,
            Forbidden = forbidden,
        };
    }

    private static float[] Flatten(float[][] jagged, int rows, int cols)
    {
        var flat = new float[rows * cols];
        for (int r = 0; r < rows; r++)
            Array.Copy(jagged[r], 0, flat, r * cols, cols);
        return flat;
    }

    private static ReadOnlySpan<float> GetSpan(Tensor<float> tensor) =>
        tensor is DenseTensor<float> dense ? dense.Buffer.Span : tensor.ToArray();

    private static int ArgMax(ReadOnlySpan<float> span)
    {
        int best = 0;
        float bestVal = span[0];
        for (int i = 1; i < span.Length; i++)
        {
            if (span[i] > bestVal) { bestVal = span[i]; best = i; }
        }
        return best;
    }

    private static void Softmax(ReadOnlySpan<float> x, Span<float> dest)
    {
        float max = x[0];
        for (int i = 1; i < x.Length; i++)
            if (x[i] > max) max = x[i];
        float sum = 0f;
        for (int i = 0; i < x.Length; i++)
        {
            float e = MathF.Exp(x[i] - max);
            dest[i] = e;
            sum += e;
        }
        float inv = 1f / sum;
        for (int i = 0; i < x.Length; i++)
            dest[i] *= inv;
    }

    private static void LogSoftmax(ReadOnlySpan<float> x, Span<float> dest)
    {
        float max = x[0];
        for (int i = 1; i < x.Length; i++)
            if (x[i] > max) max = x[i];
        float sum = 0f;
        for (int i = 0; i < x.Length; i++)
            sum += MathF.Exp(x[i] - max);
        float logSum = MathF.Log(sum);
        for (int i = 0; i < x.Length; i++)
            dest[i] = (x[i] - max) - logSum;
    }

    private static void LogSoftmaxInPlace(Span<float> x)
    {
        float max = x[0];
        for (int i = 1; i < x.Length; i++)
            if (x[i] > max) max = x[i];
        float sum = 0f;
        for (int i = 0; i < x.Length; i++)
            sum += MathF.Exp(x[i] - max);
        float logSum = MathF.Log(sum);
        for (int i = 0; i < x.Length; i++)
            x[i] = (x[i] - max) - logSum;
    }

    private static List<string> SplitAfter(string text, string terminators)
    {
        var pieces = new List<string>();
        int start = 0, i = 0, n = text.Length;
        while (i < n)
        {
            if (terminators.IndexOf(text[i]) >= 0)
            {
                int j = i + 1;
                while (j < n && terminators.IndexOf(text[j]) >= 0) j++;
                while (j < n && char.IsWhiteSpace(text[j])) j++;
                pieces.Add(text[start..j]);
                start = i = j;
            }
            else i++;
        }
        if (start < n) pieces.Add(text[start..]);
        return pieces;
    }

    private static List<string> SplitWords(string text)
    {
        var pieces = new List<string>();
        int start = 0, i = 0, n = text.Length;
        while (i < n)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                int j = i;
                while (j < n && char.IsWhiteSpace(text[j])) j++;
                pieces.Add(text[start..j]);
                start = i = j;
            }
            else i++;
        }
        if (start < n) pieces.Add(text[start..]);
        return pieces;
    }

    private static List<string> PackPieces(List<string> pieces, int limit)
    {
        var outList = new List<string>();
        var cur = new StringBuilder();
        foreach (string piece in pieces)
        {
            if (cur.Length > 0 && cur.Length + piece.Length > limit)
            {
                outList.Add(cur.ToString());
                cur.Clear();
            }
            cur.Append(piece);
        }
        if (cur.Length > 0) outList.Add(cur.ToString());
        return outList;
    }
}
