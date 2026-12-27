using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Text;

namespace VibeSuperTonic.Core.Synthesis.Kokoro;

/// <summary>
/// Canonical Kokoro 82M v1.0 phoneme vocabulary, language routing metadata,
/// and voice-style pack (<c>*.bin</c>) loader.
///
/// <para>Pure C# with zero NuGet or native dependencies. Matches
/// <c>onnx-community/Kokoro-82M-v1.0-ONNX-timestamped</c> (<c>tokenizer.json</c>,
/// commit <c>dd4401a9add81ac692d20e240d22ec9dda82cc29</c>) symbol for symbol.</para>
/// </summary>
public static class KokoroVocab
{
    /// <summary>Native output sample rate of Kokoro 82M in Hz.</summary>
    public const int SampleRate = 24000;

    /// <summary>BOS/EOS/PAD token id in Kokoro's vocabulary (<c>"$"</c>).</summary>
    public const long PadTokenId = 0;

    /// <summary>Token id for ASCII space (<c>' '</c>).</summary>
    public const long SpaceTokenId = 16;

    /// <summary>Maximum non-pad phoneme tokens per ONNX call (context 512 minus BOS and EOS).</summary>
    public const int MaxPhonemeTokens = 510;

    /// <summary>Maximum ONNX <c>input_ids</c> sequence length including BOS and EOS pad tokens.</summary>
    public const int MaxSequenceLength = 512;

    /// <summary>Style embedding width per length slot (<c>float[1, 256]</c>).</summary>
    public const int StyleDim = 256;

    /// <summary>
    /// Exact audio samples per Kokoro duration frame at 24 kHz (600 samples = 25 ms = 1/40 s).
    /// Verified empirically against both FP32 and INT8 timestamped Kokoro ONNX graphs across
    /// speeds 0.7x..2.0x: <c>sum(max(1, round_to_even(durations))) * 600 == waveform.Length</c>.
    /// </summary>
    public const int SamplesPerDurationFrame = 600;

    /// <summary>Minimum valid style pack byte count (at least one 256-float style vector).</summary>
    public const int MinStylePackBytes = StyleDim * sizeof(float);

    /// <summary>Canonical Kokoro v1.0 symbol-to-id vocabulary (115 symbols including pad '$'=0).</summary>
    public static FrozenDictionary<char, long> SymbolToId { get; } = BuildVocab();

