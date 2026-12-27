using System.Globalization;
using System.Text;
using System.Text.Json;

namespace VibeSuperTonic.Core.Text;

/// <summary>
/// One WordPiece token together with its exact UTF-16 character span in the input string.
/// </summary>
/// <param name="Id">Vocabulary token id.</param>
/// <param name="Token">Vocabulary token text (including any <c>##</c> continuation prefix).</param>
/// <param name="Start">Inclusive UTF-16 start index in the source string (or -1 for synthetic special tokens).</param>
/// <param name="End">Exclusive UTF-16 end index in the source string (or -1 for synthetic special tokens).</param>
/// <param name="IsContinuation">True when this token continues the preceding word with the subword prefix.</param>
public readonly record struct WordPieceToken(
    int Id,
    string Token,
    int Start,
    int End,
    bool IsContinuation);

/// <summary>
/// Pure-C# BERT / HuggingFace WordPiece tokenizer with exact character-offset
/// tracking (used by Phonikud Hebrew diacritization and BERT-family frontends).
///
/// <para>Implements BERT basic pre-tokenization (control-char cleanup, whitespace
/// &amp; punctuation splitting, CJK isolation) followed by greedy longest-match-first
/// WordPiece subword splitting. Matches HuggingFace <c>tokenizers</c> semantics:
/// when any character inside a word has no matching vocabulary entry, the entire
/// word collapses to <see cref="UnkId"/>.</para>
/// </summary>
public sealed class WordPieceTokenizer
{
    private readonly Dictionary<string, int> _vocab;
    private readonly string[] _idToToken;
    private readonly HashSet<int> _specialIds;
    private readonly (string Token, int Id)[] _specialTokensLongestFirst;
    private readonly char[] _specialFirstChars;

    public string UnkToken { get; }
    public string ContinuingSubwordPrefix { get; }
    public int MaxInputCharsPerWord { get; }
    public bool Lowercase { get; }
    public bool StripAccents { get; }
    public bool HandleChineseChars { get; }

    public int VocabSize => _vocab.Count;
    public int UnkId { get; }
    public int? ClsId { get; }
    public int? SepId { get; }
    public int? PadId { get; }

    public WordPieceTokenizer(
        IReadOnlyDictionary<string, int> vocab,
        string unkToken = "[UNK]",
        string continuingSubwordPrefix = "##",
        int maxInputCharsPerWord = 100,
        bool lowercase = false,
        bool stripAccents = false,
        IEnumerable<string>? specialTokens = null,
        bool handleChineseChars = true)
    {
        ArgumentNullException.ThrowIfNull(vocab);
        if (vocab.Count == 0)
            throw new ArgumentException("WordPiece vocabulary cannot be empty.", nameof(vocab));
        ArgumentException.ThrowIfNullOrEmpty(unkToken);
        ArgumentNullException.ThrowIfNull(continuingSubwordPrefix);
        if (maxInputCharsPerWord <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxInputCharsPerWord));

        _vocab = new Dictionary<string, int>(vocab.Count, StringComparer.Ordinal);
        int maxId = -1;
        foreach (var (token, id) in vocab)
        {
            if (id < 0)
                throw new ArgumentOutOfRangeException(nameof(vocab), $"Token '{token}' has negative id {id}.");
            _vocab[token] = id;
            if (id > maxId) maxId = id;
        }

        if (!_vocab.TryGetValue(unkToken, out int unkId))
            throw new ArgumentException($"Vocabulary does not contain unknown token '{unkToken}'.", nameof(unkToken));

        _idToToken = new string[maxId + 1];
        foreach (var (token, id) in _vocab)
            _idToToken[id] = token;

        UnkToken = unkToken;
        UnkId = unkId;
        ContinuingSubwordPrefix = continuingSubwordPrefix;
        MaxInputCharsPerWord = maxInputCharsPerWord;
        Lowercase = lowercase;
        StripAccents = stripAccents;
        HandleChineseChars = handleChineseChars;

