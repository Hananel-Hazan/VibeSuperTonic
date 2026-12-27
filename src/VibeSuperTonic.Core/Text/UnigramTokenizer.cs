using System.Globalization;
using System.Text;
using System.Text.Json;

namespace VibeSuperTonic.Core.Text;

/// <summary>
/// Pure-C# SentencePiece Unigram tokenizer with Viterbi DP segmentation and
/// <c>&lt;0xXX&gt;</c> UTF-8 byte fallback (used by Phonon 31M and SentencePiece
/// HuggingFace <c>tokenizer.json</c> models).
///
/// <para>Zero external dependencies: loads standard HuggingFace
/// <c>tokenizer.json</c> (<c>model.type == "Unigram"</c>) or an in-memory
/// <c>(Piece, Score)</c> vocabulary, builds a compact prefix trie, runs exact
/// Viterbi decoding on Unicode scalar boundaries (never splitting surrogate
/// pairs), and falls back to <c>&lt;0x00&gt;..&lt;0xFF&gt;</c> byte tokens for
/// out-of-vocabulary characters so arbitrary Unicode round-trips losslessly.</para>
/// </summary>
public sealed class UnigramTokenizer
{
    private const double UnkScorePenalty = 10.0;

    private sealed class TrieNode
    {
        public Dictionary<char, TrieNode>? Children;
        public int TokenId = -1;
        public double Score;
    }

    private readonly TrieNode _root = new();
    private readonly string[] _pieces;
    private readonly double[] _scores;
    private readonly int[] _byteTokenIds;
    private readonly Dictionary<string, int> _pieceToId;
    private readonly HashSet<int> _specialIds;
    private readonly double _unkScore;

    public const char DefaultMetaspace = '\u2581';

    public int VocabSize => _pieces.Length;
    public int UnkId { get; }
    public int? BosId { get; }
    public int? EosId { get; }
    public int? PadId { get; }
    public char Metaspace { get; }
    public bool AddDummyPrefix { get; }
    public bool NormalizeWhitespace { get; }
    public bool HasByteFallback { get; }

    public UnigramTokenizer(
        IReadOnlyList<(string Piece, double Score)> vocab,
        int unkId = 0,
        char metaspace = DefaultMetaspace,
        bool addDummyPrefix = true,
        bool normalizeWhitespace = true,
        IEnumerable<string>? specialTokens = null)
    {
        ArgumentNullException.ThrowIfNull(vocab);
        if (vocab.Count == 0)
            throw new ArgumentException("Unigram vocabulary cannot be empty.", nameof(vocab));
        if ((uint)unkId >= (uint)vocab.Count)
            throw new ArgumentOutOfRangeException(nameof(unkId), unkId, "unkId must be inside vocabulary range.");

        _pieces = new string[vocab.Count];
        _scores = new double[vocab.Count];
        _pieceToId = new Dictionary<string, int>(vocab.Count, StringComparer.Ordinal);
        _byteTokenIds = new int[256];
        Array.Fill(_byteTokenIds, -1);

        double minScore = double.PositiveInfinity;
        int byteTokensFound = 0;

        for (int id = 0; id < vocab.Count; id++)
        {
            var (piece, score) = vocab[id];
            piece ??= "";
            _pieces[id] = piece;
            _scores[id] = score;
            _pieceToId.TryAdd(piece, id);

            if (double.IsFinite(score) && score < minScore)
                minScore = score;

            if (TryParseByteToken(piece, out byte byteVal))
            {
                if (_byteTokenIds[byteVal] < 0) byteTokensFound++;
                _byteTokenIds[byteVal] = id;
            }
        }

        _unkScore = double.IsFinite(minScore) ? minScore - UnkScorePenalty : -100.0;
        UnkId = unkId;
        Metaspace = metaspace;
        AddDummyPrefix = addDummyPrefix;
        NormalizeWhitespace = normalizeWhitespace;
        HasByteFallback = byteTokensFound == 256;

        BosId = TryFindFirst("<s>", "<bos>", "[CLS]");
        EosId = TryFindFirst("</s>", "<eos>", "[SEP]");
        PadId = TryFindFirst("<pad>", "[PAD]");

        _specialIds = [UnkId];
        if (BosId is { } bos) _specialIds.Add(bos);
        if (EosId is { } eos) _specialIds.Add(eos);
        if (PadId is { } pad) _specialIds.Add(pad);
        if (specialTokens is not null)
        {
            foreach (string st in specialTokens)
            {
                if (_pieceToId.TryGetValue(st, out int sid))
                    _specialIds.Add(sid);
            }
        }

        // Populate Viterbi prefix trie ONLY with regular vocabulary pieces: never insert
        // byte-fallback tokens or control/special tokens (<s>, </s>, <pad>, <unk>, etc.)
        // whose 0.0 score would otherwise match literal text and inject control ids mid-sentence.
        for (int id = 0; id < _pieces.Length; id++)
        {
            string piece = _pieces[id];
            if (piece.Length == 0 || _specialIds.Contains(id) || TryParseByteToken(piece, out _))
                continue;
            InsertTrie(piece, id, _scores[id]);
        }
    }

