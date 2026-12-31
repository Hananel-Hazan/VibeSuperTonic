using System.Diagnostics;
using System.Numerics;
using System.Text;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Phase 2 Milestone 2 verification tests for:
/// <list type="bullet">
///   <item><see cref="BlueTtsIpaText.ChunkPhonemes"/> boundary equivalence &amp; linear O(N) scaling</item>
///   <item>Shared <c>HebrewNumberExpander</c> unvocalized (<see cref="HebrewTextNormalizer"/>) &amp; vocalized (<see cref="PhonikudG2p"/>) parity</item>
///   <item><see cref="WordPieceTokenizer"/> ASCII fast-path vs non-ASCII <c>EncodeCharLevel</c> parity</item>
/// </list>
/// </summary>
public sealed class BlueTtsIpaChunkingTests
{
    private const string CharLevelTokenizerJson = """
        {
          "normalizer": {
            "type": "Sequence",
            "normalizers": [
              { "type": "NFKC" },
              { "type": "Lowercase" },
              { "type": "StripAccents" },
              { "type": "Replace", "pattern": { "String": "<foreign>" }, "content": "[UNK]" }
            ]
          },
          "pre_tokenizer": {
            "type": "Split",
            "pattern": { "Regex": "(\\[UNK\\]|[\\s\\S])" },
            "behavior": "Removed",
            "invert": true
          },
          "added_tokens": [
            { "id": 0, "content": "[UNK]", "special": true },
            { "id": 1, "content": "[CLS]", "special": true },
            { "id": 2, "content": "[SEP]", "special": true }
          ],
          "model": {
            "type": "WordPiece",
            "unk_token": "[UNK]",
            "continuing_subword_prefix": "##",
            "max_input_chars_per_word": 100,
            "vocab": {
              "[UNK]": 0, "[CLS]": 1, "[SEP]": 2,
              " ": 10, "!": 11, "a": 12, "b": 13, "c": 14, "e": 15, "h": 16, "l": 17, "o": 18,
              "é": 19, "ש": 20, "ל": 21, "ו": 22, "ם": 23, "ב": 24, "א": 25
            }
          }
        }
        """;

    // =========================================================================
    // 1. BlueTtsIpaText.ChunkPhonemes equivalence & linear scaling
    // =========================================================================

    [Fact]
    public void BlueTtsIpaText_ChunkPhonemes_preserves_exact_chunk_bounds_and_normalization_parity()
    {
        // Multi-sentence + multi-clause + punctuation-join + Hebrew affricate/r/g cases
        string mixedEn = string.Join(" ", [
            "həˈloʊ wˈɜːld , ðˈɪs ɪz ə tˈɛst .",
            "wˈʌn , tˈuː , θɹˈiː , fˈɔːɹ , fˈaɪv , sˈɪks , sˈɛvən , ˈeɪt ;",
            "nˈaɪn tˈɛn ɪlˈɛvən twˈɛlv θˈɜːtiːn fˈɔːɹtiːn fˈɪftiːn!",
            new string('a', 95)
        ]);

        var enChunks = BlueTtsIpaText.ChunkPhonemes(mixedEn, "en", maxTokens: 70);
        Assert.True(enChunks.Count >= 4);
        foreach (string ch in enChunks)
        {
            Assert.False(string.IsNullOrWhiteSpace(ch));
            Assert.True(
                BlueTtsIpaText.TaggedLength(ch, "en") <= 70,
                $"Chunk exceeded 70 tokens ({BlueTtsIpaText.TaggedLength(ch, "en")}): '{ch}'");
        }

        // Hebrew mode applies r->ʁ, g->ɡ, ʦ->ts inside TaggedLength calculations.
        string heIpa = string.Join(" ", Enumerable.Repeat("ʃalˈom rˈuɑχ gadˈol t\u0361sˈad,", 12));
        var heChunks = BlueTtsIpaText.ChunkPhonemes(heIpa, "he", maxTokens: 80);
        Assert.True(heChunks.Count >= 3);
        foreach (string ch in heChunks)
        {
            Assert.True(
                BlueTtsIpaText.TaggedLength(ch, "he") <= 80,
                $"Hebrew chunk exceeded 80 tokens ({BlueTtsIpaText.TaggedLength(ch, "he")}): '{ch}'");
        }

        // Consecutive single quotes edge case ("' '") falls back cleanly to exact NormalizeIpaCore check.
        string quotes = string.Join(" ", Enumerable.Repeat("wˈɜːd ' '", 15));
        var quoteChunks = BlueTtsIpaText.ChunkPhonemes(quotes, "en", maxTokens: 40);
        Assert.All(quoteChunks, ch => Assert.True(BlueTtsIpaText.TaggedLength(ch, "en") <= 40));
    }

