using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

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
    /// <summary>Maximum allowed vocabulary token id to prevent sparse-table OOM on hostile tokenizer.json files.</summary>
    public const int MaxVocabId = 2_000_000;
    private static readonly TimeSpan ReplaceRegexTimeout = TimeSpan.FromSeconds(2);

    private readonly Dictionary<string, int> _vocab;
    private readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> _vocabSpanLookup;
    private readonly int[] _asciiTokenIds;
    private static readonly string[] AsciiStrings = BuildAsciiStrings();
    private readonly string[] _idToToken;
    private readonly HashSet<int> _specialIds;
    private readonly (string Token, int Id)[] _specialTokensLongestFirst;
    private readonly char[] _specialFirstChars;
    private readonly bool _nfkc;
    private readonly bool _stripAccentsNoDecompose;
    private readonly bool _charLevelSplit;
    private readonly IReadOnlyList<NormalizerReplaceRule> _replaceRules;

    public readonly record struct NormalizerReplaceRule(string? Literal, Regex? Pattern, string Replacement);

    public string UnkToken { get; }
    public string ContinuingSubwordPrefix { get; }
    public int MaxInputCharsPerWord { get; }
    public bool Lowercase { get; }
    public bool StripAccents { get; }
    public bool HandleChineseChars { get; }
    public bool CharLevelSplit => _charLevelSplit;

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
        bool handleChineseChars = true,
        bool nfkc = false,
        bool stripAccentsNoDecompose = false,
        bool charLevelSplit = false,
        IReadOnlyList<NormalizerReplaceRule>? replaceRules = null)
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
            if (id < 0 || id > MaxVocabId)
                throw new ArgumentOutOfRangeException(
                    nameof(vocab), $"Token '{token}' has out-of-range id {id} (allowed: 0..{MaxVocabId}).");
            _vocab[token] = id;
            if (id > maxId) maxId = id;
        }

        if (!_vocab.TryGetValue(unkToken, out int unkId))
            throw new ArgumentException($"Vocabulary does not contain unknown token '{unkToken}'.", nameof(unkToken));

        _vocabSpanLookup = _vocab.GetAlternateLookup<ReadOnlySpan<char>>();
        _asciiTokenIds = new int[128];
        for (int c = 0; c < 128; c++)
            _asciiTokenIds[c] = _vocab.TryGetValue(AsciiStrings[c], out int cid) ? cid : -1;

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
        _nfkc = nfkc;
        _stripAccentsNoDecompose = stripAccentsNoDecompose;
        _charLevelSplit = charLevelSplit;
        _replaceRules = replaceRules ?? Array.Empty<NormalizerReplaceRule>();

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
        bool nfkc = false;
        bool stripAccentsNoDecompose = false;
        var replaceRules = new List<NormalizerReplaceRule>();

        if (root.TryGetProperty("normalizer", out var norm) && norm.ValueKind == JsonValueKind.Object)
        {
            ParseNormalizerElement(
                norm,
                ref lowercase,
                ref stripAccents,
                ref handleChineseChars,
                ref nfkc,
                ref stripAccentsNoDecompose,
                replaceRules);
        }

        bool charLevelSplit = false;
        if (root.TryGetProperty("pre_tokenizer", out var preTok) && preTok.ValueKind == JsonValueKind.Object)
        {
            if (preTok.TryGetProperty("type", out var ptType)
                && ptType.ValueKind == JsonValueKind.String
                && string.Equals(ptType.GetString(), "Split", StringComparison.OrdinalIgnoreCase)
                && preTok.TryGetProperty("pattern", out var pat)
                && pat.ValueKind == JsonValueKind.Object
                && pat.TryGetProperty("Regex", out var rxEl)
                && rxEl.ValueKind == JsonValueKind.String
                && rxEl.GetString() is { } rxStr
                && rxStr.Contains("[\\s\\S]", StringComparison.Ordinal))
            {
                charLevelSplit = true;
            }
        }

        return new WordPieceTokenizer(
            vocab, unk, prefix, maxChars, lowercase, stripAccents, specialTokens, handleChineseChars,
            nfkc, stripAccentsNoDecompose, charLevelSplit, replaceRules);
    }

    private static void ParseNormalizerElement(
        JsonElement norm,
        ref bool lowercase,
        ref bool stripAccents,
        ref bool handleChineseChars,
        ref bool nfkc,
        ref bool stripAccentsNoDecompose,
        List<NormalizerReplaceRule> replaceRules)
    {
        string? normType = norm.TryGetProperty("type", out var nt) && nt.ValueKind == JsonValueKind.String
            ? nt.GetString()
            : null;

        if (string.Equals(normType, "Sequence", StringComparison.OrdinalIgnoreCase)
            && norm.TryGetProperty("normalizers", out var list)
            && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    ParseNormalizerElement(
                        item,
                        ref lowercase,
                        ref stripAccents,
                        ref handleChineseChars,
                        ref nfkc,
                        ref stripAccentsNoDecompose,
                        replaceRules);
                }
            }
            return;
        }

        if (string.Equals(normType, "NFKC", StringComparison.OrdinalIgnoreCase))
        {
            nfkc = true;
            return;
        }

        if (string.Equals(normType, "Lowercase", StringComparison.OrdinalIgnoreCase))
        {
            lowercase = true;
            return;
        }

        if (string.Equals(normType, "StripAccents", StringComparison.OrdinalIgnoreCase))
        {
            stripAccents = true;
            // Standalone HuggingFace StripAccents strips NonSpacingMark without re-decomposing.
            stripAccentsNoDecompose = true;
            return;
        }

        if (string.Equals(normType, "Replace", StringComparison.OrdinalIgnoreCase)
            && norm.TryGetProperty("pattern", out var pat)
            && pat.ValueKind == JsonValueKind.Object)
        {
            string content = norm.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String
                ? contentEl.GetString() ?? ""
                : "";

            if (pat.TryGetProperty("String", out var strEl) && strEl.ValueKind == JsonValueKind.String
                && strEl.GetString() is { Length: > 0 } literal)
            {
                replaceRules.Add(new NormalizerReplaceRule(literal, null, content));
            }
            else if (pat.TryGetProperty("Regex", out var rxEl) && rxEl.ValueKind == JsonValueKind.String
                     && rxEl.GetString() is { Length: > 0 } regexText)
            {
                replaceRules.Add(new NormalizerReplaceRule(
                    null,
                    new Regex(regexText, RegexOptions.CultureInvariant, ReplaceRegexTimeout),
                    content));
            }
            return;
        }

        bool isBertNormalizer = string.Equals(normType, "BertNormalizer", StringComparison.OrdinalIgnoreCase);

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
            if (_charLevelSplit)
                EncodeCharLevel(text, output);
            else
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

        string decomposed = SanitizeLoneSurrogates(s).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static string SanitizeLoneSurrogates(string text)
    {
        bool hasLone = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    i++;
                else
                {
                    hasLone = true;
                    break;
                }
            }
            else if (char.IsLowSurrogate(c))
            {
                hasLone = true;
                break;
            }
        }
        if (!hasLone) return text;

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(text[++i]);
                }
                else
                {
                    sb.Append('\uFFFD');
                }
            }
            else if (char.IsLowSurrogate(c))
            {
                sb.Append('\uFFFD');
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static string[] BuildAsciiStrings()
    {
        var arr = new string[128];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = ((char)i).ToString();
        return arr;
    }

    private void EncodeCharLevel(string text, List<WordPieceToken> output)
    {
        // Step 1: character-wise NFKC -> Lowercase -> StripAccents with exact UTF-16 source spans.
        var chars = new List<char>(text.Length);
        var starts = new List<int>(text.Length);
        var ends = new List<int>(text.Length);

        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c < 0x80)
            {
                // ASCII is invariant under NFKC and FormD and is never NonSpacingMark.
                char outChar = Lowercase && (uint)(c - 'A') <= ('Z' - 'A') ? (char)(c + 32) : c;
                chars.Add(outChar);
                starts.Add(i);
                ends.Add(i + 1);
                i++;
                continue;
            }

            if (c is >= '\u0590' and <= '\u05FF')
            {
                // Hebrew block U+0590..U+05FF is invariant under NFKC, ToLowerInvariant, and FormD.
                if (!StripAccents || CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                {
                    chars.Add(c);
                    starts.Add(i);
                    ends.Add(i + 1);
                }
                i++;
                continue;
            }

            int step = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            bool loneSurrogate = step == 1 && char.IsSurrogate(c);
            string piece = loneSurrogate ? "\uFFFD" : text.Substring(i, step);
            if (_nfkc) piece = piece.Normalize(NormalizationForm.FormKC);
            if (Lowercase) piece = piece.ToLowerInvariant();

            if (StripAccents)
            {
                if (!_stripAccentsNoDecompose)
                    piece = piece.Normalize(NormalizationForm.FormD);

                int p = 0;
                while (p < piece.Length)
                {
                    int pStep = char.IsHighSurrogate(piece[p]) && p + 1 < piece.Length && char.IsLowSurrogate(piece[p + 1]) ? 2 : 1;
                    var cat = pStep == 2
                        ? Rune.GetUnicodeCategory(new Rune(char.ConvertToUtf32(piece[p], piece[p + 1])))
                        : CharUnicodeInfo.GetUnicodeCategory(piece[p]);
                    if (cat != UnicodeCategory.NonSpacingMark)
                    {
                        for (int k = 0; k < pStep; k++)
                        {
                            chars.Add(piece[p + k]);
                            starts.Add(i);
                            ends.Add(i + step);
                        }
                    }
                    p += pStep;
                }
            }
            else
            {
                for (int k = 0; k < piece.Length; k++)
                {
                    chars.Add(piece[k]);
                    starts.Add(i);
                    ends.Add(i + step);
                }
            }

            i += step;
        }

        string norm = new(CollectionsMarshal.AsSpan(chars));
        int[]? normStarts = null;
        int[]? normEnds = null;

        // Step 2: apply Replace normalizer rules in order, preserving source offset spans.
        if (_replaceRules.Count > 0 && norm.Length > 0)
        {
            normStarts = starts.ToArray();
            normEnds = ends.ToArray();
            for (int r = 0; r < _replaceRules.Count && norm.Length > 0; r++)
            {
                var rule = _replaceRules[r];
                (norm, normStarts, normEnds) = ApplyReplaceRule(norm, normStarts, normEnds, rule);
            }
        }

        // Step 3: Split into atomic special tokens or single Unicode scalar characters.
        int pos = 0;
        while (pos < norm.Length)
        {
            if (_specialTokensLongestFirst.Length > 0 && Array.IndexOf(_specialFirstChars, norm[pos]) >= 0)
            {
                int matchedId = -1;
                string? matchedTok = null;
                for (int k = 0; k < _specialTokensLongestFirst.Length; k++)
                {
                    var (st, sid) = _specialTokensLongestFirst[k];
                    if (pos + st.Length <= norm.Length
                        && string.CompareOrdinal(norm, pos, st, 0, st.Length) == 0)
                    {
                        matchedTok = st;
                        matchedId = sid;
                        break;
                    }
                }

                if (matchedTok is not null)
                {
                    int tokStart = normStarts is not null ? normStarts[pos] : starts[pos];
                    int tokEnd = normEnds is not null ? normEnds[pos + matchedTok.Length - 1] : ends[pos + matchedTok.Length - 1];
                    output.Add(new WordPieceToken(matchedId, matchedTok, tokStart, tokEnd, IsContinuation: false));
                    pos += matchedTok.Length;
                    continue;
                }
            }

            char c0 = norm[pos];
            if (c0 < 0x80)
            {
                int id = _asciiTokenIds[c0];
                int chStart = normStarts is not null ? normStarts[pos] : starts[pos];
                int chEnd = normEnds is not null ? normEnds[pos] : ends[pos];
                if (id >= 0)
                    output.Add(new WordPieceToken(id, AsciiStrings[c0], chStart, chEnd, IsContinuation: false));
                else
                    output.Add(new WordPieceToken(UnkId, UnkToken, chStart, chEnd, IsContinuation: false));
                pos++;
                continue;
            }

            int step = char.IsHighSurrogate(c0) && pos + 1 < norm.Length && char.IsLowSurrogate(norm[pos + 1]) ? 2 : 1;
            ReadOnlySpan<char> span = norm.AsSpan(pos, step);
            int nStart = normStarts is not null ? normStarts[pos] : starts[pos];
            int nEnd = normEnds is not null ? normEnds[pos + step - 1] : ends[pos + step - 1];

            if (_vocabSpanLookup.TryGetValue(span, out int nonAsciiId))
            {
                string tokStr = (uint)nonAsciiId < (uint)_idToToken.Length
                    && _idToToken[nonAsciiId].AsSpan().SequenceEqual(span)
                    ? _idToToken[nonAsciiId]
                    : span.ToString();
                output.Add(new WordPieceToken(nonAsciiId, tokStr, nStart, nEnd, IsContinuation: false));
            }
            else
            {
                output.Add(new WordPieceToken(UnkId, UnkToken, nStart, nEnd, IsContinuation: false));
            }

            pos += step;
        }
    }

    private static (string Text, int[] Starts, int[] Ends) ApplyReplaceRule(
        string norm, int[] normStarts, int[] normEnds, NormalizerReplaceRule rule)
    {
        var matches = new List<(int Index, int Length)>();
        if (rule.Literal is { Length: > 0 } lit)
        {
            int search = 0;
            while (search <= norm.Length - lit.Length)
            {
                int idx = norm.IndexOf(lit, search, StringComparison.Ordinal);
                if (idx < 0) break;
                matches.Add((idx, lit.Length));
                search = idx + lit.Length;
            }
        }
        else if (rule.Pattern is { } rx)
        {
            foreach (Match m in rx.Matches(norm))
            {
                if (m.Length > 0)
                    matches.Add((m.Index, m.Length));
            }
        }

        if (matches.Count == 0)
            return (norm, normStarts, normEnds);

        var outChars = new List<char>(norm.Length);
        var outStarts = new List<int>(norm.Length);
        var outEnds = new List<int>(norm.Length);

        int cursor = 0;
        foreach (var (mIndex, mLen) in matches)
        {
            for (int k = cursor; k < mIndex; k++)
            {
                outChars.Add(norm[k]);
                outStarts.Add(normStarts[k]);
                outEnds.Add(normEnds[k]);
            }

            int spanStart = normStarts[mIndex];
            int spanEnd = normEnds[mIndex + mLen - 1];
            for (int k = 0; k < rule.Replacement.Length; k++)
            {
                outChars.Add(rule.Replacement[k]);
                outStarts.Add(spanStart);
                outEnds.Add(spanEnd);
            }

            cursor = mIndex + mLen;
        }

        for (int k = cursor; k < norm.Length; k++)
        {
            outChars.Add(norm[k]);
            outStarts.Add(normStarts[k]);
            outEnds.Add(normEnds[k]);
        }

        return (new string(outChars.ToArray()), outStarts.ToArray(), outEnds.ToArray());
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
