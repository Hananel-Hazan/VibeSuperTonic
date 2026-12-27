using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Onnx.Shared.Piper;

/// <summary>
/// Pure-C# Hebrew diacritizer + IPA phonemizer implementing <see cref="IPhonemizer"/>
/// on top of <c>phonikud-1.0.int8.onnx</c> (MIT) and <see cref="WordPieceTokenizer"/>,
/// with zero <c>espeak-ng</c> dependency.
///
/// <para><b>Shared across Linux and Windows:</b> lives in
/// <c>VibeSuperTonic.Onnx.Shared</c> so both Linux (<c>Onnx.Ort</c>) and Windows
/// (<c>Engine</c> under <c>#if ORT_DIRECTML</c>) compile the exact same
/// implementation.</para>
///
/// <para><b>Lazy &amp; unloadable:</b> construction performs no I/O and loads no
/// ONNX weights (0 MB startup RSS). The ~294 MB INT8 model loads lazily on first
/// Hebrew utterance outside the state lock (serialized via a per-instance
/// <see cref="SemaphoreSlim"/>), is guarded by <see cref="OrtDrainGate"/> against
/// native use-after-free, and can be cleanly unloaded and reloaded on demand via
/// <see cref="TryUnloadWhenIdle"/> for LRU RAM budgeting and idle-unload sweeps.</para>
/// </summary>
public sealed class PhonikudPhonemizer : IPhonemizer, IDisposable
{
    public const int MaxContextLength = 2046; // 2048 - 2 for [CLS] and [SEP]
    public const int DefaultEstimatedRamMb = PhonikudAssets.DefaultEstimatedRamMb;

    private const string MatLectToken = "<MAT_LECT>";
    private const string StressChar = "\u05AB";    // Ole
    private const string VocalShvaChar = "\u05BD"; // Meteg
    private const string PrefixChar = "|";

    private static readonly string[] NikudClasses =
    [
        "",
        MatLectToken,
        "\u05BC",
        "\u05B0",
        "\u05B1",
        "\u05B2",
        "\u05B3",
        "\u05B4",
        "\u05B5",
        "\u05B6",
        "\u05B7",
        "\u05B8",
        "\u05B9",
        "\u05BA",
        "\u05BB",
        "\u05BC\u05B0",
        "\u05BC\u05B1",
        "\u05BC\u05B2",
        "\u05BC\u05B3",
        "\u05BC\u05B4",
        "\u05BC\u05B5",
        "\u05BC\u05B6",
        "\u05BC\u05B7",
        "\u05BC\u05B8",
        "\u05BC\u05B9",
        "\u05BC\u05BA",
        "\u05BC\u05BB",
        "\u05C7",
        "\u05BC\u05C7",
    ];