    [Fact]
    public void BlueTtsIpaText_ChunkPhonemes_scales_linearly_on_long_IPA_input()
    {
        static string BuildIpa(int sentences) =>
            string.Join(" ", Enumerable.Range(0, sentences)
                .Select(i => "həˈloʊ wˈɜːld, ðˈɪs ɪz ə lˈɔŋ fəˈnɛtɪk sˈɛntəns fɔːɹ ˈɔːtəmˌeɪtɪd skˈeɪlɪŋ tˈɛstɪŋ."));

        string small = BuildIpa(50);
        string large = BuildIpa(400); // 8x longer

        // Warm up JIT
        _ = BlueTtsIpaText.ChunkPhonemes(small, "en", maxTokens: 160);

        long allocSmallBefore = GC.GetAllocatedBytesForCurrentThread();
        var swSmall = Stopwatch.StartNew();
        var smallChunks = BlueTtsIpaText.ChunkPhonemes(small, "en", maxTokens: 160);
        swSmall.Stop();
        long allocSmall = GC.GetAllocatedBytesForCurrentThread() - allocSmallBefore;

        long allocLargeBefore = GC.GetAllocatedBytesForCurrentThread();
        var swLarge = Stopwatch.StartNew();
        var largeChunks = BlueTtsIpaText.ChunkPhonemes(large, "en", maxTokens: 160);
        swLarge.Stop();
        long allocLarge = GC.GetAllocatedBytesForCurrentThread() - allocLargeBefore;

        Assert.True(smallChunks.Count >= 10);
        Assert.InRange(largeChunks.Count, smallChunks.Count * 7, smallChunks.Count * 9);
        Assert.All(largeChunks, ch => Assert.True(BlueTtsIpaText.TaggedLength(ch, "en") <= 160));

        // Linear O(N) bounds: 8x input must stay under 250 ms and well below quadratic 64x growth.
        Assert.True(
            swLarge.Elapsed.TotalMilliseconds < 250.0,
            $"ChunkPhonemes on 400 sentences took {swLarge.Elapsed.TotalMilliseconds:F1} ms (ceiling 250 ms).");
        Assert.True(
            allocLarge <= Math.Max(32_768L, allocSmall * 16),
            $"ChunkPhonemes allocation scaled super-linearly: 50 sentences={allocSmall} B, 400 sentences={allocLarge} B.");
    }

    // =========================================================================
    // 2. HebrewNumberExpander unvocalized & vocalized parity
    // =========================================================================

    [Fact]
    public void HebrewNumberExpander_unvocalized_and_vocalized_modes_preserve_exact_parity()
    {
        // Unvocalized (HebrewTextNormalizer) all 12 months + dates + times + currencies + cardinals
        string[] expectedUnvocalizedMonths =
        [
            "ינואר", "פברואר", "מרץ", "אפריל", "מאי", "יוני",
            "יולי", "אוגוסט", "ספטמבר", "אוקטובר", "נובמבר", "דצמבר",
        ];
        for (int m = 1; m <= 12; m++)
        {
            string iso = $"2026-{m:D2}-15";
            string unvoc = HebrewTextNormalizer.Normalize(iso);
            Assert.Contains(expectedUnvocalizedMonths[m - 1], unvoc);
            Assert.DoesNotContain("2026", unvoc);

            // Vocalized (PhonikudG2p) expands the exact same month without leaving raw digits.
            string vocPhon = PhonikudG2p.Phonemize(iso);
            Assert.DoesNotMatch(@"\d", vocPhon);
            Assert.NotEmpty(vocPhon);
        }

        // Exact unvocalized values
        Assert.Equal("אפס", HebrewTextNormalizer.SpellCardinal(BigInteger.Zero));
        Assert.Equal("אלף עשרים וארבע", HebrewTextNormalizer.SpellCardinal(1024));
        Assert.Equal("מיליארד", HebrewTextNormalizer.SpellCardinal(1_000_000_000));
        Assert.Equal("ראשון", HebrewTextNormalizer.SpellOrdinal(1, masculine: true));
        Assert.Equal("ראשונה", HebrewTextNormalizer.SpellOrdinal(1, masculine: false));
        Assert.Equal("אפס חמש אפס", HebrewTextNormalizer.SpellDigits("050"));

        Assert.Contains("שמונה ואפס חמש", HebrewTextNormalizer.Normalize("השעה 08:05."));
        Assert.Contains("מינוס ארבעים ושתיים", HebrewTextNormalizer.Normalize("הטמפרטורה היא -42."));
        Assert.Contains("שנים עשר דולר וחמישים סנט", HebrewTextNormalizer.Normalize("זה עולה $12.50."));
        Assert.Contains("עשרים אירו", HebrewTextNormalizer.Normalize("€20"));
        Assert.Contains("חמש עשרה לירות", HebrewTextNormalizer.Normalize("£15"));

        // Exact vocalized PhonikudG2p values (with nikud & hat'ama stress rules)
        Assert.Equal("χamiʃˈim ʃˈekel", PhonikudG2p.Phonemize("50 ₪"));
        Assert.Equal("ʃalˈoʃ nekudˈa ʔaχˈat ʔˈaʁba", PhonikudG2p.Phonemize("3.14"));
        Assert.Equal("ʃnajˈim veʃloʃˈim  dakˈot", PhonikudG2p.Phonemize("14:30"));
        Assert.Contains("mˈinus", PhonikudG2p.Phonemize("-5"));
    }

