using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Text;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Item 84: a long second chunk is cut at a comma, and chunk edges are trimmed
/// so a boundary sounds like the voice's own pause (EdgeSilence). Assertions
/// are on chunk text and frame counts, never on listening.
/// </summary>
public class ChunkEdgeTests
{
    private const int Rate = 44100;

    /// <summary>Silence, a tone, silence: the shape Supertonic renders.</summary>
    private static short[] Shaped(int leadMs, int toneMs, int trailMs)
    {
        var x = new short[(leadMs + toneMs + trailMs) * Rate / 1000];
        int a = leadMs * Rate / 1000, b = a + toneMs * Rate / 1000;
        for (int i = a; i < b; i++) x[i] = (short)(i % 2 == 0 ? 10000 : -10000);
        return x;
    }

    // ------------------------------------------------------------ EdgeSilence

    [Fact]
    public void Edges_are_cut_to_what_is_kept_and_speech_is_untouched()
    {
        var pcm = Shaped(500, 400, 700);
        var t = EdgeSilence.Trim(pcm, Rate, 250, 150);
        Assert.Equal((250 + 400 + 150) * Rate / 1000, t.Length);
        Assert.Equal(400 * Rate / 1000, t.Count(v => v != 0));
    }

    [Fact]
    public void A_negative_keep_leaves_that_side_alone()
    {
        var pcm = Shaped(500, 400, 700);
        Assert.Equal((500 + 400 + 150) * Rate / 1000, EdgeSilence.Trim(pcm, Rate, -1, 150).Length);
        Assert.Same(pcm, EdgeSilence.Trim(pcm, Rate, -1, -1));
    }

    [Fact]
    public void Silence_alone_and_short_edges_come_back_unchanged()
    {
        var quiet = new short[Rate];
        Assert.Same(quiet, EdgeSilence.Trim(quiet, Rate, 0, 0));
        var tight = Shaped(100, 400, 100);
        Assert.Same(tight, EdgeSilence.Trim(tight, Rate, 250, 250));
    }

    [Fact]
    public void EdgeSilence_large_keep_ms_does_not_overflow()
    {
        var pcm44 = Shaped(500, 400, 700);
        Assert.Same(pcm44, EdgeSilence.Trim(pcm44, Rate, 50_000_000, 50_000_000));

        var pcm48 = Shaped(500, 400, 700);
        Assert.Same(pcm48, EdgeSilence.Trim(pcm48, 48000, int.MaxValue, int.MaxValue));
    }

    // ------------------------------------------------------------ the cut

    private const string ShortThenLong =
        "That last one reversed a rule outright. Resolution treated a language as a request and fell back to the first voice for it, " +
        "which meant every client that had never picked a voice would replace the user's own default with whatever sorted first.";

    [Fact]
    public void Off_by_default_the_second_chunk_stays_whole()
    {
        var chunks = SentenceChunker.Chunk(ShortThenLong, 200, 100, 64);
        Assert.Equal("That last one reversed a rule outright.", chunks[0]);
        Assert.StartsWith("Resolution", chunks[1]);
        Assert.EndsWith("sorted first.", chunks[1]);
    }

    [Fact]
    public void On_the_second_chunk_is_cut_after_a_comma_within_three_leads()
    {
        var chunks = SentenceChunker.Chunk(ShortThenLong, 200, 100, 64, cutSecondAtClause: true);
        Assert.Equal("That last one reversed a rule outright.", chunks[0]);
        Assert.EndsWith("first voice for it,", chunks[1]);
        Assert.True(chunks[1].Length <= Math.Max(3 * chunks[0].Length, SentenceChunker.MinAllowedMaxChars),
            $"second chunk is {chunks[1].Length} characters");
        Assert.StartsWith("which meant", chunks[2]);
        Assert.Equal(ShortThenLong, string.Join(" ", chunks));
    }

    [Fact]
    public void With_no_comma_in_reach_the_second_chunk_stays_whole()
    {
        string text = "That last one reversed a rule outright. Resolution treated a language as a request and fell back to the first voice " +
                      "for it which meant every client that had never picked a voice would replace the default.";
        var chunks = SentenceChunker.Chunk(text, 200, 100, 64, cutSecondAtClause: true);
        Assert.Equal(2, chunks.Count);
    }

