using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

public sealed class Stage2KokoroTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-stage2-core-{Guid.NewGuid():N}");

    public Stage2KokoroTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // --------------------------------------------------------- KokoroVocab & Normalizer

    [Fact]
    public void KokoroVocab_normalizes_languages_maps_espeak_safely_and_excludes_zh_ja_from_espeak()
    {
        Assert.Equal(24000, KokoroVocab.SampleRate);
        Assert.Equal(510, KokoroVocab.MaxPhonemeTokens);
        Assert.Equal(0L, KokoroVocab.SymbolToId['$']);
        Assert.Equal(16L, KokoroVocab.SymbolToId[' ']);
        Assert.Equal(17L, KokoroVocab.SymbolToId['\u0303']);
        Assert.Equal(78L, KokoroVocab.SymbolToId['ç']);
        Assert.Equal(169L, KokoroVocab.SymbolToId['↓']);
        Assert.Equal(171L, KokoroVocab.SymbolToId['→']);
        Assert.Equal(172L, KokoroVocab.SymbolToId['↗']);
        Assert.Equal(173L, KokoroVocab.SymbolToId['↘']);

        // Verified espeak_SetVoiceByName names on shipped espeak-ng 1.52.0-229:
        // en-gb -> "en", fr-fr -> "fr", and zh/ja MUST be null (never espeak!).
        Assert.Equal("en-us", KokoroVocab.EspeakVoiceFor("en-us"));
        Assert.Equal("en", KokoroVocab.EspeakVoiceFor("en-gb"));
        Assert.Equal("es", KokoroVocab.EspeakVoiceFor("es"));
        Assert.Equal("fr", KokoroVocab.EspeakVoiceFor("fr-fr"));
        Assert.Equal("fr", KokoroVocab.EspeakVoiceFor("fr"));
        Assert.Equal("hi", KokoroVocab.EspeakVoiceFor("hi"));
        Assert.Equal("it", KokoroVocab.EspeakVoiceFor("it"));
        Assert.Equal("pt-br", KokoroVocab.EspeakVoiceFor("pt-br"));
        Assert.Null(KokoroVocab.EspeakVoiceFor("zh"));
        Assert.Null(KokoroVocab.EspeakVoiceFor("zh-CN"));
        Assert.Null(KokoroVocab.EspeakVoiceFor("ja"));
        Assert.Null(KokoroVocab.EspeakVoiceFor("ja-JP"));

        Assert.Equal("en-us", KokoroVocab.LanguageFromVoiceId("kokoro:af_heart"));
        Assert.Equal("en-gb", KokoroVocab.LanguageFromVoiceId("bf_emma"));
        Assert.Equal("zh", KokoroVocab.LanguageFromVoiceId("zf_xiaobei"));
        Assert.Equal("ja", KokoroVocab.LanguageFromVoiceId("jf_alpha"));
    }

    [Fact]
    public void KokoroTextNormalizer_recomposes_cedilla_preserves_nasal_tilde_and_maps_diphthongs()
    {
        // EspeakPhonemizer NFD-splits 'ç' into 'c' + U+0327; normalizer must restore 'ç' (id 78)
        // while keeping nasal tilde U+0303 (id 17) decomposed!
        string fr = KokoroTextNormalizer.ConvertEspeakIpa("bɔ\u0303ʒˈuʁ c\u0327a", "fr-fr");
        Assert.Contains('\u0303', fr);
        Assert.Contains('ç', fr);
        Assert.DoesNotContain('\u0327', fr);

        string us = KokoroTextNormalizer.ConvertEspeakIpa("həlˈoʊ wˈɜːld tʃˈɛk dʒˈʌdʒ hˌaʊ tədˈeɪ", "en-us");
        Assert.Contains('O', us);
        Assert.Contains('ʧ', us);
        Assert.Contains('ʤ', us);
        Assert.Contains('W', us);
        Assert.Contains('A', us);
        Assert.Contains("ɜɹ", us);

        string gb = KokoroTextNormalizer.ConvertEspeakIpa("həlˈəʊ kwˈaɪt", "en-gb");
        Assert.Contains('Q', gb);
        Assert.Contains('I', gb);
    }

    [Fact]
    public void KokoroVocab_voice_style_loader_selects_and_clamps_vectors_and_rejects_corrupt_sizes()
    {
        // Build a synthetic 4-row style pack (4 * 256 * 4 = 4096 bytes) where row r is filled with (r + 1f).
        var raw = new byte[4 * KokoroVocab.StyleDim * sizeof(float)];
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < KokoroVocab.StyleDim; c++)
            {
                BitConverter.TryWriteBytes(raw.AsSpan((r * KokoroVocab.StyleDim + c) * 4, 4), (float)(r + 1));
            }
        }

        float[] pack = KokoroVocab.ParseVoiceStyle(raw, "test.bin");
        Assert.Equal(4 * KokoroVocab.StyleDim, pack.Length);
        Assert.Equal(1f, KokoroVocab.SelectStyleVector(pack, phonemeTokenCount: 1)[0]);
        Assert.Equal(3f, KokoroVocab.SelectStyleVector(pack, phonemeTokenCount: 3)[0]);
        // Clamps safely past the end of the style pack rather than throwing IndexOutOfRangeException.
        Assert.Equal(4f, KokoroVocab.SelectStyleVector(pack, phonemeTokenCount: 510)[0]);

        // Truncated or misaligned .bin throws InvalidDataException.
        Assert.Throws<InvalidDataException>(() => KokoroVocab.ParseVoiceStyle(new byte[100], "bad.bin"));
        Assert.Throws<InvalidDataException>(() => KokoroVocab.ParseVoiceStyle(new byte[KokoroVocab.MinStylePackBytes + 3], "bad2.bin"));
    }

    // ---------------------------- >510-token Sub-Chunking & SilenceSeconds Offset Mapping

    [Fact]
    public void KokoroChunker_splits_over_510_tokens_on_waterfall_boundaries_and_offset_maps_SilenceSeconds()
    {
        // Construct a chunk with 120 words (~680 phoneme tokens) across sentences.
        var sb = new StringBuilder();
        var tokens = new List<KokoroPhonemeToken>();
        for (int i = 0; i < 120; i++)
        {
            if (i > 0) sb.Append(' ');
            int offset = sb.Length;
            string word = $"word{i:D3}";
            sb.Append(word);
            bool endSentence = (i + 1) % 10 == 0;
            tokens.Add(new KokoroPhonemeToken(word, offset, word.Length, "wˈɜɹd", HasTrailingSpace: !endSentence, IsWord: true));
            if (endSentence)
            {
                int pOff = sb.Length;
                sb.Append('.');
                tokens.Add(new KokoroPhonemeToken(".", pOff, 1, ".", HasTrailingSpace: i < 119, IsWord: false));
            }
        }

        var subChunks = KokoroChunker.Split(tokens);
        Assert.True(subChunks.Count >= 2, $"Expected >= 2 sub-chunks for >510 tokens, got {subChunks.Count}");
        foreach (var sc in subChunks)
        {
            Assert.InRange(sc.PhonemeIds.Length, 1, KokoroVocab.MaxPhonemeTokens);
            Assert.Equal(sc.PhonemeIds.Length + 2, sc.PaddedInputIds.Length);
            Assert.Equal(KokoroVocab.PadTokenId, sc.PaddedInputIds[0]);
            Assert.Equal(KokoroVocab.PadTokenId, sc.PaddedInputIds[^1]);
        }

        // First sub-chunk should break cleanly right after a sentence-ending '.' token!
        Assert.Equal(KokoroVocab.SymbolToId['.'], subChunks[0].PhonemeIds[^1]);

        // Map dynamic durations across all sub-chunks with SilenceSeconds = 0.3f (7200 samples at 24 kHz).
        const int silenceSamples = 7200;
        var allTimings = new List<WordTiming>();
        int sampleOffset = 0;
        var subChunkStartOffsets = new List<int>();
        var subChunkWordStartCounts = new List<int>();

        for (int s = 0; s < subChunks.Count; s++)
        {
            if (s > 0) sampleOffset += silenceSamples;
            subChunkStartOffsets.Add(sampleOffset);
            subChunkWordStartCounts.Add(allTimings.Count);

            var sc = subChunks[s];
            // Synthetic durations: BOS=4 frames, each token=2 frames, EOS=3 frames.
            var durs = new float[sc.PaddedInputIds.Length];
            durs[0] = 4.0f;
            for (int k = 1; k < durs.Length - 1; k++) durs[k] = 2.0f;
            durs[^1] = 3.0f;

            int wfLen = (int)durs.Sum(d => Math.Max(1, Math.Round(d, MidpointRounding.ToEven))) * KokoroVocab.SamplesPerDurationFrame;
            KokoroTimingMapper.AppendSubChunkTimings(sc, durs, wfLen, sampleOffset, allTimings);
            sampleOffset += wfLen;
        }

        Assert.Equal(120, allTimings.Count);

        // Verify exact UTF-16 chunk-local offsets and strictly monotonic frames across the silence gap.
        string fullText = sb.ToString();
        int prevStart = -1;
        for (int i = 0; i < allTimings.Count; i++)
        {
            var wt = allTimings[i];
            Assert.Equal($"word{i:D3}", fullText.Substring(wt.CharOffset, wt.CharLength));
            Assert.True(wt.StartFrame >= prevStart, $"Non-monotonic StartFrame at word {i}");
            Assert.True(wt.EndFrame > wt.StartFrame, $"Empty duration at word {i}");
            prevStart = wt.StartFrame;
        }

        // First word of sub-chunk 1 must start at subChunkStartOffsets[1] + BOS(4)*600 (accounting for SilenceSeconds!).
        int secondSubFirstWordIdx = subChunkWordStartCounts[1];
        int expectedSub1FirstStart = subChunkStartOffsets[1] + 4 * KokoroVocab.SamplesPerDurationFrame;
        Assert.Equal(expectedSub1FirstStart, allTimings[secondSubFirstWordIdx].StartFrame);
        // And gap between last word of sub-chunk 0 and first word of sub-chunk 1 MUST include >= silenceSamples!
        int gapAcrossSubChunks = allTimings[secondSubFirstWordIdx].StartFrame - allTimings[secondSubFirstWordIdx - 1].EndFrame;
        Assert.True(gapAcrossSubChunks >= silenceSamples, $"Expected gap >= {silenceSamples}, got {gapAcrossSubChunks}");
    }

    [Fact]
    public void KokoroChunker_hard_splits_pathological_single_token_exceeding_510_phonemes_without_duplicating_timings()
    {
        string hugePhon = new('a', 1200);
        var tokens = new[] { new KokoroPhonemeToken("superlong", 0, 9, hugePhon, false, IsWord: true) };
        var subChunks = KokoroChunker.Split(tokens);

        Assert.Equal(3, subChunks.Count);
        Assert.All(subChunks, sc => Assert.InRange(sc.PhonemeIds.Length, 1, KokoroVocab.MaxPhonemeTokens));
        // Only the first piece is marked IsWord=true so highlighting does not fire 3 duplicate word events.
        Assert.Equal(1, subChunks.SelectMany(sc => sc.Tokens).Count(t => t.IsWord));
    }

    // ------------------ DSP WordTiming Drift Test (<= 1 ms under Trim+Pitch+Stretch+Resample)

    [Fact]
    public void Kokoro_WordTiming_drift_under_TrimLeadingSilence_PitchPlus3_Stretch14_Resample24kTo441k_is_within_1ms()
    {
        // Build a synthetic 24 kHz PCM waveform with:
        //   - 4800 samples (200 ms) of leading silence (to force TrimLeadingSilence to shift every frame!)
        //   - 4 words with deliberately NON-UNIFORM durations (e.g. a very long pause between word 1 and word 2
        //     so proportional placement would drift by >200 ms, proving exact Kokoro timings are actually used!)
        //   - 3600 samples (150 ms) of trailing silence
        const int srcRate = 24000;
        const int dstRate = 44100;
        const int leadSilence = 4800; // 200 ms
        const int speechLen = 48000;  // 2.0 s of 440 Hz tone
        const int trailSilence = 3600;
        var rawPcm = new short[leadSilence + speechLen + trailSilence];
        for (int i = 0; i < speechLen; i++)
            rawPcm[leadSilence + i] = (short)(Math.Sin(2 * Math.PI * 440.0 * i / srcRate) * 16000);

        const string chunkText = "Hi extraordinarily slow finale";
        // Raw model-space Kokoro WordTimings (deliberately skewed: word 1 starts late at 1.1 s!).
        WordTiming[] rawTimings =
        [
            new(0, 2, leadSilence + 600, leadSilence + 3600),
            new(3, 15, leadSilence + 26400, leadSilence + 36000),
            new(19, 4, leadSilence + 37200, leadSilence + 41400),
            new(24, 6, leadSilence + 42000, leadSilence + 47400),
        ];

        // Run the EXACT Stage 0A/Stage 2 DSP chain matching SpeechSession's single-chunk parameters:
        //   TrimLeadingSilence (EdgeSilence.LeadKeepMs) + PitchSemitones(+3.0) + StretchFactor(1.4) + Resample(24000->44100)
        var (trimStart, trimLen) = EdgeSilence.FindBounds(rawPcm, srcRate, keepLeadMs: EdgeSilence.LeadKeepMs, keepTrailMs: -1);
        Assert.True(trimStart > 3000, $"Expected leading silence trim > 3000 samples, got {trimStart}");

        var processed = ChunkPostProcessor.Process(
            rawPcm,
            sourceRate: srcRate,
            targetRate: dstRate,
            stretchFactor: 1.4,
            pitchSemitones: +3.0,
            gain: 1.0f,
            keepLeadMs: EdgeSilence.LeadKeepMs,
            keepTrailMs: -1,
            wordTimings: rawTimings);

        Assert.NotNull(processed.WordTimings);
        Assert.Equal(rawTimings.Length, processed.WordTimings!.Count);

        // Plan boundaries through BoundaryPlanner (exactly as SpeechSession does) and verify <= 1 ms drift!
        var events = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(
            events,
            chunkText,
            TextOffsetMap.Identity(chunkText.Length),
            sourceBase: 0,
            chunkFrames: processed.Pcm.Length,
            streamStartFrame: 0,
            wordTimings: processed.WordTimings);

        var wordEvents = events.Where(e => e.Kind == BoundaryKind.Word).ToList();
        Assert.Equal(rawTimings.Length, wordEvents.Count);

        double expectedScale = (double)processed.Pcm.Length / trimLen;
        for (int i = 0; i < wordEvents.Count; i++)
        {
            int expectedFrame = Math.Clamp(
                (int)Math.Round((rawTimings[i].StartFrame - trimStart) * expectedScale),
                0, processed.Pcm.Length);
            double driftMs = Math.Abs(wordEvents[i].Frame - expectedFrame) * 1000.0 / dstRate;
            Assert.True(driftMs <= 1.0,
                $"Word {i} drifted {driftMs:F3} ms (event={wordEvents[i].Frame}, expected={expectedFrame})");
        }

        // Sabotage proof: without Kokoro WordTimings (proportional fallback), skewed word 1 MUST drift >> 100 ms!
        var propEvents = new List<BoundaryEvent>();
        BoundaryPlanner.PlanChunk(
            propEvents, chunkText, TextOffsetMap.Identity(chunkText.Length),
            sourceBase: 0, chunkFrames: processed.Pcm.Length, streamStartFrame: 0, wordTimings: null);
        var propWords = propEvents.Where(e => e.Kind == BoundaryKind.Word).ToList();
        double propDriftMs = Math.Abs(propWords[1].Frame - wordEvents[1].Frame) * 1000.0 / dstRate;
        Assert.True(propDriftMs > 100.0, $"Expected proportional fallback drift > 100 ms on skewed word, got {propDriftMs:F1} ms");

        // End-to-end verification through SpeechSession at 44.1 kHz sink with Kokoro 24 kHz DetailedSynthesizer!
        var fakeSynth = new TimedStubKokoroSynth(rawPcm, rawTimings);
        var sink = new CapturingSink(dstRate);
        var opts = new SpeechSessionOptions(
            StretchFactor: 1.4,
            PitchSemitones: +3.0,
            TrimLeadingSilence: true,
            TrimChunkEdges: true,
            PrimeMs: 0);
        using var session = new SpeechSession(fakeSynth, sink, opts);
        var sessionWordEvents = new List<SessionEvent>();
        using var done = new ManualResetEventSlim(false);
        session.Emitted += ev =>
        {
            if (ev.Kind == SessionEventKind.WordBoundary)
                sessionWordEvents.Add(ev);
            else if (ev.Kind is SessionEventKind.Finished or SessionEventKind.Error or SessionEventKind.Stopped)
                done.Set();
        };
        Assert.True(session.Speak(chunkText, new KokoroOptions("af_heart", "en-us")));
        Assert.True(done.Wait(TimeSpan.FromSeconds(10)), "SpeechSession did not finish in time");

        Assert.Equal(rawTimings.Length, sessionWordEvents.Count);
        for (int i = 0; i < sessionWordEvents.Count; i++)
        {
            Assert.NotNull(sessionWordEvents[i].AudioSeconds);
            double expectedSec = processed.WordTimings[i].StartFrame / (double)dstRate;
            double driftMs = Math.Abs(sessionWordEvents[i].AudioSeconds!.Value - expectedSec) * 1000.0;
            Assert.True(driftMs <= 1.0, $"SpeechSession word {i} drifted {driftMs:F3} ms");
        }
    }

    // -------------------------- ZH / JA CJK Dict Phonemizer, Gating & No-Espeak Proof

    [Fact]
    public void KokoroCjkDictPhonemizer_gates_cleanly_when_lexicons_absent_and_never_invokes_espeak()
    {
        string emptyLexDir = Path.Combine(_root, "empty-lex");
        Directory.CreateDirectory(emptyLexDir);
        var cjk = new KokoroCjkDictPhonemizer(emptyLexDir);

        Assert.True(cjk.SupportsLanguage("zh"));
        Assert.True(cjk.SupportsLanguage("ja"));
        Assert.False(cjk.IsLanguageReady("zh"));
        Assert.False(cjk.IsLanguageReady("ja"));

        var zhEx = Assert.Throws<InvalidOperationException>(() => cjk.Phonemize("你好世界", "zh"));
        Assert.Contains("zh_pinyin.txt", zhEx.Message);
        Assert.Contains("espeak", zhEx.Message, StringComparison.OrdinalIgnoreCase);

        var jaEx = Assert.Throws<InvalidOperationException>(() => cjk.Phonemize("こんにちは", "ja"));
        Assert.Contains("ja_kanji.json", jaEx.Message);
        Assert.Contains("espeak", jaEx.Message, StringComparison.OrdinalIgnoreCase);

        // Composite phonemizer MUST NEVER invoke espeak spy for zh or ja!
        var espeakSpy = new SpyKokoroPhonemizer();
        var composite = new KokoroCompositePhonemizer(
            new KokoroDictPhonemizer(emptyLexDir, espeakSpy),
            cjk,
            espeakSpy);

        Assert.Throws<InvalidOperationException>(() => composite.Phonemize("你好", "zh"));
        Assert.Throws<InvalidOperationException>(() => composite.Phonemize("こんにちは", "ja"));
        Assert.Empty(espeakSpy.Calls);
    }

    [Fact]
    public void KokoroCjkDictPhonemizer_converts_Chinese_pinyin_and_Japanese_kana_kanji_to_valid_Kokoro_IPA()
    {
        // Pure unit tests of PinyinToKokoroIpa (matching upstream misaki/transcription.py + retone)
        Assert.Equal("ni↓", KokoroCjkDictPhonemizer.PinyinToKokoroIpa("nǐ"));
        Assert.Equal("xau↓", KokoroCjkDictPhonemizer.PinyinToKokoroIpa("hǎo"));
        Assert.Equal("\uAB67ʊ→ŋ", KokoroCjkDictPhonemizer.PinyinToKokoroIpa("zhōng"));
        Assert.Equal("kwo↗", KokoroCjkDictPhonemizer.PinyinToKokoroIpa("guó"));
        Assert.Equal("ʂɨ↘", KokoroCjkDictPhonemizer.PinyinToKokoroIpa("shì"));
        Assert.Equal("ʦɨ↓", KokoroCjkDictPhonemizer.PinyinToKokoroIpa("zǐ"));
        Assert.Equal("ny↓", KokoroCjkDictPhonemizer.PinyinToKokoroIpa("nǚ"));

        // Pure unit tests of KanaToKokoroIpa (matching upstream misaki/cutlet.py HEPBURN)
        Assert.Equal("koɲɲiʨiha", KokoroCjkDictPhonemizer.KanaToKokoroIpa("こんにちは"));
        Assert.Equal("ɡaʔkoɯ", KokoroCjkDictPhonemizer.KanaToKokoroIpa("がっこう"));
        Assert.Equal("koːçiː", KokoroCjkDictPhonemizer.KanaToKokoroIpa("コーヒー"));
        Assert.Equal("toɯkʲoɯ", KokoroCjkDictPhonemizer.KanaToKokoroIpa("とうきょう"));

        // End-to-end on-disk lexicon loading (zh_pinyin.txt + zh_phrases.txt + ja_kanji.json + ja_readings.tsv)
        string lexDir = Path.Combine(_root, "lexicons");
        Directory.CreateDirectory(lexDir);
        File.WriteAllText(Path.Combine(lexDir, KokoroCjkDictPhonemizer.ZhPinyinFileName),
            "U+4F60: nǐ  # 你\nU+597D: hǎo  # 好\nU+4E2D: zhōng  # 中\nU+56FD: guó  # 国\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(lexDir, KokoroCjkDictPhonemizer.ZhPhrasesFileName),
            "中国: zhōng guó\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(lexDir, KokoroCjkDictPhonemizer.JaKanjiFileName),
            """{"日":{"readings_on":["にち"],"readings_kun":["ひ"]},"本":{"readings_on":["ほん"],"readings_kun":["もと"]}}""",
            Encoding.UTF8);
        File.WriteAllText(Path.Combine(lexDir, KokoroCjkDictPhonemizer.JaReadingsFileName),
            "東京\tとうきょう\n", Encoding.UTF8);

        var cjk = new KokoroCjkDictPhonemizer(lexDir);
        Assert.True(cjk.IsLanguageReady("zh"));
        Assert.True(cjk.IsLanguageReady("ja"));

        var zhRes = cjk.Phonemize("你好，中国！", "zh");
        Assert.Contains("ni↓", zhRes.Phonemes);
        Assert.Contains("\uAB67ʊ→ŋkwo↗", zhRes.Phonemes);
        Assert.All(zhRes.Phonemes, c => Assert.True(KokoroVocab.IsPhonemeSymbol(c), $"Non-vocab char U+{(int)c:X4}"));

        var jaRes = cjk.Phonemize("東京と日本、こんにちは！", "ja");
        Assert.Contains("toɯkʲoɯ", jaRes.Phonemes);
        Assert.Contains("ɲiʨihoɴ", jaRes.Phonemes);
        Assert.Contains("koɲɲiʨiha", jaRes.Phonemes);
        Assert.All(jaRes.Phonemes, c => Assert.True(KokoroVocab.IsPhonemeSymbol(c), $"Non-vocab char U+{(int)c:X4}"));
    }

    // -------------------------- Pure-C# English KokoroDictPhonemizer (Windows MIT ZIP)

    [Fact]
    public void KokoroDictPhonemizer_reads_misaki_gold_json_handles_inflections_numbers_and_oov_without_espeak()
    {
        string lexDir = Path.Combine(_root, "en-lex");
        Directory.CreateDirectory(lexDir);
        File.WriteAllText(Path.Combine(lexDir, KokoroDictPhonemizer.UsGoldFileName), """
            {
              "hello": "həlˈO",
              "world": "wˈɜɹld",
              "cat": "kˈæt",
              "watch": "wˈɑʧ",
              "twelve": "twˈɛlv",
              "dollars": "dˈɑləɹz",
              "and": "ænd",
              "fifty": "fˈɪfti",
              "cents": "sˈɛnts",
              "read": { "DEFAULT": "ɹˈid", "VBD": "ɹˈɛd" },
              "A": "ˈA",
              "P": "pˈi",
              "I": "ˈI"
            }
            """, Encoding.UTF8);

        var dict = new KokoroDictPhonemizer(lexDir);
        Assert.True(dict.IsLexiconAvailable("en-us"));
        Assert.False(dict.IsLexiconAvailable("en-gb"));

        const string text = "Hello cats, watches, API, $12.50, and xylophonist!";
        var res = dict.Phonemize(text, "en-us");
        Assert.Contains("həlˈO", res.Phonemes);
        Assert.Contains("kˈæts", res.Phonemes);
        Assert.Contains("wˈɑʧɪz", res.Phonemes);
        Assert.Contains("ˈA pˈi ˈI", res.Phonemes);
        Assert.Contains("twˈɛlv", res.Phonemes);
        Assert.All(res.Phonemes, c => Assert.True(KokoroVocab.IsPhonemeSymbol(c)));

        // "$12.50" normalized into multiple words must map back to the exact "$12.50" span!
        int moneyOffset = text.IndexOf("$12.50", StringComparison.Ordinal);
        Assert.Contains(res.Tokens, t => t.IsWord && t.CharOffset == moneyOffset && t.CharLength == "$12.50".Length);

        // Missing en-gb lexicon without fallback throws actionable error.
        Assert.Throws<InvalidOperationException>(() => dict.Phonemize("Hello", "en-gb"));
    }

    [Fact]
    public void KokoroDict_British_ly_inflection_uses_gbDict_and_valid_vocab()
    {
        var dict = new KokoroDictPhonemizer(
            usDict: null,
            gbDict: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["smooth"] = "smuːð",
            });

        var res = dict.Phonemize("smoothly", "en-gb");
        Assert.Equal("smuːðli", res.Phonemes);
        Assert.All(res.Phonemes, c => Assert.True(KokoroVocab.IsPhonemeSymbol(c), $"Unexpected symbol '{c}'"));
    }

    // ---------------- Shipped kokoro-voices.json, Hostile Catalog & Hardened Installer

    [Fact]
    public void Shipped_kokoro_catalog_is_valid_pinned_and_forbids_espeak_for_zh_and_ja()
    {
        string? catDir = FindKokoroCatalogDir();
        Assert.NotNull(catDir);

        var catalog = KokoroCatalog.TryLoad(catDir!);
        Assert.NotNull(catalog);
        Assert.Equal(54, catalog!.Voices.Count);
        Assert.True(catalog.Models.ContainsKey("fp32"));
        Assert.True(catalog.Models.ContainsKey("int8"));
        Assert.Equal(KokoroAssets.Fp32ModelFileName, catalog.Models["fp32"].FileName);
        Assert.Equal(KokoroAssets.Int8ModelFileName, catalog.Models["int8"].FileName);
        Assert.Equal(64, catalog.Models["fp32"].Sha256.Length);
        Assert.Equal(64, catalog.Models["int8"].Sha256.Length);

        var heart = catalog.Find("af_heart");
        Assert.NotNull(heart);
        Assert.Equal("en-us", heart!.Language.Kokoro);
        Assert.Equal("en-us", heart.EspeakVoice);
        Assert.Equal(24000, heart.SampleRate);

        // British English uses "en" and French uses "fr" (verified against espeak_SetVoiceByName).
        Assert.Equal("en", catalog.Find("bf_emma")!.EspeakVoice);
        Assert.Equal("fr", catalog.Find("ff_siwis")!.EspeakVoice);

        // ALL Chinese and Japanese voices MUST be cjk-dict with empty espeakVoice!
        var cjkVoices = catalog.Voices.Where(v => v.Language.Kokoro is "zh" or "ja").ToList();
        Assert.Equal(13, cjkVoices.Count);
        Assert.All(cjkVoices, v =>
        {
            Assert.True(v.IsCjk);
            Assert.Equal(KokoroCatalogVoice.CjkDictPhonemizer, v.Phonemizer);
            Assert.Equal("", v.EspeakVoice);
            Assert.Equal(v.Language.Kokoro, v.Lexicon);
        });

        // Manifest ordering: model FIRST -> required CJK lexicon -> voice .bin LAST.
        var zhManifest = catalog.ManifestFor(catalog.Find("zf_xiaobei")!, "int8");
        Assert.Equal("kokoro/model_quantized.onnx", zhManifest.Files[0].Path);
        Assert.StartsWith("kokoro/lexicons/zh_", zhManifest.Files[1].Path);
        Assert.Equal("kokoro/voices/zf_xiaobei.bin", zhManifest.Files[^1].Path);
    }

    [Fact]
    public void Hostile_KokoroCatalog_drops_path_traversal_file_urls_and_espeak_cjk_entries()
    {
        const string hostileJson = """
        {
          "version": "1",
          "models": {
            "fp32": { "id": "fp32", "fileName": "../../evil.onnx", "url": "https://example.com/a.onnx", "sha256": "0", "bytes": 10 },
            "int8": { "id": "int8", "fileName": "model_quantized.onnx", "url": "https://example.com/m.onnx", "sha256": "0", "bytes": 10 }
          },
          "lexicons": {
            "bad": { "id": "bad", "files": [{ "name": "../escape.txt", "url": "https://example.com/x", "sha256": "0", "bytes": 5 }] },
            "zh": { "id": "zh", "required": true, "files": [{ "name": "zh_pinyin.txt", "url": "https://example.com/z", "sha256": "0", "bytes": 5 }] }
          },
          "voices": [
            { "id": "../pwn", "language": { "kokoro": "en-us" }, "file": { "name": "../pwn.bin", "url": "https://example.com/1", "sha256": "0", "bytes": 10 } },
            { "id": "af_fileurl", "language": { "kokoro": "en-us" }, "file": { "name": "af_fileurl.bin", "url": "file:///etc/passwd", "sha256": "0", "bytes": 10 } },
            { "id": "jf_bad_espeak", "language": { "kokoro": "ja" }, "phonemizer": "espeak", "espeakVoice": "ja", "file": { "name": "jf_bad_espeak.bin", "url": "https://example.com/2", "sha256": "0", "bytes": 10 } },
            { "id": "af_good", "language": { "kokoro": "en-us" }, "phonemizer": "espeak", "espeakVoice": "en-us", "file": { "name": "af_good.bin", "url": "https://example.com/good.bin", "sha256": "0", "bytes": 10 } }
          ]
        }
        """;

        var cat = KokoroCatalog.TryParse(hostileJson);
        Assert.NotNull(cat);
        Assert.False(cat!.Models.ContainsKey("fp32"));
        Assert.True(cat.Models.ContainsKey("int8"));
        Assert.False(cat.Lexicons.ContainsKey("bad"));
        Assert.Single(cat.Voices);
        Assert.Equal("af_good", cat.Voices[0].Id);
    }

    [Fact]
    public async Task KokoroVoiceInstaller_verifies_sha256_prunes_failed_shared_deps_and_reclaims_on_last_remove()
    {
        byte[] modelBytes = Encoding.UTF8.GetBytes("FAKE-KOKORO-INT8-MODEL-BYTES");
        byte[] heartBytes = new byte[KokoroVocab.MinStylePackBytes];
        Array.Fill(heartBytes, (byte)0x42);
        byte[] michaelBytes = new byte[KokoroVocab.MinStylePackBytes];
        Array.Fill(michaelBytes, (byte)0x24);
        byte[] zhDictBytes = Encoding.UTF8.GetBytes("U+4F60: nǐ\n");

        static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        var routes = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/model_quantized.onnx"] = modelBytes,
            ["/af_heart.bin"] = heartBytes,
            ["/am_michael.bin"] = michaelBytes,
            ["/zh_pinyin.txt"] = zhDictBytes,
            ["/corrupt.onnx"] = Encoding.UTF8.GetBytes("CORRUPTED-PAYLOAD"),
        };

        using var server = new MiniHttpServer(routes);
        string modelsRoot = Path.Combine(_root, "models");
        var installer = new KokoroVoiceInstaller(modelsRoot);

        var catalog = new KokoroCatalog
        {
            Models = new(StringComparer.OrdinalIgnoreCase)
            {
                ["int8"] = new()
                {
                    Id = "int8",
                    FileName = KokoroAssets.Int8ModelFileName,
                    Url = server.Url("/model_quantized.onnx"),
                    Sha256 = Sha(modelBytes),
                    Bytes = modelBytes.Length,
                    Licence = new("Apache-2.0", "apache", "https://example.com"),
                },
            },
            Lexicons = new(StringComparer.OrdinalIgnoreCase)
            {
                ["zh"] = new()
                {
                    Id = "zh",
                    Language = "zh",
                    Required = true,
                    Licence = new("MIT", "public", "https://example.com"),
                    Files =
                    [
                        new() { Name = KokoroCjkDictPhonemizer.ZhPinyinFileName, Url = server.Url("/zh_pinyin.txt"), Sha256 = Sha(zhDictBytes), Bytes = zhDictBytes.Length },
                    ],
                },
            },
            Voices =
            [
                new()
                {
                    Id = "af_heart",
                    Name = "Heart",
                    Language = new("en_US", "en-us", "English", "English", "US"),
                    Licence = new("Apache-2.0", "apache", "https://example.com"),
                    File = new() { Name = "af_heart.bin", Url = server.Url("/af_heart.bin"), Sha256 = Sha(heartBytes), Bytes = heartBytes.Length },
                },
                new()
                {
                    Id = "zf_xiaobei",
                    Name = "Xiaobei",
                    Language = new("zh_CN", "zh", "Chinese", "中文", "China"),
                    Phonemizer = KokoroCatalogVoice.CjkDictPhonemizer,
                    Lexicon = "zh",
                    Licence = new("Apache-2.0", "apache", "https://example.com"),
                    File = new() { Name = "zf_xiaobei.bin", Url = server.Url("/am_michael.bin"), Sha256 = Sha(michaelBytes), Bytes = michaelBytes.Length },
                },
            ],
        };

        // 1. Corrupt shared model hash MUST fail and leave NO voice or corrupt model behind!
        var brokenCatalog = new KokoroCatalog
        {
            Models = new(StringComparer.OrdinalIgnoreCase)
            {
                ["int8"] = new()
                {
                    Id = "int8",
                    FileName = KokoroAssets.Int8ModelFileName,
                    Url = server.Url("/corrupt.onnx"),
                    Sha256 = Sha(modelBytes),
                    Bytes = modelBytes.Length,
                    Licence = new("Apache-2.0", "apache", "https://example.com"),
                },
            },
            Voices = catalog.Voices,
        };
        var failRes = await installer.InstallAsync(catalog.Voices[0], brokenCatalog, "int8");
        Assert.False(failRes.Ok);
        Assert.False(installer.IsInstalled("af_heart", "int8"));
        Assert.False(File.Exists(KokoroAssets.ModelPathFor(modelsRoot, "int8")));

        // 2. Verified install succeeds for af_heart AND zf_xiaobei (downloading zh_pinyin.txt too).
        var okHeart = await installer.InstallAsync(catalog.Voices[0], catalog, "int8");
        Assert.True(okHeart.Ok, okHeart.Message);
        Assert.True(installer.IsInstalled("af_heart", "int8"));

        var okZh = await installer.InstallAsync(catalog.Voices[1], catalog, "int8");
        Assert.True(okZh.Ok, okZh.Message);
        Assert.True(installer.IsInstalled("zf_xiaobei", "int8"));
        Assert.True(File.Exists(Path.Combine(installer.LexiconsRoot, KokoroCjkDictPhonemizer.ZhPinyinFileName)));

        // 3. Path traversal Remove refuses cleanly and leaves installed voices intact.
        Assert.False(installer.Remove("../models").Ok);
        Assert.False(installer.Remove("a/b").Ok);
        Assert.Equal(2, installer.Installed().Count);

        // 4. Removing last Chinese voice reclaims zh_pinyin.txt while keeping shared model & af_heart!
        var rmZh = installer.Remove("zf_xiaobei");
        Assert.True(rmZh.Ok);
        Assert.False(File.Exists(Path.Combine(installer.LexiconsRoot, KokoroCjkDictPhonemizer.ZhPinyinFileName)));
        Assert.True(File.Exists(KokoroAssets.ModelPathFor(modelsRoot, "int8")));
        Assert.True(installer.IsInstalled("af_heart", "int8"));

        // 5. Removing last remaining Kokoro voice reclaims shared model_quantized.onnx too!
        var rmHeart = installer.Remove("af_heart");
        Assert.True(rmHeart.Ok);
        Assert.Empty(installer.Installed());
        Assert.False(File.Exists(KokoroAssets.ModelPathFor(modelsRoot, "int8")));
    }

    [Fact]
    public void KokoroPhonemizers_recover_after_live_lexicon_install_and_clear_on_delete()
    {
        string lexDir = Path.Combine(_root, "live-lexicons");
        Directory.CreateDirectory(lexDir);

        var cjk = new KokoroCjkDictPhonemizer(lexDir);
        var enDict = new KokoroDictPhonemizer(lexDir);
        var composite = new KokoroCompositePhonemizer(enDict, cjk, espeakPhonemizer: null);

        // 1. Empty dir: all languages unready and Phonemize throws cleanly (must NOT permanently latch failure!).
        Assert.False(cjk.IsLanguageReady("zh"));
        Assert.False(cjk.IsLanguageReady("ja"));
        Assert.False(enDict.IsLexiconAvailable("en-us"));
        Assert.False(enDict.IsLexiconAvailable("en-gb"));
        Assert.False(composite.SupportsLanguage("zh"));
        Assert.False(composite.SupportsLanguage("ja"));
        Assert.Throws<InvalidOperationException>(() => cjk.Phonemize("你好", "zh"));
        Assert.Throws<InvalidOperationException>(() => cjk.Phonemize("日本", "ja"));
        Assert.Throws<InvalidOperationException>(() => enDict.Phonemize("hello", "en-us"));
        Assert.Throws<InvalidOperationException>(() => enDict.Phonemize("colour", "en-gb"));

        // 2. Write lexicon files into lexDir on the SAME instances (simulating live `voice install` in daemon).
        string zhPath = Path.Combine(lexDir, KokoroCjkDictPhonemizer.ZhPinyinFileName);
        string jaPath = Path.Combine(lexDir, KokoroCjkDictPhonemizer.JaKanjiFileName);
        string usPath = Path.Combine(lexDir, KokoroDictPhonemizer.UsGoldFileName);
        string gbPath = Path.Combine(lexDir, KokoroDictPhonemizer.GbGoldFileName);

        File.WriteAllText(zhPath, "U+4F60: nǐ  # 你\nU+597D: hǎo  # 好\n", Encoding.UTF8);
        File.WriteAllText(jaPath, """{"日":{"readings_on":["ニチ"],"readings_kun":["ひ"]},"本":{"readings_on":["ホン"],"readings_kun":["もと"]}}""", Encoding.UTF8);
        File.WriteAllText(usPath, """{"hello":"həlˈO"}""", Encoding.UTF8);
        File.WriteAllText(gbPath, """{"colour":"kˈʌlə"}""", Encoding.UTF8);

        Assert.True(cjk.IsLanguageReady("zh"));
        Assert.True(cjk.IsLanguageReady("ja"));
        Assert.True(enDict.IsLexiconAvailable("en-us"));
        Assert.True(enDict.IsLexiconAvailable("en-gb"));
        Assert.True(composite.SupportsLanguage("zh"));
        Assert.True(composite.SupportsLanguage("ja"));

        var zhRes = composite.Phonemize("你好", "zh");
        Assert.NotEmpty(zhRes.Phonemes);
        var jaRes = composite.Phonemize("日本", "ja");
        Assert.NotEmpty(jaRes.Phonemes);
        var usRes = composite.Phonemize("hello", "en-us");
        Assert.Contains("həlˈO", usRes.Phonemes);
        var gbRes = composite.Phonemize("colour", "en-gb");
        Assert.Contains("kˈʌlə", gbRes.Phonemes);

        // Explicit Invalidate() clears caches and reloads cleanly from disk on the next call.
        composite.Invalidate();
        Assert.True(cjk.IsLanguageReady("zh"));
        Assert.True(enDict.IsLexiconAvailable("en-us"));
        Assert.Contains("həlˈO", composite.Phonemize("hello", "en-us").Phonemes);

        // 3. Delete lexicon files (simulating removing the last voice): readiness MUST flip false and Phonemize MUST fail cleanly.
        File.Delete(zhPath);
        File.Delete(jaPath);
        File.Delete(usPath);
        File.Delete(gbPath);

        Assert.False(cjk.IsLanguageReady("zh"));
        Assert.False(cjk.IsLanguageReady("ja"));
        Assert.False(enDict.IsLexiconAvailable("en-us"));
        Assert.False(enDict.IsLexiconAvailable("en-gb"));
        Assert.Throws<InvalidOperationException>(() => cjk.Phonemize("你好", "zh"));
        Assert.Throws<InvalidOperationException>(() => cjk.Phonemize("日本", "ja"));
        Assert.Throws<InvalidOperationException>(() => enDict.Phonemize("hello", "en-us"));
        Assert.Throws<InvalidOperationException>(() => enDict.Phonemize("colour", "en-gb"));
    }

    [Fact]
    public void KokoroVocab_NormalizeLanguage_preserves_British_voice_for_bare_en()
    {
        Assert.Equal("en-gb", KokoroVocab.NormalizeLanguage("en", "bf_emma"));
        Assert.Equal("en-gb", KokoroVocab.NormalizeLanguage("en", "bm_george"));
        Assert.Equal("en-gb", KokoroVocab.NormalizeLanguage("en", "kokoro:bf_emma"));
        Assert.Equal("en-us", KokoroVocab.NormalizeLanguage("en", "af_heart"));
        Assert.Equal("en-us", KokoroVocab.NormalizeLanguage("en", "am_michael"));
        Assert.Equal("en-us", KokoroVocab.NormalizeLanguage("en", null));
        // Explicit region still wins when explicitly requested.
        Assert.Equal("en-us", KokoroVocab.NormalizeLanguage("en-us", "bf_emma"));
        Assert.Equal("en-gb", KokoroVocab.NormalizeLanguage("en-gb", "af_heart"));
    }

    [Fact]
    public async Task KokoroVoiceInstaller_prunes_verified_shared_model_and_lexicons_when_first_voice_fails_but_preserves_for_existing_voice()
    {
        byte[] modelBytes = Encoding.UTF8.GetBytes("FAKE-KOKORO-INT8-MODEL-M4");
        byte[] zhDictBytes = Encoding.UTF8.GetBytes("U+4F60: nǐ\n");
        byte[] heartBytes = new byte[KokoroVocab.MinStylePackBytes];
        Array.Fill(heartBytes, (byte)0x55);

        static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        var routes = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["/model_quantized.onnx"] = modelBytes,
            ["/zh_pinyin.txt"] = zhDictBytes,
            ["/af_heart.bin"] = heartBytes,
            // /zf_xiaobei.bin and /am_michael.bin intentionally 404!
        };

        using var server = new MiniHttpServer(routes);
        string modelsRoot = Path.Combine(_root, "models-m4");
        var installer = new KokoroVoiceInstaller(modelsRoot);

        var catalog = new KokoroCatalog
        {
            Models = new(StringComparer.OrdinalIgnoreCase)
            {
                ["int8"] = new()
                {
                    Id = "int8",
                    FileName = KokoroAssets.Int8ModelFileName,
                    Url = server.Url("/model_quantized.onnx"),
                    Sha256 = Sha(modelBytes),
                    Bytes = modelBytes.Length,
                    Licence = new("Apache-2.0", "apache", "https://example.com"),
                },
            },
            Lexicons = new(StringComparer.OrdinalIgnoreCase)
            {
                ["zh"] = new()
                {
                    Id = "zh",
                    Language = "zh",
                    Required = true,
                    Licence = new("MIT", "public", "https://example.com"),
                    Files =
                    [
                        new() { Name = KokoroCjkDictPhonemizer.ZhPinyinFileName, Url = server.Url("/zh_pinyin.txt"), Sha256 = Sha(zhDictBytes), Bytes = zhDictBytes.Length },
                    ],
                },
            },
            Voices =
            [
                new()
                {
                    Id = "zf_xiaobei",
                    Name = "Xiaobei",
                    Language = new("zh_CN", "zh", "Chinese", "中文", "China"),
                    Phonemizer = KokoroCatalogVoice.CjkDictPhonemizer,
                    Lexicon = "zh",
                    Licence = new("Apache-2.0", "apache", "https://example.com"),
                    File = new() { Name = "zf_xiaobei.bin", Url = server.Url("/zf_xiaobei.bin"), Sha256 = Sha(heartBytes), Bytes = heartBytes.Length },
                },
                new()
                {
                    Id = "af_heart",
                    Name = "Heart",
                    Language = new("en_US", "en-us", "English", "English", "US"),
                    Licence = new("Apache-2.0", "apache", "https://example.com"),
                    File = new() { Name = "af_heart.bin", Url = server.Url("/af_heart.bin"), Sha256 = Sha(heartBytes), Bytes = heartBytes.Length },
                },
                new()
                {
                    Id = "am_michael",
                    Name = "Michael",
                    Language = new("en_US", "en-us", "English", "English", "US"),
                    Licence = new("Apache-2.0", "apache", "https://example.com"),
                    File = new() { Name = "am_michael.bin", Url = server.Url("/am_michael.bin"), Sha256 = Sha(heartBytes), Bytes = heartBytes.Length },
                },
            ],
        };

        // Pre-plant a .part file to verify PruneAsync preserves Range-resume *.part files.
        Directory.CreateDirectory(installer.VoicesRoot);
        string partFile = Path.Combine(installer.VoicesRoot, "zf_xiaobei.bin.part");
        File.WriteAllBytes(partFile, [1, 2, 3, 4]);

        // 1. Clean store + valid shared model + valid zh lexicon + 404 first voice .bin:
        //    install fails, Installed() is empty, and shared model + lexicon MUST be pruned (while .part stays).
        var firstFail = await installer.InstallAsync(catalog.Voices[0], catalog, "int8");
        Assert.False(firstFail.Ok);
        Assert.Empty(installer.Installed());
        Assert.False(File.Exists(KokoroAssets.ModelPathFor(modelsRoot, "int8")));
        Assert.False(File.Exists(Path.Combine(installer.LexiconsRoot, KokoroCjkDictPhonemizer.ZhPinyinFileName)));
        Assert.True(File.Exists(partFile));

        // 2. Install af_heart cleanly, then fail on second voice am_michael:
        //    shared model MUST be preserved because af_heart is already installed!
        var okFirst = await installer.InstallAsync(catalog.Voices[1], catalog, "int8");
        Assert.True(okFirst.Ok, okFirst.Message);
        Assert.True(installer.IsInstalled("af_heart", "int8"));

        var secondFail = await installer.InstallAsync(catalog.Voices[2], catalog, "int8");
        Assert.False(secondFail.Ok);
        Assert.True(installer.IsInstalled("af_heart", "int8"));
        Assert.True(File.Exists(KokoroAssets.ModelPathFor(modelsRoot, "int8")));
        Assert.False(installer.IsInstalled("am_michael", "int8"));
    }

    [Fact]
    public async Task KokoroDictPhonemizers_deduplicate_concurrent_first_load_under_8_threads()
    {
        string enDir = Path.Combine(_root, "concurrent-en-lex");
        Directory.CreateDirectory(enDir);
        string usPath = Path.Combine(enDir, KokoroDictPhonemizer.UsGoldFileName);
        var enSb = new StringBuilder("{\n");
        for (int i = 0; i < 20_000; i++)
        {
            if (i > 0) enSb.Append(",\n");
            enSb.Append($"  \"word{i:D5}\": \"wˈɜɹd\"");
        }
        enSb.Append("\n}");
        File.WriteAllText(usPath, enSb.ToString(), Encoding.UTF8);

        // Baseline single-load allocation for English dict.
        var baselineEn = new KokoroDictPhonemizer(enDir);
        long enBeforeSingle = GC.GetAllocatedBytesForCurrentThread();
        var singleEnRes = baselineEn.Phonemize("word00001", "en-us");
        long enSingleBytes = Math.Max(1, GC.GetAllocatedBytesForCurrentThread() - enBeforeSingle);
        Assert.Contains("wˈɜɹd", singleEnRes.Phonemes);

        // 8-thread concurrent first load on a fresh KokoroDictPhonemizer must stay < 2.2x single-load bytes.
        var concurrentEn = new KokoroDictPhonemizer(enDir);
        using var enBarrier = new ManualResetEventSlim(false);
        long enTotalThreadBytes = 0;
        var enTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            enBarrier.Wait();
            long b = GC.GetAllocatedBytesForCurrentThread();
            var r = concurrentEn.Phonemize("word00001", "en-us");
            long a = GC.GetAllocatedBytesForCurrentThread();
            Interlocked.Add(ref enTotalThreadBytes, a - b);
            Assert.Contains("wˈɜɹd", r.Phonemes);
        })).ToArray();
        await Task.Delay(20);
        enBarrier.Set();
        await Task.WhenAll(enTasks);
        Assert.True(enTotalThreadBytes < enSingleBytes * 2.2,
            $"KokoroDictPhonemizer concurrent 8-thread load allocated {enTotalThreadBytes} bytes vs single-load {enSingleBytes} bytes ({enTotalThreadBytes / (double)enSingleBytes:F2}x).");

        // CJK dict (~20,000 entries in zh_pinyin.txt).
        string cjkDir = Path.Combine(_root, "concurrent-cjk-lex");
        Directory.CreateDirectory(cjkDir);
        var zhSb = new StringBuilder();
        zhSb.Append("U+4F60: nǐ  # 你\n");
        for (int i = 0; i < 20_000; i++)
            zhSb.Append($"U+{0x10000 + i:X5}: nǐ  # synthetic\n");
        File.WriteAllText(Path.Combine(cjkDir, KokoroCjkDictPhonemizer.ZhPinyinFileName), zhSb.ToString(), Encoding.UTF8);

        var baselineCjk = new KokoroCjkDictPhonemizer(cjkDir);
        long cjkBeforeSingle = GC.GetAllocatedBytesForCurrentThread();
        var singleCjkRes = baselineCjk.Phonemize("你", "zh");
        long cjkSingleBytes = Math.Max(1, GC.GetAllocatedBytesForCurrentThread() - cjkBeforeSingle);
        Assert.Contains("ni↓", singleCjkRes.Phonemes);

        var concurrentCjk = new KokoroCjkDictPhonemizer(cjkDir);
        using var cjkBarrier = new ManualResetEventSlim(false);
        long cjkTotalThreadBytes = 0;
        var cjkTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            cjkBarrier.Wait();
            long b = GC.GetAllocatedBytesForCurrentThread();
            var r = concurrentCjk.Phonemize("你", "zh");
            long a = GC.GetAllocatedBytesForCurrentThread();
            Interlocked.Add(ref cjkTotalThreadBytes, a - b);
            Assert.Contains("ni↓", r.Phonemes);
        })).ToArray();
        await Task.Delay(20);
        cjkBarrier.Set();
        await Task.WhenAll(cjkTasks);
        Assert.True(cjkTotalThreadBytes < cjkSingleBytes * 2.2,
            $"KokoroCjkDictPhonemizer concurrent 8-thread load allocated {cjkTotalThreadBytes} bytes vs single-load {cjkSingleBytes} bytes ({cjkTotalThreadBytes / (double)cjkSingleBytes:F2}x).");
    }

    // --------------------------------------------------------- Test Helpers

    private static string? FindKokoroCatalogDir()
    {
        string resDir = Path.Combine(AppContext.BaseDirectory, "Resources");
        if (File.Exists(Path.Combine(resDir, KokoroCatalog.FileName)))
            return resDir;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, KokoroCatalog.FileName)))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private sealed class SpyKokoroPhonemizer : IKokoroPhonemizer
    {
        public List<(string Lang, string Text)> Calls { get; } = [];
        public bool SupportsLanguage(string kokoroLanguage) => true;

        public KokoroPhonemization Phonemize(string text, string kokoroLanguage, CancellationToken cancellationToken = default)
        {
            Calls.Add((kokoroLanguage, text));
            return new KokoroPhonemization("a", [new KokoroPhonemeToken(text, 0, text.Length, "a", false, true)]);
        }
    }

    private sealed class TimedStubKokoroSynth(short[] pcm, WordTiming[] timings) : ISynthesizer
    {
        public int SampleRate => KokoroVocab.SampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => pcm;
        public SynthesisResult SynthesizeDetailed(string text, SynthesisOptions options, CancellationToken ct = default) =>
            new(pcm, KokoroVocab.SampleRate, timings);
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class CapturingSink(int sampleRate) : IAudioSink
    {
        public int SampleRate => sampleRate;
        public long WrittenFrames { get; private set; }
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) => WrittenFrames += pcm.Length;
        public void Drain() { }
        public void Flush() => WrittenFrames = 0;
        public void RequestFlush() { }
        public void Dispose() { }
    }

    private sealed class MiniHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Dictionary<string, byte[]> _routes;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public int Port { get; }

        public MiniHttpServer(Dictionary<string, byte[]> routes)
        {
            _routes = routes;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(ServeAsync);
        }

        public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        var buf = new byte[4096];
                        int n = await stream.ReadAsync(buf);
                        string req = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                        string path = req.Split(' ').ElementAtOrDefault(1) ?? "/";
                        if (_routes.TryGetValue(path, out byte[]? body))
                        {
                            byte[] hdr = Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(hdr);
                            await stream.WriteAsync(body);
                        }
                        else
                        {
                            byte[] hdr = Encoding.ASCII.GetBytes(
                                "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(hdr);
                        }
                    }
                });
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }
}