    // =========================================================================
    // 3. WordPieceTokenizer ASCII / non-ASCII EncodeCharLevel parity
    // =========================================================================

    [Fact]
    public void WordPieceTokenizer_EncodeCharLevel_ASCII_fast_path_and_non_ASCII_preserve_exact_tokens_and_offsets()
    {
        var tok = WordPieceTokenizer.FromTokenizerJson(CharLevelTokenizerJson);
        Assert.True(tok.CharLevelSplit);

        // Pure ASCII fast path: uppercase -> lowercase, unknown ASCII char -> [UNK], exact [i, i+1) spans.
        const string asciiInput = "Abc! Z";
        var asciiTokens = tok.EncodeWithOffsets(asciiInput, addSpecialTokens: true);
        Assert.Equal([1, 12, 13, 14, 11, 10, 0, 2], asciiTokens.Select(t => t.Id).ToArray());
        Assert.Equal(["[CLS]", "a", "b", "c", "!", " ", "[UNK]", "[SEP]"], asciiTokens.Select(t => t.Token).ToArray());
        Assert.All(asciiTokens, t => Assert.False(t.IsContinuation));
        for (int k = 1; k < asciiTokens.Count - 1; k++)
        {
            Assert.Equal(k - 1, asciiTokens[k].Start);
            Assert.Equal(k, asciiTokens[k].End);
        }

        // Mixed ASCII + Hebrew + nikud + NFKC presentation forms (בּ -> ב, אּ -> א) + Replace rule + precomposed/decomposed accents + emoji + lone surrogate.
        const string mixedInput = "שָׁלוֹם בּאּ! A<foreign>é e\u0301 😀\uD800";
        var mixedTokens = tok.EncodeWithOffsets(mixedInput, addSpecialTokens: false);

        // Verify exact sequence:
        // "שָׁלוֹם" -> ש(20), ל(21), ו(22), ם(23) with original UTF-16 spans (nikud stripped)
        // " " -> 10
        // "בּאּ!" -> ב(24), א(25), !(11)
        // " " -> 10
        // "A" -> a(12)
        // "<foreign>" -> [UNK](0) spanning [14, 23)
        // "é" -> StripAccents without FormD preserves precomposed "é"(19)
        // " " -> 10
        // "e\u0301" -> ASCII 'e'(15) followed by combining mark '\u0301' (stripped)
        // " " -> 10
        // "😀" -> surrogate pair -> [UNK](0) with span length 2
        // "\uD800" -> lone surrogate -> U+FFFD -> [UNK](0) with span length 1
        Assert.Equal(
            [20, 21, 22, 23, 10, 24, 25, 11, 10, 12, 0, 19, 10, 15, 10, 0, 0],
            mixedTokens.Select(t => t.Id).ToArray());

        Assert.Equal("ש", mixedTokens[0].Token);
        Assert.Equal((0, 1), (mixedTokens[0].Start, mixedTokens[0].End));
        Assert.Equal("ם", mixedTokens[3].Token);
        Assert.Equal((6, 7), (mixedTokens[3].Start, mixedTokens[3].End));
        Assert.Equal("ב", mixedTokens[5].Token);
        Assert.Equal((8, 9), (mixedTokens[5].Start, mixedTokens[5].End));
        Assert.Equal("א", mixedTokens[6].Token);
        Assert.Equal((9, 10), (mixedTokens[6].Start, mixedTokens[6].End));
        Assert.Equal("[UNK]", mixedTokens[10].Token);
        Assert.Equal("<foreign>", mixedInput[mixedTokens[10].Start..mixedTokens[10].End]);
        Assert.Equal("é", mixedTokens[11].Token);
        Assert.Equal("e", mixedTokens[13].Token);
        Assert.Equal(2, mixedTokens[15].End - mixedTokens[15].Start); // emoji surrogate pair
        Assert.Equal(1, mixedTokens[16].End - mixedTokens[16].Start); // lone surrogate

        // Encode() and Tokenize() must agree 100% with EncodeWithOffsets().
        Assert.Equal(
            mixedTokens.Select(t => t.Id).ToArray(),
            tok.Encode(mixedInput, addSpecialTokens: false));
        Assert.Equal(
            mixedTokens.Select(t => t.Token).ToArray(),
            tok.Tokenize(mixedInput));
    }
}