    private static FrozenDictionary<char, long> BuildVocab()
    {
        var map = new Dictionary<char, long>(120)
        {
            ['$'] = 0,
            [';'] = 1,
            [':'] = 2,
            [','] = 3,
            ['.'] = 4,
            ['!'] = 5,
            ['?'] = 6,
            ['\u2014'] = 9,   // —
            ['\u2026'] = 10,  // …
            ['"'] = 11,
            ['('] = 12,
            [')'] = 13,
            ['\u201c'] = 14,  // “
            ['\u201d'] = 15,  // ”
            [' '] = 16,
            ['\u0303'] = 17,  // combining tilde
            ['\u02a3'] = 18,  // ʣ
            ['\u02a5'] = 19,  // ʥ
            ['\u02a6'] = 20,  // ʦ
            ['\u02a8'] = 21,  // ʨ
            ['\u1d5d'] = 22,  // ᵝ
            ['\uab67'] = 23,  // ꭧ
            ['A'] = 24,
            ['I'] = 25,
            ['O'] = 31,
            ['Q'] = 33,
            ['S'] = 35,
            ['T'] = 36,
            ['W'] = 39,
            ['Y'] = 41,
            ['\u1d4a'] = 42,  // ᵊ
            ['a'] = 43,
            ['b'] = 44,
            ['c'] = 45,
            ['d'] = 46,
            ['e'] = 47,
            ['f'] = 48,
            ['h'] = 50,
            ['i'] = 51,
            ['j'] = 52,
            ['k'] = 53,
            ['l'] = 54,
            ['m'] = 55,
            ['n'] = 56,
            ['o'] = 57,
            ['p'] = 58,
            ['q'] = 59,
            ['r'] = 60,
            ['s'] = 61,
            ['t'] = 62,
            ['u'] = 63,
            ['v'] = 64,
            ['w'] = 65,
            ['x'] = 66,
            ['y'] = 67,
            ['z'] = 68,
            ['\u0251'] = 69,  // ɑ
            ['\u0250'] = 70,  // ɐ
            ['\u0252'] = 71,  // ɒ
            ['\u00e6'] = 72,  // æ
            ['\u03b2'] = 75,  // β
            ['\u0254'] = 76,  // ɔ
            ['\u0255'] = 77,  // ɕ
            ['\u00e7'] = 78,  // ç
            ['\u0256'] = 80,  // ɖ
            ['\u00f0'] = 81,  // ð
            ['\u02a4'] = 82,  // ʤ
            ['\u0259'] = 83,  // ə
            ['\u025a'] = 85,  // ɚ
            ['\u025b'] = 86,  // ɛ
            ['\u025c'] = 87,  // ɜ
            ['\u025f'] = 90,  // ɟ
            ['\u0261'] = 92,  // ɡ
            ['\u0265'] = 99,  // ɥ
            ['\u0268'] = 101, // ɨ
            ['\u026a'] = 102, // ɪ
            ['\u029d'] = 103, // ʝ
            ['\u026f'] = 110, // ɯ
            ['\u0270'] = 111, // ɰ
            ['\u014b'] = 112, // ŋ
            ['\u0273'] = 113, // ɳ
            ['\u0272'] = 114, // ɲ
            ['\u0274'] = 115, // ɴ
            ['\u00f8'] = 116, // ø
            ['\u0278'] = 118, // ɸ
            ['\u03b8'] = 119, // θ
            ['\u0153'] = 120, // œ
            ['\u0279'] = 123, // ɹ
            ['\u027e'] = 125, // ɾ
            ['\u027b'] = 126, // ɻ
            ['\u0281'] = 128, // ʁ
            ['\u027d'] = 129, // ɽ
            ['\u0282'] = 130, // ʂ
            ['\u0283'] = 131, // ʃ
            ['\u0288'] = 132, // ʈ
            ['\u02a7'] = 133, // ʧ
            ['\u028a'] = 135, // ʊ
            ['\u028b'] = 136, // ʋ
            ['\u028c'] = 138, // ʌ
            ['\u0263'] = 139, // ɣ
            ['\u0264'] = 140, // ɤ
            ['\u03c7'] = 142, // χ
            ['\u028e'] = 143, // ʎ
            ['\u0292'] = 147, // ʒ
            ['\u0294'] = 148, // ʔ
            ['\u02c8'] = 156, // ˈ
            ['\u02cc'] = 157, // ˌ
            ['\u02d0'] = 158, // ː
            ['\u02b0'] = 162, // ʰ
            ['\u02b2'] = 164, // ʲ
            ['\u2193'] = 169, // ↓
            ['\u2192'] = 171, // →
            ['\u2197'] = 172, // ↗
            ['\u2198'] = 173, // ↘
            ['\u1d7b'] = 177, // ᵻ
        };
        return map.ToFrozenDictionary();
    }

    /// <summary>True when <paramref name="c"/> is a non-pad Kokoro phoneme/punctuation symbol.</summary>
    public static bool IsPhonemeSymbol(char c) => c != '$' && SymbolToId.ContainsKey(c);