    private static readonly string[] ShinClasses = ["\u05C1", "\u05C2"]; // shin, sin

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly Regex NikudStripRx = new(
        "[\u0590-\u05C7|]", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private static readonly Regex ChunkSplitRx = new(
        @"(\.|\n)", RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);

    private sealed class SessionHolder : IDisposable
    {
        private readonly OrtDrainGate _drain = new();
        private InferenceSession? _session;
        private int _inFlight;

        public string[] OutputNames { get; }
        public int NikudIndex { get; }
        public int ShinIndex { get; }
        public int AdditionalIndex { get; }
        public bool HasInFlightCalls => Volatile.Read(ref _inFlight) > 0;
        public int NativeDisposals => _drain.NativeDisposals;

        public SessionHolder(InferenceSession session, TimeSpan drainTimeout)
        {
            _session = session;
            _drain.DrainTimeout = drainTimeout;
            OutputNames = session.OutputMetadata.Keys.ToArray();
            NikudIndex = Array.IndexOf(OutputNames, "nikud_logits");
            ShinIndex = Array.IndexOf(OutputNames, "shin_logits");
            AdditionalIndex = Array.IndexOf(OutputNames, "additional_logits");

            if (NikudIndex < 0 || ShinIndex < 0 || AdditionalIndex < 0)
            {
                session.Dispose();
                throw new InvalidDataException(
                    $"Phonikud ONNX model is missing expected outputs (nikud_logits, shin_logits, additional_logits); " +
                    $"found: [{string.Join(", ", OutputNames)}].");
            }
        }

        public bool TryAcquire(out InferenceSession session)
        {
            lock (_drain.SyncRoot)
            {
                if (_drain.IsDisposedLocked || _session is null)
                {
                    session = null!;
                    return false;
                }
            }

            try
            {
                session = _drain.AcquireForCall(this, () =>
                {
                    if (_session is null)
                        throw new ObjectDisposedException(nameof(SessionHolder));
                    Interlocked.Increment(ref _inFlight);
                    return _session;
                });
                return true;
            }
            catch (ObjectDisposedException)
            {
                session = null!;
                return false;
            }
        }

        public void Release()
        {
            Interlocked.Decrement(ref _inFlight);
            _drain.ReleaseAfterCall();
        }

        public void Dispose() =>
            _drain.Dispose(_ =>
            {
                InferenceSession? s = _session;
                _session = null;
                return s is null ? null : s.Dispose;
            });
    }

    private readonly string _modelPath;
    private readonly string _tokenizerPath;
    private readonly string _provider;
    private readonly int _intraOpThreads;
    private readonly int _interOpThreads;
    private readonly string? _optCacheDir;
    private readonly bool _enableOptCache;
    private readonly long _maxOptCacheBytes;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private SessionHolder? _holder;
    private WordPieceTokenizer? _tokenizer;
    private bool _disposed;
    private int _nativeDisposals;
    private int _loadCount;

    internal TimeSpan DrainTimeout { get; set; } = OrtDrainGate.DefaultDrainTimeout;
    internal Action? BeforeRunForTest { get; set; }
    internal int NativeDisposals => Volatile.Read(ref _nativeDisposals) + (_holder?.NativeDisposals ?? 0);
    internal int LoadCount => Volatile.Read(ref _loadCount);

    /// <summary>
    /// True when the ONNX diacritizer session is currently resident in memory.
    /// Lock-free volatile read so callers holding their own lock (e.g. <c>EngineRegistry._gate</c>)
    /// never invert lock order with <see cref="TryUnloadWhenIdle(Func{bool}?)"/>.
    /// </summary>
    public bool IsLoaded => !Volatile.Read(ref _disposed) && Volatile.Read(ref _holder) is not null;

    /// <summary>Estimated resident RAM in MiB (<see cref="DefaultEstimatedRamMb"/> when loaded, 0 when unloaded).</summary>
    public int ResidentRamMb => IsLoaded ? DefaultEstimatedRamMb : 0;

    /// <summary>
    /// Create a lazy-loaded Phonikud phonemizer pointing at <paramref name="modelPath"/> and <paramref name="tokenizerPath"/>.
    /// <paramref name="enableOptCache"/> defaults to <c>false</c> because direct
    /// <see cref="GraphOptimizationLevel.ORT_ENABLE_BASIC"/> loads in ~420 ms vs ~330 ms
    /// cached while avoiding a 293 MiB duplicate inside <c>models/.optcache/</c>.
    /// </summary>
    public PhonikudPhonemizer(
        string modelPath,
        string tokenizerPath,
        string provider = ExecutionProviders.Cpu,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        string? optCacheDir = null,
        bool enableOptCache = false,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenizerPath);
        if (!OrtProviders.IsSupported(provider))
            throw new ArgumentException($"Unknown execution provider '{provider}'.", nameof(provider));

        _modelPath = modelPath;
        _tokenizerPath = tokenizerPath;
        _provider = provider;
        _intraOpThreads = Math.Max(0, intraOpThreads);
        _interOpThreads = Math.Max(0, interOpThreads);
        _optCacheDir = optCacheDir;
        _enableOptCache = enableOptCache;
        _maxOptCacheBytes = maxOptCacheBytes;
    }