    [Theory]
    [InlineData("A sentence.", true)]
    [InlineData("Is it?", true)]
    [InlineData("He said \"stop.\"", true)]
    [InlineData("文。", true)]
    [InlineData("first voice for it,", false)]
    [InlineData("a dependency —", false)]
    [InlineData("no mark at all", false)]
    public void EndsSentence_reads_the_last_mark(string chunk, bool expected) =>
        Assert.Equal(expected, SentenceChunker.EndsSentence(chunk));

    // ------------------------------------------------------------ the session

    private static async Task<long> FramesWritten(string text, bool trim, int silenceMs)
    {
        var synth = new FakeSynthesizer(Rate) { Produce = _ => Shaped(500, 400, 700) };
        var sink = new FakeSink(Rate);
        using var session = new SpeechSession(synth, sink, new SpeechSessionOptions(
            MaxChunkChars: 200, MinChunkChars: 100, LeadChunkChars: 64, PrimeMs: 10,
            InterChunkSilenceMs: silenceMs, CutSecondAtClause: trim, TrimChunkEdges: trim));
        Assert.True(session.Speak(text, new SupertonicOptions("M1", "en")));
        await session.Completion;
        Assert.Equal(trim ? 3 : 2, synth.Rendered.Count);
        return sink.WrittenFrames;
    }

    [Fact]
    public async Task Off_every_chunk_keeps_its_edges_and_every_gap_is_written()
    {
        long frames = await FramesWritten(ShortThenLong, trim: false, silenceMs: 200);
        Assert.Equal(2L * (1600 * Rate / 1000) + 200 * Rate / 1000, frames);
    }

    [Fact]
    public async Task On_a_sentence_end_keeps_250_ms_a_side_and_a_cut_150_with_no_gap()
    {
        long frames = await FramesWritten(ShortThenLong, trim: true, silenceMs: 200);
        int ms(int v) => v * Rate / 1000;
        long expected =
            ms(500) + ms(400) + ms(250)          // lead: start kept, ends a sentence
            + ms(200)                            // the gap after a sentence end
            + ms(250) + ms(400) + ms(150)        // second: after a sentence end, cut at the comma
            + ms(150) + ms(400) + ms(700);       // third: after the cut, last chunk keeps its end
        Assert.Equal(expected, frames);
    }

    // --------------------------------------------------- #123 multi-sentence & CJK

    [Fact]
    public void CutSecondAtClause_prefers_sentence_boundary_when_second_chunk_has_multiple_sentences()
    {
        const string s1 = "Opening sentence is twenty8.";
        const string s2 = "Second sentence is forty characters now.";
        const string s3 = "Third has a comma right here, and continues on for plenty more characters to exceed eighty-four total.";
        string text = $"{s1} {s2} {s3}";

        var chunks = SentenceChunker.Chunk(text, 200, 100, 64, cutSecondAtClause: true);

        Assert.Equal(s1, chunks[0]);
        Assert.Equal(s2, chunks[1]);
        Assert.True(SentenceChunker.EndsSentence(chunks[1]));
    }

    [Theory]
    [InlineData('\u3001')]
    [InlineData('\uFF0C')]
    [InlineData('\uFF1B')]
    [InlineData('\uFF1A')]
    public void CutSecondAtClause_supports_CJK_soft_clause_marks(char mark)
    {
        const string s1 = "最初の短い文です。";
        string s2 = new string('あ', 45) + mark + new string('い', 65) + "。";
        string text = s1 + s2;

        var chunks = SentenceChunker.Chunk(text, 200, 100, 64, cutSecondAtClause: true);

        Assert.True(chunks.Count >= 3, $"expected >= 3 chunks, got {chunks.Count}");
        Assert.True(chunks[1].Length <= 80, $"second chunk length {chunks[1].Length} > 80");
        Assert.Equal(mark, chunks[1][^1]);
        Assert.Equal(text, string.Concat(chunks));
    }

    [Fact]
    public void CutSecondAtClause_supports_curly_quote_comma_and_EndsSentence_guillemets()
    {
        const string text =
            "She nodded once. " +
            "He answered slowly, \u201Cthis is the exact moment,\u201D before walking right out of the quiet room without looking back again.";

        var chunks = SentenceChunker.Chunk(text, 200, 100, 64, cutSecondAtClause: true);

        Assert.True(chunks.Count >= 3);
        Assert.EndsWith(",\u201D", chunks[1]);
        Assert.True(chunks[1].Length <= 80);

        Assert.True(SentenceChunker.EndsSentence("Il dit \u00ABOui.\u00BB"));
        Assert.True(SentenceChunker.EndsSentence("Er sagt \u203AJa.\u203A"));
    }
}