    /// <summary>Drop any characters not present in Kokoro's vocabulary (excluding pad '$').</summary>
    public static string FilterToVocab(string? phonemes)
    {
        if (string.IsNullOrEmpty(phonemes)) return "";
        var sb = new StringBuilder(phonemes.Length);
        foreach (char c in phonemes)
        {
            if (IsPhonemeSymbol(c))
                sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Convert a Kokoro IPA string to vocabulary token ids (without BOS/EOS pad tokens).</summary>
    public static long[] PhonemesToIds(string? phonemes)
    {
        if (string.IsNullOrEmpty(phonemes)) return [];
        var ids = new List<long>(phonemes.Length);
        foreach (char c in phonemes)
        {
            if (c != '$' && SymbolToId.TryGetValue(c, out long id))
                ids.Add(id);
        }
        return ids.ToArray();
    }

    /// <summary>Wrap a non-pad phoneme token sequence with Kokoro BOS=0 and EOS=0 pad tokens.</summary>
    public static long[] WrapWithPad(ReadOnlySpan<long> phonemeIds)
    {
        if (phonemeIds.Length > MaxPhonemeTokens)
            throw new ArgumentOutOfRangeException(
                nameof(phonemeIds),
                $"Kokoro accepts at most {MaxPhonemeTokens} phoneme tokens per inference call (got {phonemeIds.Length}).");

        var padded = new long[phonemeIds.Length + 2];
        padded[0] = PadTokenId;
        phonemeIds.CopyTo(padded.AsSpan(1));
        padded[^1] = PadTokenId;
        return padded;
    }

    /// <summary>
    /// Normalize a language tag or voice id prefix to one of Kokoro's canonical language keys:
    /// <c>en-us</c>, <c>en-gb</c>, <c>es</c>, <c>fr-fr</c>, <c>hi</c>, <c>it</c>, <c>pt-br</c>, <c>zh</c>, <c>ja</c>.
    /// </summary>
    public static string NormalizeLanguage(string? language, string? voiceId = null)
    {
        if (!string.IsNullOrWhiteSpace(language))
        {
            string norm = language.Trim().ToLowerInvariant().Replace('_', '-');
            switch (norm)
            {
                case "a":
                case "en-us":
                    return "en-us";
                case "en":
                    // Preserve British Kokoro voices (bf_*/bm_*) when callers pass bare "en" (e.g. ScriptDetector).
                    return !string.IsNullOrWhiteSpace(voiceId) && LanguageFromVoiceId(voiceId) == "en-gb"
                        ? "en-gb"
                        : "en-us";
                case "b":
                case "en-gb":
                case "en-uk":
                case "en-gb-x-rp":
                    return "en-gb";
                case "e":
                case "es":
                case "es-es":
                case "es-419":
                case "es-mx":
                    return "es";
                case "f":
                case "fr":
                case "fr-fr":
                    return "fr-fr";
                case "h":
                case "hi":
                case "hi-in":
                    return "hi";
                case "i":
                case "it":
                case "it-it":
                    return "it";
                case "p":
                case "pt":
                case "pt-br":
                case "pt-pt":
                    return "pt-br";
                case "z":
                case "zh":
                case "zh-cn":
                case "zh-hans":
                case "zh-tw":
                case "cmn":
                    return "zh";
                case "j":
                case "ja":
                case "ja-jp":
                case "jp":
                    return "ja";
            }

            if (norm.StartsWith("en-gb", StringComparison.Ordinal)) return "en-gb";
            if (norm.StartsWith("en-", StringComparison.Ordinal)) return "en-us";
            if (norm.StartsWith("es-", StringComparison.Ordinal)) return "es";
            if (norm.StartsWith("fr-", StringComparison.Ordinal)) return "fr-fr";
            if (norm.StartsWith("hi-", StringComparison.Ordinal)) return "hi";
            if (norm.StartsWith("it-", StringComparison.Ordinal)) return "it";
            if (norm.StartsWith("pt-", StringComparison.Ordinal)) return "pt-br";
            if (norm.StartsWith("zh-", StringComparison.Ordinal)) return "zh";
            if (norm.StartsWith("ja-", StringComparison.Ordinal)) return "ja";
        }

        return LanguageFromVoiceId(voiceId);
    }

    /// <summary>Infer canonical Kokoro language key from the voice id's first letter (e.g. <c>bf_emma</c> -> <c>en-gb</c>).</summary>
    public static string LanguageFromVoiceId(string? voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId)) return "en-us";
        string bare = VoiceId.Parse(voiceId).Bare;
        if (bare.Length == 0) return "en-us";
        return char.ToLowerInvariant(bare[0]) switch
        {
            'a' => "en-us",
            'b' => "en-gb",
            'e' => "es",
            'f' => "fr-fr",
            'h' => "hi",
            'i' => "it",
            'j' => "ja",
            'p' => "pt-br",
            'z' => "zh",
            _ => "en-us",
        };
    }

