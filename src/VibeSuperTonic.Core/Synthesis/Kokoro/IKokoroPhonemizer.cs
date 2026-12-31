namespace VibeSuperTonic.Core.Synthesis.Kokoro;

/// <summary>
/// One source word or punctuation token paired with its UTF-16 span in the chunk text
/// and its Kokoro v1.0 IPA phoneme sequence.
/// </summary>
/// <param name="Text">Original surface slice in the chunk text.</param>
/// <param name="CharOffset">UTF-16 character offset in the chunk text handed to the synthesizer.</param>
/// <param name="CharLength">UTF-16 character length in the chunk text.</param>
/// <param name="Phonemes">Kokoro IPA phoneme symbols (filtered to Kokoro's vocabulary).</param>
/// <param name="HasTrailingSpace">Whether a single space separator token (<c>' '</c>, id 16) follows this token.</param>
/// <param name="IsWord">True for speakable words that emit <see cref="WordTiming"/> boundaries; false for standalone punctuation.</param>
public readonly record struct KokoroPhonemeToken(
    string Text,
    int CharOffset,
    int CharLength,
    string Phonemes,
    bool HasTrailingSpace,
    bool IsWord = true);

/// <summary>
/// Result of phonemizing one chunk for Kokoro 82M: the assembled Kokoro IPA string
/// together with per-token UTF-16 spans for 510-token sub-chunking and exact
/// duration-to-<see cref="WordTiming"/> alignment.
/// </summary>
/// <param name="Phonemes">Full Kokoro IPA phoneme string across all tokens.</param>
/// <param name="Tokens">Ordered word and punctuation tokens with chunk-local UTF-16 spans.</param>
public readonly record struct KokoroPhonemization(
    string Phonemes,
    IReadOnlyList<KokoroPhonemeToken> Tokens)
{
    public static readonly KokoroPhonemization Empty = new("", Array.Empty<KokoroPhonemeToken>());
}

/// <summary>
/// Platform-agnostic phonemizer seam for Kokoro 82M.
///
/// <para>Implementations live where their dependencies belong: pure-C# English
/// (<see cref="KokoroDictPhonemizer"/>) and CJK (<see cref="KokoroCjkDictPhonemizer"/>)
/// dictionary phonemizers live in <c>VibeSuperTonic.Core</c> (Windows MIT ZIP + Linux),
/// while the Linux <c>espeak-ng</c> adapter (<c>KokoroEspeakPhonemizer</c>) lives in
/// <c>VibeSuperTonic.Onnx.Ort</c> so Windows <c>VibeSuperTonic.Engine</c> never references
/// <c>VibeSuperTonic.Piper</c>.</para>
/// </summary>
public interface IKokoroPhonemizer
{
    /// <summary>Whether this phonemizer handles <paramref name="kokoroLanguage"/> (e.g. <c>en-us</c>, <c>es</c>, <c>zh</c>, <c>ja</c>).</summary>
    bool SupportsLanguage(string kokoroLanguage);

    /// <summary>Convert chunk text to Kokoro IPA phonemes and UTF-16-aligned word tokens.</summary>
    KokoroPhonemization Phonemize(string text, string kokoroLanguage, CancellationToken cancellationToken = default);

    /// <summary>Drop any cached on-disk lexicon tables so memory can be reclaimed on idle unload.</summary>
    void Invalidate() { }
}
