using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using VibeSuperTonic.Core.Text;

namespace VibeSuperTonic.Core.Synthesis.Phonon;

/// <summary>
/// Pure-C# English text preprocessor, normalizer, and sub-chunker for Phonon 31M.
///
/// <para>Combines optional <see cref="SpeechNumberNormalizer"/> expansion (currency,
/// percentages, versions, units, ordinals, numbers) with an exact port of the 191-step
/// HuggingFace <c>tokenizer.json</c> normalizer from <c>onnx-community/phonon-31m-en-ONNX</c>
/// so <see cref="UnigramTokenizer"/> produces 100% token-ID parity with upstream Python.</para>
/// </summary>
public static class PhononTextPreprocessor
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private static readonly Dictionary<char, char> CharFoldMap = BuildCharFoldMap();
    private static readonly Dictionary<char, char> CapitalizeMap = BuildCapitalizeMap();

    // Rules 81..86 from onnx-community/phonon-31m-en-ONNX tokenizer.json
    private static readonly Regex ColonSemiParenRx = new(
        @"(?<!\S):|:(?!\S)|[;()]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex PunctBeforeDotCommaRx = new(
        @"(?:\s|[!()*,\-./:;<=>?\[\\\]^_`{|}~]|(?<![0-9])\$)+(?=[.,])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex MultiSpaceRx = new(
        @"\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex TrailingQuotesRx = new(
        "\"+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex TrailingApostropheAfterPunctRx = new(
        @"(?<=[.!?,;])'$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>
    /// Prepare English text for Phonon tokenization: strips reserved audio marker strings,
    /// optionally expands numbers/currency/units via <see cref="SpeechNumberNormalizer"/>,
    /// and applies the exact upstream <c>tokenizer.json</c> normalizer (excluding the leading
    /// <c>▁</c> metaspace, which <see cref="UnigramTokenizer.Encode"/> prepends automatically).
    /// </summary>
    public static string Normalize(string text, bool expandNumbers = true)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        string cleaned = StripAudioMarkers(text);
        if (string.IsNullOrWhiteSpace(cleaned))
            return "";

        if (expandNumbers)
            cleaned = SpeechNumberNormalizer.Normalize(cleaned, out _, language: "en");

        return ApplyTokenizerNormalizer(cleaned);
    }

    /// <summary>
    /// Apply ONLY the exact upstream <c>tokenizer.json</c> normalizer (rules 0..189),
    /// without <see cref="SpeechNumberNormalizer"/>. Used both by <see cref="Normalize"/>
    /// and by parity tests comparing directly against HuggingFace <c>tokenizers</c>.
    /// </summary>
    public static string ApplyTokenizerNormalizer(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        // Single Rune pass implementing rules 0..78 (quotes, dashes, Latin accents, subscripts),
        // rule 79 (symbols/emojis/controls/whitespace -> single ASCII space), and rule 80 ('…' -> '.').
        var sb = new StringBuilder(text.Length + 4);
        bool inSpaceRun = false;

        foreach (Rune rune in text.EnumerateRunes())
        {
            if (IsRule79SpaceChar(rune))
            {
                if (!inSpaceRun)
                {
                    sb.Append(' ');
                    inSpaceRun = true;
                }
                continue;
            }

            inSpaceRun = false;

            if (rune.Value == '\u2026')
            {
                sb.Append('.');
                continue;
            }

            if (rune.IsBmp && CharFoldMap.TryGetValue((char)rune.Value, out char folded))
            {
                sb.Append(folded);
                continue;
            }

            sb.Append(rune.ToString());
        }

        string s = sb.ToString();
        if (s.Length == 0)
            return "";

        // Rules 81..87
        s = ColonSemiParenRx.Replace(s, ", ");
        s = PunctBeforeDotCommaRx.Replace(s, "");
        s = MultiSpaceRx.Replace(s, " ");
        s = s.Trim();
        if (s.Length == 0)
            return "";

        s = TrailingQuotesRx.Replace(s, "");
        s = TrailingApostropheAfterPunctRx.Replace(s, "");
        s = s.Trim();
        if (s.Length == 0)
            return "";

        // Rules 88..188: capitalize first char if in upstream lowercase table.
        if (CapitalizeMap.TryGetValue(s[0], out char upper))
            s = upper + s[1..];

        // Rule 189: append '.' if ending in [\p{Alphabetic}\p{N}].
        if (EndsWithAlphabeticOrNumber(s))
            s += ".";

        return s;
    }

    /// <summary>Remove reserved Phonon special marker strings before tokenization.</summary>
    public static string StripAudioMarkers(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (!text.Contains("<|audio_", StringComparison.Ordinal))
            return text;

        return text
            .Replace(PhononConstants.AudioPromptToken, "", StringComparison.Ordinal)
            .Replace(PhononConstants.AudioBosToken, "", StringComparison.Ordinal)
            .Replace(PhononConstants.AudioLatentToken, "", StringComparison.Ordinal);
    }

    /// <summary>
    /// Encode normalized text with <paramref name="tokenizer"/> into Phonon <c>input_ids</c>.
    /// </summary>
    public static int[] Encode(UnigramTokenizer tokenizer, string text, bool expandNumbers = true)
    {
        ArgumentNullException.ThrowIfNull(tokenizer);
        string normalized = Normalize(text, expandNumbers);
        if (normalized.Length == 0)
            return [];

        return tokenizer.Encode(normalized, addBos: false, addEos: false);
    }

    /// <summary>
    /// Split text into sentence/clause-aligned sub-chunks of at most <paramref name="maxTokens"/>
    /// tokens, matching upstream <c>PocketTTSProcessor.split_text</c> so long paragraphs never
    /// overflow Phonon's per-utterance conditioning horizon.
    /// </summary>
    public static IReadOnlyList<string> SplitSubChunks(
        string text,
        UnigramTokenizer tokenizer,
        int maxTokens = PhononConstants.MaxTokensPerSubChunk,
        bool expandNumbers = true)
    {
        ArgumentNullException.ThrowIfNull(tokenizer);
        if (maxTokens < 1)
            throw new ArgumentOutOfRangeException(nameof(maxTokens), maxTokens, "maxTokens must be >= 1.");

        string normalized = Normalize(text, expandNumbers);
        if (normalized.Length == 0)
            return [];

        int[] allIds = tokenizer.Encode(normalized, addBos: false, addEos: false);
        if (allIds.Length == 0)
            return [];
        if (allIds.Length <= maxTokens)
            return [normalized];

        var sentenceEndIds = CollectBoundaryIds(tokenizer, [".", "!", "...", "?"]);
        var clauseEndIds = CollectBoundaryIds(tokenizer, [",", ";", ":"]);

        var sentences = SplitAfter(allIds, tokenizer, sentenceEndIds, skipDecimalPoints: true);
        var segments = new List<int[]>(sentences.Count);
        foreach (int[] sentence in sentences)
        {
            if (sentence.Length > maxTokens && clauseEndIds.Count > 0)
                segments.AddRange(SplitAfter(sentence, tokenizer, clauseEndIds, skipDecimalPoints: false));
            else
                segments.Add(sentence);
        }

        // Hard-cap any pathological unpunctuated single segment > maxTokens * 2.
        var bounded = new List<int[]>(segments.Count);
        foreach (int[] seg in segments)
        {
            if (seg.Length <= maxTokens)
            {
                bounded.Add(seg);
                continue;
            }

            for (int off = 0; off < seg.Length; off += maxTokens)
            {
                int len = Math.Min(maxTokens, seg.Length - off);
                var slice = new int[len];
                Array.Copy(seg, off, slice, 0, len);
                bounded.Add(slice);
            }
        }

        var chunks = new List<string>();
        var current = new StringBuilder();
        int currentLen = 0;

        foreach (int[] seg in bounded)
        {
            if (currentLen > 0 && currentLen + seg.Length > maxTokens)
            {
                string flushed = current.ToString().Trim();
                if (flushed.Length > 0) chunks.Add(flushed);
                current.Clear();
                currentLen = 0;
            }

            string piece = tokenizer.Decode(seg, skipSpecialTokens: true).Trim();
            if (piece.Length == 0) continue;

            if (current.Length > 0) current.Append(' ');
            current.Append(piece);
            currentLen += seg.Length;
        }

        if (current.Length > 0)
        {
            string flushed = current.ToString().Trim();
            if (flushed.Length > 0) chunks.Add(flushed);
        }

        return chunks;
    }

    /// <summary>
    /// Compute upstream tail frames retained after EOS based on word count
    /// (<see cref="PhononConstants.FramesAfterEosShortText"/> for &lt;= 4 words, else
    /// <see cref="PhononConstants.FramesAfterEosDefault"/>).
    /// </summary>
    public static int ComputeFramesAfterEos(string normalizedText)
    {
        if (string.IsNullOrWhiteSpace(normalizedText))
            return PhononConstants.FramesAfterEosShortText;

        int words = 0;
        bool inWord = false;
        foreach (char c in normalizedText)
        {
            if (char.IsWhiteSpace(c))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                words++;
            }
        }

        return words <= PhononConstants.ShortTextMaxWords
            ? PhononConstants.FramesAfterEosShortText
            : PhononConstants.FramesAfterEosDefault;
    }

    /// <summary>
    /// Compute the effective maximum frame budget for one sub-chunk:
    /// <c>min(maxFramesCap, ceil((textTokenCount / 3.0 + 2.0) * 12.5))</c>, clamped to <c>&gt;= 1</c>.
    /// </summary>
    public static int ComputeFrameBudget(int textTokenCount, int maxFramesCap)
    {
        int cap = maxFramesCap > 0 ? maxFramesCap : PhononConstants.DefaultMaxFrames;
        int tokens = Math.Max(1, textTokenCount);
        int natural = (int)Math.Ceiling((tokens / 3.0 + 2.0) * PhononConstants.FrameRate);
        return Math.Clamp(Math.Min(cap, natural), 1, cap);
    }

    private static HashSet<int> CollectBoundaryIds(UnigramTokenizer tokenizer, string[] pieces)
    {
        var set = new HashSet<int>();
        foreach (string piece in pieces)
        {
            if (tokenizer.TryGetTokenId(piece, out int id) && id != tokenizer.UnkId)
                set.Add(id);
        }
        return set;
    }

    private static List<int[]> SplitAfter(
        int[] ids,
        UnigramTokenizer tokenizer,
        HashSet<int> boundaries,
        bool skipDecimalPoints)
    {
        var segments = new List<int[]>();
        int start = 0;
        for (int i = 1; i < ids.Length; i++)
        {
            if (!boundaries.Contains(ids[i - 1]) || boundaries.Contains(ids[i]))
                continue;
            if (skipDecimalPoints && IsDecimalPoint(ids, i, tokenizer))
                continue;

            int len = i - start;
            var slice = new int[len];
            Array.Copy(ids, start, slice, 0, len);
            segments.Add(slice);
            start = i;
        }

        int tailLen = ids.Length - start;
        var tail = new int[tailLen];
        Array.Copy(ids, start, tail, 0, tailLen);
        segments.Add(tail);
        return segments;
    }

    private static bool IsDecimalPoint(int[] ids, int idx, UnigramTokenizer tokenizer)
    {
        int pStart = Math.Max(0, idx - 5);
        int sLen = Math.Min(5, ids.Length - idx);
        string prefix = tokenizer.Decode(ids.AsSpan(pStart, idx - pStart), skipSpecialTokens: true);
        string suffix = tokenizer.Decode(ids.AsSpan(idx, sLen), skipSpecialTokens: true);
        return prefix.Length >= 2
               && prefix[^1] == '.'
               && char.IsDigit(prefix[^2])
               && suffix.Length >= 1
               && char.IsDigit(suffix[0]);
    }

    private static bool EndsWithAlphabeticOrNumber(string s)
    {
        if (s.Length == 0) return false;
        Rune last;
        if (s.Length >= 2 && char.IsLowSurrogate(s[^1]) && char.IsHighSurrogate(s[^2]))
            last = new Rune(s[^2], s[^1]);
        else if (!Rune.TryCreate(s[^1], out last))
            return false;

        UnicodeCategory cat = Rune.GetUnicodeCategory(last);
        return cat is UnicodeCategory.UppercaseLetter
            or UnicodeCategory.LowercaseLetter
            or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter
            or UnicodeCategory.OtherLetter
            or UnicodeCategory.LetterNumber
            or UnicodeCategory.DecimalDigitNumber
            or UnicodeCategory.OtherNumber;
    }

    private static bool IsRule79SpaceChar(Rune rune)
    {
        int v = rune.Value;
        // Fast path for common ASCII.
        if (v < 0x80)
        {
            return v <= 0x1F || v == 0x7F
                   || v is ' ' or '\t' or '\n' or '\r' or '\f' or '\v'
                   || v is '*' or '[' or ']' or '{' or '}';
        }

        if (v is 0x2013 or 0x2014           // – —
            or 0x2022 or 0x2023 or 0x25E6 or 0x00B7 // • ‣ ◦ ·
            or 0x2192 or 0x2190 or 0x2191 or 0x2193 // → ← ↑ ↓
            or 0x27A1 or 0x279C             // ➡ ➜
            or 0xFE0F or 0x200D)            // variation selector-16, ZWJ
        {
            return true;
        }

        if ((v >= 0x1F000 && v <= 0x1FAFF)
            || (v >= 0x2600 && v <= 0x27BF)
            || (v >= 0x2B00 && v <= 0x2BFF))
        {
            return true;
        }

        UnicodeCategory cat = Rune.GetUnicodeCategory(rune);
        return cat == UnicodeCategory.Control || Rune.IsWhiteSpace(rune);
    }

    private static Dictionary<char, char> BuildCharFoldMap()
    {
        var map = new Dictionary<char, char>(512);

        void Add(string chars, char replacement)
        {
            foreach (char c in chars)
                map[c] = replacement;
        }

        // Rules 0..52 (exact character sets from onnx-community/phonon-31m-en-ONNX tokenizer.json)
        Add("»«‹›“”„‟″‶⹂❝❞❠〝〞〟＂", '"');
        Add("‘’‚‛′‵❛❜❟＇ʼʻʹ´`", '\'');
        Add("‐‑‒―", '-');
        Add("ÌĨĪĬĮİǏȈȊḬḮỈỊ", 'I');
        Add("ÒŌŎŐƠǑǪǬȌȎȪȬȮȰṌṎṐṒỌỎỐỒỔỖỘỚỜỞỠỢ", 'O');
        Add("ÝŶŸȲẎỲỴỶỸ", 'Y');
        Add("ìĩīĭįǐȉȋḭḯỉị", 'i');
        Add("òōŏőơǒǫǭȍȏȫȭȯȱṍṏṑṓọỏốồổỗộớờởỡợ", 'o');
        Add("ýÿŷȳẏẙỳỵỷỹ", 'y');
        Add("ĀĂĄǍǞǠǺȀȂȦḀẠẢẤẦẨẪẬẮẰẲẴẶ", 'A');
        Add("āăąǎǟǡǻȁȃȧḁạảấầẩẫậắằẳẵặ", 'a');
        Add("ĆĈĊČḈ", 'C');
        Add("ćĉċčḉ", 'c');
        Add("ĎḊḌḎḐḒ", 'D');
        Add("ďḋḍḏḑḓ", 'd');
        Add("ĒĔĖĘĚȄȆȨḔḖḘḚḜẸẺẼẾỀỂỄỆ", 'E');
        Add("ēĕėęěȅȇȩḕḗḙḛḝẹẻẽếềểễệ", 'e');
        Add("ĜĞĠĢǦǴḠ", 'G');
        Add("ĝğġģǧǵḡ", 'g');
        Add("ĤȞḢḤḦḨḪ", 'H');
        Add("ĥȟḣḥḧḩḫẖ", 'h');
        Add("Ĵ", 'J');
        Add("ĵǰ", 'j');
        Add("ĶǨḰḲḴ", 'K');
        Add("ķǩḱḳḵ", 'k');
        Add("ĹĻĽḶḸḺḼ", 'L');
        Add("ĺļľḷḹḻḽ", 'l');
        Add("ŃŅŇǸṄṆṈṊ", 'N');
        Add("ńņňǹṅṇṉṋ", 'n');
        Add("ŔŖŘȐȒṘṚṜṞ", 'R');
        Add("ŕŗřȑȓṙṛṝṟ", 'r');
        Add("ŚŜŞŠȘṠṢṤṦṨ", 'S');
        Add("śŝşšșṡṣṥṧṩ", 's');
        Add("ŢŤȚṪṬṮṰ", 'T');
        Add("ţťțṫṭṯṱẗ", 't');
        Add("ŨŪŬŮŰŲƯǓǕǗǙǛȔȖṲṴṶṸṺỤỦỨỪỬỮỰ", 'U');
        Add("ũūŭůűųưǔǖǘǚǜȕȗṳṵṷṹṻụủứừửữự", 'u');
        Add("ŴẀẂẄẆẈ", 'W');
        Add("ŵẁẃẅẇẉẘ", 'w');
        Add("ŹŻŽẐẒẔ", 'Z');
        Add("źżžẑẓẕ", 'z');
        Add("ḂḄḆ", 'B');
        Add("ḃḅḇ", 'b');
        Add("Ḟ", 'F');
        Add("ḟ", 'f');
        Add("ḾṀṂ", 'M');
        Add("ḿṁṃ", 'm');
        Add("ṔṖ", 'P');
        Add("ṕṗ", 'p');
        Add("ṼṾ", 'V');
        Add("ṽṿ", 'v');
        Add("ẊẌ", 'X');
        Add("ẋẍ", 'x');

        // Rules 53..78: Unicode subscripts
        map['₀'] = '0'; map['₁'] = '1'; map['₂'] = '2'; map['₃'] = '3'; map['₄'] = '4';
        map['₅'] = '5'; map['₆'] = '6'; map['₇'] = '7'; map['₈'] = '8'; map['₉'] = '9';
        map['₊'] = '+'; map['₋'] = '-';
        map['ₐ'] = 'a'; map['ₑ'] = 'e'; map['ₒ'] = 'o'; map['ₓ'] = 'x';
        map['ₕ'] = 'h'; map['ₖ'] = 'k'; map['ₗ'] = 'l'; map['ₘ'] = 'm';
        map['ₙ'] = 'n'; map['ₚ'] = 'p'; map['ₛ'] = 's'; map['ₜ'] = 't';
        map['ᵢ'] = 'i'; map['ⱼ'] = 'j';

        return map;
    }

    private static Dictionary<char, char> BuildCapitalizeMap()
    {
        const string lower = "abcdefghijklmnopqrstuvwxyzàáâãäåçèéêíñóôöøúüăđıłşšžưάέίαγδεηικλμνοπρςστυόабвгдежзийклмнопрстухчшыьюяі";
        const string upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZÀÁÂÃÄÅÇÈÉÊÍÑÓÔÖØÚÜĂĐIŁŞŠŽƯΆΈΊΑΓΔΕΗΙΚΛΜΝΟΠΡΣΣΤΥΌАБВГДЕЖЗИЙКЛМНОПРСТУХЧШЫЬЮЯІ";
        var map = new Dictionary<char, char>(lower.Length);
        for (int i = 0; i < lower.Length; i++)
            map[lower[i]] = upper[i];
        return map;
    }
}