    /// <summary>Create a lazy-loaded Phonikud phonemizer from a standard VibeSuperTonic <c>models/</c> root.</summary>
    public static PhonikudPhonemizer FromModelsRoot(
        string modelsRoot,
        string provider = ExecutionProviders.Cpu,
        int intraOpThreads = 0,
        int interOpThreads = 1,
        string? optCacheDir = null,
        bool enableOptCache = false,
        long maxOptCacheBytes = OptCacheManager.DefaultMaxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        return new PhonikudPhonemizer(
            PhonikudAssets.ModelPathFor(modelsRoot),
            PhonikudAssets.TokenizerPathFor(modelsRoot),
            provider,
            intraOpThreads,
            interOpThreads,
            optCacheDir ?? OptCacheManager.CacheDirectoryFor(modelsRoot),
            enableOptCache,
            maxOptCacheBytes);
    }

    /// <inheritdoc/>
    public IReadOnlyList<IReadOnlyList<string>> Phonemize(string voice, string text) =>
        Phonemize(voice, text, CancellationToken.None);

    /// <summary>
    /// Warm the Phonikud ONNX diacritizer session and WordPiece tokenizer on a worker thread
    /// so the first Hebrew utterance does not pay the ~700 ms cold load stall.
    /// </summary>
    public Task PreloadAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (holder, _, _) = AcquireSessionAndTokenizer(cancellationToken);
            holder.Release();
        }, cancellationToken);

    /// <summary>
    /// Diacritize unpointed Hebrew text with Phonikud ONNX and convert to Piper
    /// IPA phoneme symbol lists grouped by sentence.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<string>> Phonemize(
        string voice, string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<IReadOnlyList<string>>();

        string ipa = PhonemizeToString(text, cancellationToken);
        return PhonikudG2p.ToSentenceSymbols(ipa);
    }

    /// <summary>
    /// Full end-to-end Hebrew G2P returning a single IPA string matching Python
    /// <c>phonikud.phonemize(phonikud_onnx.add_diacritics(text))</c>.
    /// </summary>
    public string PhonemizeToString(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(text)) return "";

        string vocalized = AddDiacritics(text, markMatresLectionis: null, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return PhonikudG2p.Phonemize(vocalized);
    }

    /// <summary>
    /// Add Hebrew diacritics and Phonikud phonetic marks (stress, vocal shva,
    /// prefix boundary) to <paramref name="text"/>, matching
    /// <c>phonikud_onnx.Phonikud.add_diacritics()</c>.
    /// </summary>
    public string AddDiacritics(
        string text,
        string? markMatresLectionis = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(text)) return "";

        var chunks = PrepareChunks(text);
        if (chunks.Count == 1)
            return PredictSingleChunk(chunks[0], markMatresLectionis, cancellationToken);

        var sb = new StringBuilder(text.Length * 2);
        foreach (string chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sb.Append(PredictSingleChunk(chunk, markMatresLectionis, cancellationToken));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Split text into chunks of at most <see cref="MaxContextLength"/> (2046)
    /// characters, matching <c>Phonikud.prepare_chunks()</c>.
    /// </summary>
    public static IReadOnlyList<string> PrepareChunks(string text)
    {
        if (text.Length <= MaxContextLength)
            return [text];

        string[] parts = ChunkSplitRx.Split(text);
        var chunks = new List<string>();
        var buf = new StringBuilder();

        foreach (string part in parts)
        {
            if (buf.Length + part.Length <= MaxContextLength)
            {
                buf.Append(part);
            }
            else
            {
                if (buf.Length > 0)
                {
                    chunks.Add(buf.ToString());
                    buf.Clear();
                }
                buf.Append(part);
            }
        }
        if (buf.Length > 0)
            chunks.Add(buf.ToString());

        var result = new List<string>(chunks.Count);
        foreach (string chunk in chunks)
        {
            if (chunk.Length <= MaxContextLength)
            {
                result.Add(chunk);
            }
            else
            {
                int i = 0;
                while (i < chunk.Length)
                {
                    int take = Math.Min(MaxContextLength, chunk.Length - i);
                    int end = i + take;
                    if (end < chunk.Length)
                    {
                        // Never split a UTF-16 surrogate pair across chunk boundaries.
                        if (char.IsHighSurrogate(chunk[end - 1]) && char.IsLowSurrogate(chunk[end]))
                            end--;

                        // Keep combining marks (e.g. Hebrew niqqud) attached to their base character.
                        if (end > i && end < chunk.Length && IsCombiningMark(chunk[end]))
                        {
                            int cut = end;
                            while (cut > i && IsCombiningMark(chunk[cut - 1]))
                                cut--;
                            if (cut > i)
                            {
                                int baseStart = cut - 1;
                                if (baseStart > i
                                    && char.IsLowSurrogate(chunk[baseStart])
                                    && char.IsHighSurrogate(chunk[baseStart - 1]))
                                {
                                    baseStart--;
                                }
                                if (baseStart > i)
                                    end = baseStart;
                            }
                        }

                        // Guarantee forward progress on pathological >2046-mark sequences.
                        if (end <= i)
                            end = i + take;
                    }

                    result.Add(chunk.Substring(i, end - i));
                    i = end;
                }
            }
        }
        return result;
    }

    private static bool IsCombiningMark(char c) =>
        CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;

    /// <summary>
    /// Release the resident ONNX session when idle (no in-flight inference calls).
    /// Safe to call repeatedly; the next Hebrew utterance reloads the session lazily.
    /// </summary>
    /// <returns>True when a resident session was unloaded; false if already unloaded or busy.</returns>
    public bool TryUnloadWhenIdle() => TryUnloadWhenIdle(canUnload: null);

    /// <summary>
    /// Release the resident ONNX session when idle, re-checking an optional caller guard
    /// <paramref name="canUnload"/> inside the phonemizer gate before detaching the session
    /// so a concurrent pin or activity in <c>EngineRegistry</c> atomically aborts the unload.
    /// </summary>
    public bool TryUnloadWhenIdle(Func<bool>? canUnload)
    {
        SessionHolder? detached;
        lock (_gate)
        {
            if (_disposed || _holder is null || _holder.HasInFlightCalls)
                return false;
            if (canUnload is not null && !canUnload())
                return false;
            detached = _holder;
            Volatile.Write(ref _holder, null);
        }

        detached.Dispose();
        Interlocked.Add(ref _nativeDisposals, detached.NativeDisposals);
        return true;
    }

    public void Dispose()
    {
        SessionHolder? detached;
        lock (_gate)
        {
            if (_disposed) return;
            Volatile.Write(ref _disposed, true);
            detached = _holder;
            Volatile.Write(ref _holder, null);
            _tokenizer = null;
        }

        if (detached is not null)
        {
            detached.Dispose();
            Interlocked.Add(ref _nativeDisposals, detached.NativeDisposals);
        }
    }

    private string PredictSingleChunk(string rawChunk, string? markMatresLectionis, CancellationToken cancellationToken)
    {
        string sentence = NikudStripRx.Replace(rawChunk, "");
        if (sentence.Length == 0) return "";

        var (holder, session, tokenizer) = AcquireSessionAndTokenizer(cancellationToken);
        try
        {
            var (runOptions, registration) = OrtDrainGate.CreateRunOptions(cancellationToken);
            using var _1 = runOptions;
            using var _2 = registration;

            return PredictSentenceWithSession(
                holder, session, tokenizer, sentence, markMatresLectionis, runOptions, cancellationToken);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("Phonikud inference cancelled: ONNX Run terminated.", cancellationToken);
        }
        finally
        {
            holder.Release();
        }
    }

    private string PredictSentenceWithSession(
        SessionHolder holder,
        InferenceSession session,
        WordPieceTokenizer tokenizer,
        string sentence,
        string? markMatresLectionis,
        RunOptions runOptions,
        CancellationToken cancellationToken)
    {
        const int maxSequenceTokens = MaxContextLength + 2; // 2048 including [CLS] and [SEP]
        cancellationToken.ThrowIfCancellationRequested();
        var tokens = tokenizer.EncodeWithOffsets(sentence, addSpecialTokens: true);
        int seqLen = tokens.Count;
        if (seqLen == 0) return sentence;

        // NFKC compatibility expansion (e.g. ligatures like U+FB01 'ﬁ' -> "fi" or U+FDFA)
        // can expand a <=2046 UTF-16 chunk past BERT's 2048-token position embedding table.
        // Sub-chunk cleanly on a safe UTF-16 boundary so ONNX Run never overflows Gather bounds.
        if (seqLen > maxSequenceTokens)
        {
            if (sentence.Length <= 1)
                return sentence;

            int mid = sentence.Length / 2;
            if (mid > 0 && mid < sentence.Length
                && char.IsHighSurrogate(sentence[mid - 1])
                && char.IsLowSurrogate(sentence[mid]))
            {
                mid = mid > 1 ? mid - 1 : mid + 1;
            }
            if (mid <= 0 || mid >= sentence.Length)
                return sentence;

            string left = PredictSentenceWithSession(
                holder, session, tokenizer, sentence[..mid], markMatresLectionis, runOptions, cancellationToken);
            string right = PredictSentenceWithSession(
                holder, session, tokenizer, sentence[mid..], markMatresLectionis, runOptions, cancellationToken);
            return left + right;
        }

        BeforeRunForTest?.Invoke();

        var inputIds = new long[seqLen];
        var attentionMask = new long[seqLen];
        var tokenTypeIds = new long[seqLen];
        for (int i = 0; i < seqLen; i++)
        {
            inputIds[i] = tokens[i].Id;
            attentionMask[i] = 1;
            tokenTypeIds[i] = 0;
        }

        var inputs = new List<NamedOnnxValue>(3)
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, [1, seqLen])),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask, [1, seqLen])),
            NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(tokenTypeIds, [1, seqLen])),
        };

        cancellationToken.ThrowIfCancellationRequested();
        using var results = session.Run(inputs, holder.OutputNames, runOptions);
        cancellationToken.ThrowIfCancellationRequested();

        ReadOnlySpan<float> nikudLogits = GetTensorSpan(results[holder.NikudIndex]);
        ReadOnlySpan<float> shinLogits = GetTensorSpan(results[holder.ShinIndex]);
        ReadOnlySpan<float> addLogits = GetTensorSpan(results[holder.AdditionalIndex]);

        int nikudClasses = NikudClasses.Length; // 29
        int shinClasses = ShinClasses.Length;   // 2
        const int addClasses = 3;

        var sb = new StringBuilder(sentence.Length * 3);
        int prevIndex = 0;

        for (int idx = 0; idx < seqLen; idx++)
        {
            var tok = tokens[idx];
            if (tok.Start < 0 || tok.End < tok.Start || tok.Start < prevIndex)
                continue;

            if (tok.Start > prevIndex)
            {
                sb.Append(sentence, prevIndex, tok.Start - prevIndex);
                prevIndex = tok.Start;
            }

            if (tok.End - tok.Start != 1)
            {
                sb.Append(sentence, tok.Start, tok.End - tok.Start);
                prevIndex = tok.End;
                continue;
            }

            char ch = sentence[tok.Start];
            prevIndex = tok.End;

            if (ch < 'א' || ch > 'ת')
            {
                sb.Append(ch);
                continue;
            }

            int nikudPred = ArgMax(nikudLogits.Slice(idx * nikudClasses, nikudClasses));
            int shinPred = ArgMax(shinLogits.Slice(idx * shinClasses, shinClasses));

            string nikud = NikudClasses[nikudPred];
            string shin = ch == 'ש' ? ShinClasses[shinPred] : "";

            if (nikud == MatLectToken)
            {
                if (ch is not ('א' or 'ו' or 'י'))
                {
                    nikud = "";
                }
                else if (markMatresLectionis is not null)
                {
                    nikud = markMatresLectionis;
                }
                else
                {
                    sb.Append(ch);
                    continue;
                }
            }

            int addBase = idx * addClasses;
            bool hasStress = addLogits[addBase] > 0f;
            bool hasVocalShva = addLogits[addBase + 1] > 0f;
            bool hasPrefix = addLogits[addBase + 2] > 0f;

            sb.Append(ch);
            if (shin.Length > 0) sb.Append(shin);
            if (nikud.Length > 0) sb.Append(nikud);
            if (hasStress) sb.Append(StressChar);
            if (hasVocalShva) sb.Append(VocalShvaChar);
            if (hasPrefix) sb.Append(PrefixChar);
        }

        if (prevIndex < sentence.Length)
            sb.Append(sentence, prevIndex, sentence.Length - prevIndex);

        return sb.ToString();
    }

    private (SessionHolder Holder, InferenceSession Session, WordPieceTokenizer Tokenizer) AcquireSessionAndTokenizer(
        CancellationToken cancellationToken)
    {
        // Fast path: already loaded.
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_holder is not null && _tokenizer is not null && _holder.TryAcquire(out var fastSession))
                return (_holder, fastSession, _tokenizer);
        }

        // Slow path: load tokenizer & ONNX session OUTSIDE _gate, deduplicated by _loadGate.
        _loadGate.Wait(cancellationToken);
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_holder is not null && _tokenizer is not null && _holder.TryAcquire(out var racedSession))
                    return (_holder, racedSession, _tokenizer);
            }

            if (!File.Exists(_modelPath))
                throw new FileNotFoundException(
                    $"Phonikud Hebrew diacritizer model not found at '{_modelPath}'. " +
                    "Reinstall or repair the Hebrew Phonikud voice from the Voices tab.",
                    _modelPath);

            if (!File.Exists(_tokenizerPath))
                throw new FileNotFoundException(
                    $"Phonikud tokenizer not found at '{_tokenizerPath}'. " +
                    "Reinstall or repair the Hebrew Phonikud voice from the Voices tab.",
                    _tokenizerPath);

            WordPieceTokenizer? tokenizer;
            lock (_gate) tokenizer = _tokenizer;
            tokenizer ??= WordPieceTokenizer.LoadTokenizerJson(_tokenizerPath);

            // ORT_ENABLE_BASIC avoids an ORT 1.22.1/1.32.0 INT8 extended-fusion accuracy
            // drift on phonikud-1.0.int8.onnx (measured in spike/phonikud-parity:
            // ORT_ENABLE_ALL flipped feminine/stress diacritics on 22-25/200 sentences,
            // whereas ORT_ENABLE_BASIC achieves 200/200 bit-exact parity across ORT 1.22.1
            // and 1.32.0 at ~29 ms/sentence).
            var sessionConfig = new OrtSessionConfig(
                Provider: _provider,
                DeviceId: 0,
                IntraOpThreads: _intraOpThreads,
                InterOpThreads: _interOpThreads,
                EnableOptCache: _enableOptCache,
                OptCacheDir: _optCacheDir,
                CacheOwnerTag: PhonikudAssets.DependencyId,
                MaxOptCacheBytes: _maxOptCacheBytes,
                GraphOptimizationLevel: GraphOptimizationLevel.ORT_ENABLE_BASIC);

            var createdSession = OrtSessionFactory.Create(_modelPath, sessionConfig, out _);
            var createdHolder = new SessionHolder(createdSession, DrainTimeout);

            bool disposedAfterLoad = false;
            SessionHolder? acquiredHolder = null;
            InferenceSession? acquiredSession = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    disposedAfterLoad = true;
                }
                else
                {
                    _tokenizer = tokenizer;
                    Volatile.Write(ref _holder, createdHolder);
                    Interlocked.Increment(ref _loadCount);

                    if (!createdHolder.TryAcquire(out acquiredSession))
                        disposedAfterLoad = true;
                    else
                        acquiredHolder = createdHolder;
                }
            }

            if (disposedAfterLoad)
            {
                createdHolder.Dispose();
                throw new ObjectDisposedException(nameof(PhonikudPhonemizer));
            }

            return (acquiredHolder!, acquiredSession!, tokenizer);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private static ReadOnlySpan<float> GetTensorSpan(DisposableNamedOnnxValue value)
    {
        if (value.AsTensor<float>() is DenseTensor<float> dense)
            return dense.Buffer.Span;
        return value.AsEnumerable<float>().ToArray();
    }

    private static int ArgMax(ReadOnlySpan<float> logits)
    {
        int bestIdx = 0;
        float bestVal = logits[0];
        for (int i = 1; i < logits.Length; i++)
        {
            if (logits[i] > bestVal)
            {
                bestVal = logits[i];
                bestIdx = i;
            }
        }
        return bestIdx;
    }
}