    /// <summary>True for Mandarin Chinese (<c>zh</c>) and Japanese (<c>ja</c>), which must NEVER invoke espeak-ng.</summary>
    public static bool IsCjkLanguage(string? language)
    {
        string norm = NormalizeLanguage(language);
        return norm is "zh" or "ja";
    }

    /// <summary>True for the 6 espeak-backed Kokoro languages (EN US/GB, ES, FR, HI, IT, PT-BR).</summary>
    public static bool IsEspeakLanguage(string? language) => !IsCjkLanguage(language);

    /// <summary>
    /// Map a canonical Kokoro language key to the exact voice name accepted by
    /// <c>espeak_SetVoiceByName</c> in VibeSuperTonic's pinned <c>espeak-ng</c> payload.
    /// Returns <c>null</c> for <c>zh</c> and <c>ja</c> (which must never call espeak-ng).
    /// </summary>
    public static string? EspeakVoiceFor(string? kokoroLanguage)
    {
        string norm = NormalizeLanguage(kokoroLanguage);
        return norm switch
        {
            "en-us" => "en-us",
            // espeak_SetVoiceByName("en-gb") returns EE_NOT_FOUND in shipped espeak-ng;
            // "en" is the standard British English voice file (gmw/en) used by kokoro-js.
            "en-gb" => "en",
            "es" => "es",
            // espeak_SetVoiceByName("fr-fr") returns EE_NOT_FOUND; voice file is roa/fr.
            "fr-fr" => "fr",
            "hi" => "hi",
            "it" => "it",
            "pt-br" => "pt-br",
            "zh" => null,
            "ja" => null,
            _ => null,
        };
    }

    /// <summary>
    /// Load a Kokoro voice style binary (<c>*.bin</c>, little-endian float32 tensor of shape
    /// <c>[N, 1, 256]</c>, normally N=510 = 522,240 bytes) from <paramref name="binPath"/>.
    /// </summary>
    public static float[] LoadVoiceStyle(string binPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(binPath);
        if (!File.Exists(binPath))
            throw new FileNotFoundException($"Kokoro voice style file not found: {binPath}", binPath);

        byte[] raw = File.ReadAllBytes(binPath);
        return ParseVoiceStyle(raw, binPath);
    }

    /// <summary>Parse little-endian float32 voice style bytes into a flat <c>[N * 256]</c> array.</summary>
    public static float[] ParseVoiceStyle(ReadOnlySpan<byte> raw, string? sourceLabel = null)
    {
        if (raw.Length < MinStylePackBytes || raw.Length % MinStylePackBytes != 0)
        {
            throw new InvalidDataException(
                $"Kokoro voice style '{sourceLabel ?? "(memory)"}' has invalid byte length {raw.Length} " +
                $"(expected a positive multiple of {MinStylePackBytes} bytes).");
        }

        int floatCount = raw.Length / sizeof(float);
        var floats = new float[floatCount];
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.Cast<byte, float>(raw).CopyTo(floats);
        }
        else
        {
            for (int i = 0; i < floatCount; i++)
                floats[i] = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(i * 4, 4));
        }

        return floats;
    }

    /// <summary>
    /// Select the 256-float style embedding for a sub-chunk containing
    /// <paramref name="phonemeTokenCount"/> non-pad tokens, matching upstream
    /// <c>kokoro-js</c>/<c>KPipeline</c> bounds clamping.
    /// </summary>
    public static ReadOnlySpan<float> SelectStyleVector(ReadOnlySpan<float> voicePack, int phonemeTokenCount)
    {
        if (voicePack.Length < StyleDim || voicePack.Length % StyleDim != 0)
            throw new ArgumentException($"Voice style pack length ({voicePack.Length}) must be a positive multiple of {StyleDim}.", nameof(voicePack));

        int rows = voicePack.Length / StyleDim;
        // Upstream hexgrad/Kokoro-82M uses pack[len(ps) - 1] over 510 rows (1..510 -> 0..509).
        int index = Math.Clamp(Math.Max(1, phonemeTokenCount) - 1, 0, rows - 1);
        return voicePack.Slice(index * StyleDim, StyleDim);
    }
}
