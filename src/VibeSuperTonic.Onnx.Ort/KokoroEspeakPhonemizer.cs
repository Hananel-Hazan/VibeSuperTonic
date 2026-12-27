using System.Text;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Piper;
using VibeSuperTonic.Piper;

namespace VibeSuperTonic.Onnx.Ort;

/// <summary>
/// Linux <c>espeak-ng</c>-backed Kokoro phonemizer wrapping <see cref="EspeakPhonemizer"/>
/// (via <see cref="IPhonemizer"/>) for the 6 espeak-backed Kokoro languages:
/// <c>en-us</c>, <c>en-gb</c>, <c>es</c>, <c>fr-fr</c>, <c>hi</c>, <c>it</c>, and <c>pt-br</c>.
///
/// <para><b>Lives in <c>VibeSuperTonic.Onnx.Ort</c>, NEVER in <c>Onnx.Shared</c>:</b>
/// Windows <c>VibeSuperTonic.Engine</c> does not reference <c>VibeSuperTonic.Piper</c>
/// (keeping the Windows ZIP 100% MIT + Apache-2.0).</para>
///
/// <para><b>Hard CJK guard:</b> <c>zh</c> and <c>ja</c> are NEVER passed to
/// <c>espeak-ng</c> (<see cref="SupportsLanguage"/> returns <c>false</c> and
/// <see cref="Phonemize"/> throws <see cref="NotSupportedException"/>). This guarantees
/// <c>ja</c> is never requested from <c>espeak-ng-data</c>.</para>
/// </summary>
public sealed class KokoroEspeakPhonemizer : IKokoroPhonemizer
{
    private readonly IPhonemizer _espeak;

    /// <summary>Wrap the process-wide <see cref="EspeakPhonemizer"/> (caller retains lifetime ownership).</summary>
    public KokoroEspeakPhonemizer(EspeakPhonemizer espeak)
        : this((IPhonemizer)(espeak ?? throw new ArgumentNullException(nameof(espeak))))
    {
    }

    /// <summary>Wrap any <see cref="IPhonemizer"/> backed by <c>espeak-ng</c> (also enables deterministic unit testing).</summary>
    public KokoroEspeakPhonemizer(IPhonemizer espeak)
    {
        _espeak = espeak ?? throw new ArgumentNullException(nameof(espeak));
    }

    /// <inheritdoc/>
    public bool SupportsLanguage(string kokoroLanguage) =>
        KokoroVocab.EspeakVoiceFor(kokoroLanguage) is not null;

    /// <inheritdoc/>
    public KokoroPhonemization Phonemize(
        string text,
        string kokoroLanguage,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string normLang = KokoroVocab.NormalizeLanguage(kokoroLanguage);
        string? espeakVoice = KokoroVocab.EspeakVoiceFor(normLang);
        if (espeakVoice is null)
        {
            throw new NotSupportedException(
                $"Kokoro language '{normLang}' must not use espeak-ng. " +
                "Use KokoroCjkDictPhonemizer (downloaded zh/ja lexicon pack) instead.");
        }

        if (string.IsNullOrWhiteSpace(text))
            return KokoroPhonemization.Empty;

        var segments = KokoroTextNormalizer.SplitSegments(text);
        if (segments.Count == 0)
            return KokoroPhonemization.Empty;

        var tokens = new List<KokoroPhonemeToken>(segments.Count * 4);
        var rawIpaSb = new StringBuilder();

        for (int s = 0; s < segments.Count; s++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var seg = segments[s];
            string slice = text.Substring(seg.Start, seg.Length);

            if (seg.IsPunctuation)
            {
                string punct = KokoroTextNormalizer.MapPunctuation(slice);
                if (punct.Length == 0) continue;

                bool isOpening = punct[0] is '(' or '“';
                if (!isOpening && tokens.Count > 0 && tokens[^1].HasTrailingSpace)
                    tokens[^1] = tokens[^1] with { HasTrailingSpace = false };

                bool spaceAfter = !isOpening && s + 1 < segments.Count;
                tokens.Add(new KokoroPhonemeToken(
                    slice, seg.Start, seg.Length, punct, HasTrailingSpace: spaceAfter, IsWord: false));
                continue;
            }

            // Phonemize the entire clause/phrase in one espeak call so coarticulation,
            // stress, numbers, and French/Spanish/Hindi/Italian/Portuguese phrase rules
            // stay natural, then align IPA words back onto exact UTF-16 word spans.
            var sentences = _espeak.Phonemize(espeakVoice, slice);
            if (sentences.Count == 0) continue;

            rawIpaSb.Clear();
            for (int si = 0; si < sentences.Count; si++)
            {
                if (si > 0 && rawIpaSb.Length > 0 && rawIpaSb[^1] != ' ')
                    rawIpaSb.Append(' ');
                foreach (string sym in sentences[si])
                    rawIpaSb.Append(sym);
            }

            string kokoroIpa = KokoroTextNormalizer.ConvertEspeakIpa(rawIpaSb.ToString(), normLang);
            if (kokoroIpa.Length == 0) continue;

            bool hasFollowingSpoken = s + 1 < segments.Count && !segments[s + 1].IsPunctuation;
            KokoroTextNormalizer.AlignPhrasePhonemesToWords(
                text, seg.Start, seg.Length, kokoroIpa, hasFollowingSpoken, tokens);
        }

        if (tokens.Count > 0 && tokens[^1].HasTrailingSpace)
            tokens[^1] = tokens[^1] with { HasTrailingSpace = false };

        string assembled = KokoroTextNormalizer.AssemblePhonemes(tokens);
        return new KokoroPhonemization(assembled, tokens);
    }
}