        ClsId = TryFindFirst("[CLS]", "<s>");
        SepId = TryFindFirst("[SEP]", "</s>");
        PadId = TryFindFirst("[PAD]", "<pad>");

        _specialIds = [UnkId];
        if (ClsId is { } cls) _specialIds.Add(cls);
        if (SepId is { } sep) _specialIds.Add(sep);
        if (PadId is { } pad) _specialIds.Add(pad);
        if (_vocab.TryGetValue("[MASK]", out int maskId)) _specialIds.Add(maskId);

        if (specialTokens is not null)
        {
            foreach (string st in specialTokens)
            {
                if (_vocab.TryGetValue(st, out int sid))
                    _specialIds.Add(sid);
            }
        }

        var specialList = new List<(string Token, int Id)>(_specialIds.Count);
        var firstChars = new HashSet<char>();
        foreach (int sid in _specialIds)
        {
            string? tok = GetToken(sid);
            if (!string.IsNullOrEmpty(tok))
            {
                specialList.Add((tok, sid));
                firstChars.Add(tok[0]);
            }
        }
        specialList.Sort((a, b) => b.Token.Length.CompareTo(a.Token.Length));
        _specialTokensLongestFirst = specialList.ToArray();
        _specialFirstChars = firstChars.ToArray();
    }

    private int? TryFindFirst(params string[] candidates)
    {
        foreach (string c in candidates)
            if (_vocab.TryGetValue(c, out int id)) return id;
        return null;
    }

    /// <summary>Load from a standard line-per-token BERT <c>vocab.txt</c> sequence (0-based line index = id).</summary>
    public static WordPieceTokenizer FromVocabLines(
        IEnumerable<string> lines,
        string unkToken = "[UNK]",
        string continuingSubwordPrefix = "##",
        int maxInputCharsPerWord = 100,
        bool lowercase = false,
        bool stripAccents = false)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var vocab = new Dictionary<string, int>(StringComparer.Ordinal);
        int id = 0;
        foreach (string raw in lines)
        {
            string token = raw.TrimEnd('\r', '\n');
            if (token.Length > 0 && !vocab.ContainsKey(token))
                vocab[token] = id;
            id++;
        }
        return new WordPieceTokenizer(vocab, unkToken, continuingSubwordPrefix, maxInputCharsPerWord, lowercase, stripAccents);
    }

    /// <summary>Load from a BERT <c>vocab.txt</c> file on disk.</summary>
    public static WordPieceTokenizer LoadVocabFile(
        string path,
        string unkToken = "[UNK]",
        string continuingSubwordPrefix = "##",
        int maxInputCharsPerWord = 100,
        bool lowercase = false,
        bool stripAccents = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return FromVocabLines(File.ReadLines(path, Encoding.UTF8), unkToken, continuingSubwordPrefix, maxInputCharsPerWord, lowercase, stripAccents);
    }

    /// <summary>Load from a HuggingFace <c>tokenizer.json</c> file on disk.</summary>
    public static WordPieceTokenizer LoadTokenizerJson(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return FromTokenizerJson(File.ReadAllText(path, Encoding.UTF8));
    }

    /// <summary>Parse a HuggingFace <c>tokenizer.json</c> containing a WordPiece model.</summary>
    public static WordPieceTokenizer FromTokenizerJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("tokenizer.json has no 'model' object.");

        if (model.TryGetProperty("type", out var typeEl)
            && typeEl.ValueKind == JsonValueKind.String
            && !string.Equals(typeEl.GetString(), "WordPiece", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Expected WordPiece model in tokenizer.json, found '{typeEl.GetString()}'.");
        }

        if (!model.TryGetProperty("vocab", out var vocabEl) || vocabEl.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("tokenizer.json WordPiece model has no 'vocab' object.");

        var vocab = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in vocabEl.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetInt32(out int id))
                vocab[entry.Name] = id;
        }

        var specialTokens = new List<string>();
        if (root.TryGetProperty("added_tokens", out var added) && added.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in added.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("content", out var contentEl) || contentEl.ValueKind != JsonValueKind.String) continue;
                if (!item.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out int id)) continue;
                string content = contentEl.GetString()!;
                vocab.TryAdd(content, id);
                if (item.TryGetProperty("special", out var spEl) && spEl.ValueKind == JsonValueKind.True)
                    specialTokens.Add(content);
            }
        }

        string unk = model.TryGetProperty("unk_token", out var unkEl) && unkEl.ValueKind == JsonValueKind.String
            ? unkEl.GetString() ?? "[UNK]"
            : "[UNK]";
        string prefix = model.TryGetProperty("continuing_subword_prefix", out var pEl) && pEl.ValueKind == JsonValueKind.String
            ? pEl.GetString() ?? "##"
            : "##";
        int maxChars = model.TryGetProperty("max_input_chars_per_word", out var mEl) && mEl.TryGetInt32(out int mc) && mc > 0
            ? mc
            : 100;

        bool lowercase = false;
        bool stripAccents = false;
        bool handleChineseChars = true;
        if (root.TryGetProperty("normalizer", out var norm) && norm.ValueKind == JsonValueKind.Object)
        {
            bool isBertNormalizer = norm.TryGetProperty("type", out var nt)
                && nt.ValueKind == JsonValueKind.String
                && string.Equals(nt.GetString(), "BertNormalizer", StringComparison.OrdinalIgnoreCase);

            if (norm.TryGetProperty("lowercase", out var lc) && lc.ValueKind == JsonValueKind.True)
                lowercase = true;

            if (norm.TryGetProperty("strip_accents", out var sa))
            {
                stripAccents = sa.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    // HuggingFace BertNormalizer defaults strip_accents: null to lowercase.
                    JsonValueKind.Null => lowercase,
                    _ => false,
                };
            }
            else if (isBertNormalizer)
            {
                stripAccents = lowercase;
            }

            if (norm.TryGetProperty("handle_chinese_chars", out var hc) && hc.ValueKind == JsonValueKind.False)
                handleChineseChars = false;
        }

        return new WordPieceTokenizer(vocab, unk, prefix, maxChars, lowercase, stripAccents, specialTokens, handleChineseChars);
    }

    public bool TryGetTokenId(string token, out int id) => _vocab.TryGetValue(token, out id);

    public string? GetToken(int id) =>
        (uint)id < (uint)_idToToken.Length ? _idToToken[id] : null;

    /// <summary>Tokenize <paramref name="text"/> into WordPiece token strings.</summary>
    public IReadOnlyList<string> Tokenize(string text)
    {
        var tokens = EncodeWithOffsets(text, addSpecialTokens: false);
        var result = new string[tokens.Count];
        for (int i = 0; i < tokens.Count; i++)
            result[i] = tokens[i].Token;
        return result;
    }

    /// <summary>Encode <paramref name="text"/> into vocabulary ids, optionally wrapped with CLS/SEP.</summary>
    public int[] Encode(string text, bool addSpecialTokens = false)
    {
        var tokens = EncodeWithOffsets(text, addSpecialTokens);
        var ids = new int[tokens.Count];
        for (int i = 0; i < tokens.Count; i++)
            ids[i] = tokens[i].Id;
        return ids;
    }

    /// <summary>
    /// Tokenize <paramref name="text"/> into <see cref="WordPieceToken"/>s carrying
    /// exact UTF-16 start/end character offsets in <paramref name="text"/>.
    /// </summary>
    public IReadOnlyList<WordPieceToken> EncodeWithOffsets(string text, bool addSpecialTokens = false)
    {
        var output = new List<WordPieceToken>();

        if (addSpecialTokens && ClsId is { } cls)
            output.Add(new WordPieceToken(cls, _idToToken[cls], -1, -1, IsContinuation: false));

        if (!string.IsNullOrEmpty(text))
        {
            EncodeBodyWithSpecialTokens(text, output);
        }

        if (addSpecialTokens && SepId is { } sep)
            output.Add(new WordPieceToken(sep, _idToToken[sep], -1, -1, IsContinuation: false));

        return output;
    }

    /// <summary>Decode token ids back into text, joining continuation subwords.</summary>
    public string Decode(ReadOnlySpan<int> ids, bool skipSpecialTokens = true)
    {
        if (ids.IsEmpty) return "";

        var sb = new StringBuilder();
        bool first = true;
        foreach (int id in ids)
        {
            if (skipSpecialTokens && _specialIds.Contains(id)) continue;
            string? token = GetToken(id);
            if (token is null) continue;

            if (ContinuingSubwordPrefix.Length > 0
                && token.StartsWith(ContinuingSubwordPrefix, StringComparison.Ordinal))
            {
                sb.Append(token, ContinuingSubwordPrefix.Length, token.Length - ContinuingSubwordPrefix.Length);
            }
            else
            {
                if (!first) sb.Append(' ');
                sb.Append(token);
            }
            first = false;
        }
        return sb.ToString();
    }

    private void SplitWordPiece(string rawWord, int wordStart, int wordEnd, List<WordPieceToken> output)
    {
        string word = NormalizeWord(rawWord);
        if (word.Length == 0) return;

        if (word.Length > MaxInputCharsPerWord)
        {
            output.Add(new WordPieceToken(UnkId, UnkToken, wordStart, wordEnd, IsContinuation: false));
            return;
        }

        // Fast path: whole word is in vocab.
        if (_vocab.TryGetValue(word, out int wholeId))
        {
            output.Add(new WordPieceToken(wholeId, word, wordStart, wordEnd, IsContinuation: false));
            return;
        }

        bool sameLength = word.Length == rawWord.Length;
        var subTokens = new List<WordPieceToken>();
        int start = 0;
        bool isBad = false;

        while (start < word.Length)
        {
            int end = word.Length;
            int foundId = -1;
            string? foundSub = null;

            while (start < end)
            {
                // Never slice in the middle of a surrogate pair.
                if (end < word.Length && char.IsLowSurrogate(word[end]) && char.IsHighSurrogate(word[end - 1]))
                {
                    end--;
                    continue;
                }

                string candidate = start > 0
                    ? ContinuingSubwordPrefix + word[start..end]
                    : word[start..end];

                if (_vocab.TryGetValue(candidate, out int id))
                {
                    foundId = id;
                    foundSub = candidate;
                    break;
                }
                end--;
            }

            if (foundId < 0)
            {
                isBad = true;
                break;
            }

            int tokStart = sameLength ? wordStart + start : wordStart;
            int tokEnd = sameLength ? wordStart + end : wordEnd;
            subTokens.Add(new WordPieceToken(foundId, foundSub!, tokStart, tokEnd, IsContinuation: start > 0));
            start = end;
        }

        if (isBad)
        {
            output.Add(new WordPieceToken(UnkId, UnkToken, wordStart, wordEnd, IsContinuation: false));
        }
        else
        {
            output.AddRange(subTokens);
        }
    }

    private string NormalizeWord(string word)
    {
        if (!Lowercase && !StripAccents) return word;

        string s = Lowercase ? word.ToLowerInvariant() : word;
        if (!StripAccents) return s;

        string decomposed = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString();
    }

    private void EncodeBodyWithSpecialTokens(string text, List<WordPieceToken> output)
    {
        if (_specialTokensLongestFirst.Length == 0 || text.IndexOfAny(_specialFirstChars) < 0)
        {
            EncodePlainSegment(text, 0, text.Length, output);
            return;
        }

        int segStart = 0;
        int pos = 0;
        while (pos < text.Length)
        {
            int matchedId = -1;
            string? matchedTok = null;
            for (int k = 0; k < _specialTokensLongestFirst.Length; k++)
            {
                var (st, sid) = _specialTokensLongestFirst[k];
                if (pos + st.Length <= text.Length
                    && string.CompareOrdinal(text, pos, st, 0, st.Length) == 0)
                {
                    matchedTok = st;
                    matchedId = sid;
                    break;
                }
            }

            if (matchedTok is not null)
            {
                if (pos > segStart)
                    EncodePlainSegment(text, segStart, pos, output);

                output.Add(new WordPieceToken(matchedId, matchedTok, pos, pos + matchedTok.Length, IsContinuation: false));
                pos += matchedTok.Length;
                segStart = pos;
            }
            else
            {
                pos++;
            }
        }

        if (segStart < text.Length)
            EncodePlainSegment(text, segStart, text.Length, output);
    }

    private void EncodePlainSegment(string text, int segStart, int segEnd, List<WordPieceToken> output)
    {
        foreach (var (word, wordStart, wordEnd) in BasicTokenize(text, segStart, segEnd, HandleChineseChars))
        {
            SplitWordPiece(word, wordStart, wordEnd, output);
        }
    }

    private static List<(string Word, int Start, int End)> BasicTokenize(
        string text, int segStart, int segEnd, bool handleChineseChars)
    {
        var result = new List<(string, int, int)>();
        int i = segStart;

        while (i < segEnd)
        {
            char c = text[i];
            int step = char.IsHighSurrogate(c) && i + 1 < segEnd && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            int cp = step == 2 ? char.ConvertToUtf32(c, text[i + 1]) : c;

            if (IsWhitespaceOrControl(cp, c))
            {
                i += step;
                continue;
            }

            if (IsPunctuation(cp, c) || (handleChineseChars && IsCjk(cp)))
            {
                result.Add((text.Substring(i, step), i, i + step));
                i += step;
                continue;
            }

            int start = i;
            i += step;
            while (i < segEnd)
            {
                char nc = text[i];
                int nstep = char.IsHighSurrogate(nc) && i + 1 < segEnd && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
                int ncp = nstep == 2 ? char.ConvertToUtf32(nc, text[i + 1]) : nc;
                if (IsWhitespaceOrControl(ncp, nc) || IsPunctuation(ncp, nc) || (handleChineseChars && IsCjk(ncp)))
                    break;
                i += nstep;
            }
            result.Add((text.Substring(start, i - start), start, i));
        }

        return result;
    }

    private static bool IsWhitespaceOrControl(int cp, char c)
    {
        if (cp is 0 or 0xFFFD) return true;
        if (cp is '\t' or '\n' or '\r' or ' ') return true;
        var cat = cp <= 0xFFFF
            ? CharUnicodeInfo.GetUnicodeCategory(c)
            : Rune.GetUnicodeCategory(new Rune(cp));
        return cat is UnicodeCategory.SpaceSeparator
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.Control
            or UnicodeCategory.Format;
    }

    private static bool IsPunctuation(int cp, char c)
    {
        if ((cp >= 33 && cp <= 47) || (cp >= 58 && cp <= 64)
            || (cp >= 91 && cp <= 96) || (cp >= 123 && cp <= 126))
        {
            return true;
        }

        var cat = cp <= 0xFFFF
            ? CharUnicodeInfo.GetUnicodeCategory(c)
            : Rune.GetUnicodeCategory(new Rune(cp));
        return cat is UnicodeCategory.ConnectorPunctuation
            or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation
            or UnicodeCategory.InitialQuotePunctuation
            or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation;
    }

    private static bool IsCjk(int cp) =>
        (cp >= 0x4E00 && cp <= 0x9FFF)
        || (cp >= 0x3400 && cp <= 0x4DBF)
        || (cp >= 0x20000 && cp <= 0x2A6DF)
        || (cp >= 0x2A700 && cp <= 0x2B73F)
        || (cp >= 0x2B740 && cp <= 0x2B81F)
        || (cp >= 0x2B820 && cp <= 0x2CEAF)
        || (cp >= 0xF900 && cp <= 0xFAFF)
        || (cp >= 0x2F800 && cp <= 0x2FA1F);
}