    private int? TryFindFirst(params string[] candidates)
    {
        foreach (string c in candidates)
            if (_pieceToId.TryGetValue(c, out int id)) return id;
        return null;
    }

    private void InsertTrie(string piece, int id, double score)
    {
        var node = _root;
        for (int i = 0; i < piece.Length; i++)
        {
            char c = piece[i];
            node.Children ??= new Dictionary<char, TrieNode>();
            if (!node.Children.TryGetValue(c, out var next))
            {
                next = new TrieNode();
                node.Children[c] = next;
            }
            node = next;
        }
        // Keep the highest-scoring id if duplicate pieces appear.
        if (node.TokenId < 0 || score > node.Score)
        {
            node.TokenId = id;
            node.Score = score;
        }
    }

    /// <summary>Load from a HuggingFace <c>tokenizer.json</c> file on disk.</summary>
    public static UnigramTokenizer LoadTokenizerJson(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return FromTokenizerJson(File.ReadAllText(path, Encoding.UTF8));
    }

    /// <summary>Parse a HuggingFace <c>tokenizer.json</c> containing a Unigram model.</summary>
    public static UnigramTokenizer FromTokenizerJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("tokenizer.json has no 'model' object.");

        if (model.TryGetProperty("type", out var typeEl)
            && typeEl.ValueKind == JsonValueKind.String
            && !string.Equals(typeEl.GetString(), "Unigram", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Expected Unigram model in tokenizer.json, found '{typeEl.GetString()}'.");
        }

        if (!model.TryGetProperty("vocab", out var vocabEl) || vocabEl.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("tokenizer.json Unigram model has no 'vocab' array.");

        var vocab = new List<(string Piece, double Score)>();
        foreach (var entry in vocabEl.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() < 2)
                throw new InvalidDataException("Unigram vocab entry must be a [piece, score] pair.");
            string piece = entry[0].GetString() ?? "";
            double score = entry[1].GetDouble();
            vocab.Add((piece, score));
        }

        int unkId = model.TryGetProperty("unk_id", out var unkEl) && unkEl.ValueKind == JsonValueKind.Number
            ? unkEl.GetInt32()
            : 0;

        var specialTokens = new List<string>();
        var extraAdded = new List<(int Id, string Content)>();
        if (root.TryGetProperty("added_tokens", out var added) && added.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in added.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("content", out var contentEl) || contentEl.ValueKind != JsonValueKind.String)
                    continue;
                string content = contentEl.GetString()!;
                if (item.TryGetProperty("special", out var spEl) && spEl.ValueKind == JsonValueKind.True)
                    specialTokens.Add(content);
                if (item.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int addedId) && addedId >= vocab.Count)
                    extraAdded.Add((addedId, content));
            }
        }

        if (extraAdded.Count > 0)
        {
            extraAdded.Sort((a, b) => a.Id.CompareTo(b.Id));
            foreach (var (addedId, content) in extraAdded)
            {
                if (addedId == vocab.Count)
                    vocab.Add((content, 0.0));
            }
        }

        char metaspace = DefaultMetaspace;
        bool addDummyPrefix = true;
        bool normalizeWhitespace = true;

        if (root.TryGetProperty("pre_tokenizer", out var preTok) && preTok.ValueKind == JsonValueKind.Object)
        {
            InspectMetaspace(preTok, ref metaspace, ref addDummyPrefix, ref normalizeWhitespace);
        }

        return new UnigramTokenizer(vocab, unkId, metaspace, addDummyPrefix, normalizeWhitespace, specialTokens);
    }

    private static void InspectMetaspace(
        JsonElement preTok,
        ref char metaspace,
        ref bool addDummyPrefix,
        ref bool normalizeWhitespace)
    {
        if (preTok.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String)
        {
            string? kind = tEl.GetString();
            if (string.Equals(kind, "Metaspace", StringComparison.OrdinalIgnoreCase))
            {
                normalizeWhitespace = true;
                if (preTok.TryGetProperty("replacement", out var rEl)
                    && rEl.ValueKind == JsonValueKind.String
                    && rEl.GetString() is { Length: > 0 } rep)
                {
                    metaspace = rep[0];
                }
                if (preTok.TryGetProperty("add_prefix_space", out var apEl)
                    && apEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    addDummyPrefix = apEl.GetBoolean();
                }
                else if (preTok.TryGetProperty("prepend_scheme", out var psEl)
                         && psEl.ValueKind == JsonValueKind.String)
                {
                    addDummyPrefix = !string.Equals(psEl.GetString(), "never", StringComparison.OrdinalIgnoreCase);
                }
            }
            else if (string.Equals(kind, "Sequence", StringComparison.OrdinalIgnoreCase)
                     && preTok.TryGetProperty("pretokenizers", out var seq)
                     && seq.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in seq.EnumerateArray())
                {
                    if (child.ValueKind == JsonValueKind.Object)
                        InspectMetaspace(child, ref metaspace, ref addDummyPrefix, ref normalizeWhitespace);
                }
            }
        }
    }

    public bool TryGetTokenId(string piece, out int id) => _pieceToId.TryGetValue(piece, out id);

    public string? GetPiece(int id) =>
        (uint)id < (uint)_pieces.Length ? _pieces[id] : null;

    /// <summary>Encode <paramref name="text"/> into Unigram token ids via Viterbi DP.</summary>
    public int[] Encode(string text, bool addBos = false, bool addEos = false)
    {
        var ids = new List<int>();
        if (addBos && BosId is { } bos) ids.Add(bos);

        if (!string.IsNullOrEmpty(text))
        {
            string normalized = PrepareInput(text);
            if (normalized.Length > 0)
                ViterbiEncode(normalized, ids);
        }

        if (addEos && EosId is { } eos) ids.Add(eos);
        return ids.ToArray();
    }

    /// <summary>Tokenize <paramref name="text"/> into piece strings.</summary>
    public IReadOnlyList<string> Tokenize(string text)
    {
        int[] ids = Encode(text, addBos: false, addEos: false);
        var pieces = new string[ids.Length];
        for (int i = 0; i < ids.Length; i++)
            pieces[i] = _pieces[ids[i]];
        return pieces;
    }

    /// <summary>
    /// Decode Unigram token ids back to UTF-16 text, losslessly reassembling
    /// <c>&lt;0xXX&gt;</c> UTF-8 byte fallback sequences and replacing
    /// <see cref="Metaspace"/> with ASCII space.
    /// </summary>
    public string Decode(ReadOnlySpan<int> ids, bool skipSpecialTokens = true)
    {
        if (ids.IsEmpty) return "";

        var sb = new StringBuilder();
        List<byte>? pendingBytes = null;

        void FlushBytes()
        {
            if (pendingBytes is not { Count: > 0 }) return;
            sb.Append(Encoding.UTF8.GetString(pendingBytes.ToArray()));
            pendingBytes.Clear();
        }

        foreach (int id in ids)
        {
            if ((uint)id >= (uint)_pieces.Length) continue;
            if (skipSpecialTokens && _specialIds.Contains(id)) continue;

            string piece = _pieces[id];
            if (TryParseByteToken(piece, out byte b))
            {
                pendingBytes ??= [];
                pendingBytes.Add(b);
            }
            else
            {
                FlushBytes();
                sb.Append(piece);
            }
        }
        FlushBytes();

        string decoded = sb.ToString();
        if (NormalizeWhitespace)
        {
            decoded = decoded.Replace(Metaspace, ' ');
            if (AddDummyPrefix && decoded.StartsWith(' '))
                decoded = decoded[1..];
        }
        return decoded;
    }

    private string PrepareInput(string text)
    {
        if (!NormalizeWhitespace) return text;

        var sb = new StringBuilder(text.Length + 1);
        if (AddDummyPrefix && text[0] != Metaspace && text[0] != ' ')
            sb.Append(Metaspace);

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            sb.Append(c == ' ' ? Metaspace : c);
        }
        return sb.ToString();
    }

    private void ViterbiEncode(string text, List<int> output)
    {
        int n = text.Length;
        var bestScore = new double[n + 1];
        var bestPrev = new int[n + 1];
        var bestId = new int[n + 1];
        var bestIsUnk = new bool[n + 1];

        Array.Fill(bestScore, double.NegativeInfinity);
        bestScore[0] = 0.0;

        for (int i = 0; i < n; i++)
        {
            if (double.IsNegativeInfinity(bestScore[i])) continue;

            // Walk prefix trie for all matching vocab pieces starting at i.
            var node = _root;
            for (int j = i; j < n; j++)
            {
                if (node.Children is null || !node.Children.TryGetValue(text[j], out node))
                    break;

                int end = j + 1;
                if (node.TokenId >= 0)
                {
                    // Never end a token in the middle of a surrogate pair.
                    if (end < n && char.IsLowSurrogate(text[end]) && char.IsHighSurrogate(text[end - 1]))
                        continue;

                    double cand = bestScore[i] + node.Score;
                    if (cand > bestScore[end])
                    {
                        bestScore[end] = cand;
                        bestPrev[end] = i;
                        bestId[end] = node.TokenId;
                        bestIsUnk[end] = false;
                    }
                }
            }

            // Always allow single-Unicode-scalar UNK fallback so DP can never stall.
            int runeLen = char.IsHighSurrogate(text[i]) && i + 1 < n && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            int next = i + runeLen;
            double unkCand = bestScore[i] + _unkScore;
            if (unkCand > bestScore[next])
            {
                bestScore[next] = unkCand;
                bestPrev[next] = i;
                bestId[next] = UnkId;
                bestIsUnk[next] = true;
            }
        }

        // Backtrack optimal path.
        var path = new List<(int Start, int End, int Id, bool IsUnk)>();
        for (int pos = n; pos > 0;)
        {
            int prev = bestPrev[pos];
            path.Add((prev, pos, bestId[pos], bestIsUnk[pos]));
            pos = prev;
        }
        path.Reverse();

        bool prevWasUnk = false;
        Span<byte> utf8Buf = stackalloc byte[8];
        foreach (var (start, end, id, isUnk) in path)
        {
            if (!isUnk)
            {
                output.Add(id);
                prevWasUnk = false;
                continue;
            }

            if (HasByteFallback)
            {
                int byteCount = Encoding.UTF8.GetBytes(text.AsSpan(start, end - start), utf8Buf);
                for (int b = 0; b < byteCount; b++)
                    output.Add(_byteTokenIds[utf8Buf[b]]);
                prevWasUnk = false;
            }
            else if (!prevWasUnk)
            {
                output.Add(UnkId);
                prevWasUnk = true;
            }
        }
    }

    private static bool TryParseByteToken(string piece, out byte value)
    {
        value = 0;
        if (piece.Length != 6 || !piece.StartsWith("<0x", StringComparison.Ordinal) || piece[5] != '>')
            return false;
        return byte.TryParse(piece.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}
