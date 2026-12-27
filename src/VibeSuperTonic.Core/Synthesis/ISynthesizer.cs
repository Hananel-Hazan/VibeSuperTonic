namespace VibeSuperTonic.Core.Synthesis;

/// <summary>
/// Model-reported audio frame timing for one word inside a synthesized chunk,
/// in chunk-local character and sample-frame coordinates.
/// </summary>
/// <param name="CharOffset">UTF-16 character offset of the word in the chunk text handed to the synthesizer.</param>
/// <param name="CharLength">UTF-16 character length of the word in the chunk text.</param>
/// <param name="StartFrame">Audio frame index from the start of the chunk's PCM buffer.</param>
/// <param name="EndFrame">Exclusive audio frame index at the end of the word.</param>
public readonly record struct WordTiming(
    int CharOffset,
    int CharLength,
    int StartFrame,
    int EndFrame);

/// <summary>
/// Full result of synthesizing one chunk: PCM samples, their native sample rate,
/// and optional model-reported word timings (e.g. Kokoro 82M durations).
/// </summary>
/// <param name="Pcm">16-bit mono PCM samples at <paramref name="SampleRate"/>.</param>
/// <param name="SampleRate">Sample rate of <paramref name="Pcm"/> in Hz.</param>
/// <param name="WordTimings">Optional chunk-local word timings, or null when proportional placement should be used.</param>
public sealed record SynthesisResult(
    short[] Pcm,
    int SampleRate,
    IReadOnlyList<WordTiming>? WordTimings = null);

/// <summary>
/// One incremental audio block produced by an <see cref="IStreamingSynthesizer"/>.
/// </summary>
/// <param name="Pcm">16-bit mono PCM samples for this block at <paramref name="SampleRate"/>.</param>
/// <param name="SampleRate">Sample rate of <paramref name="Pcm"/> in Hz.</param>
/// <param name="IsFinal">True on the final block of the chunk.</param>
/// <param name="WordTimings">
/// Optional word timings associated with this block, expressed in <b>block-local</b>
/// raw input sample-frame coordinates relative to the start of this block's <paramref name="Pcm"/>
/// (<c>[0, Pcm.Length]</c>), with <see cref="WordTiming.CharOffset"/> in chunk-text coordinates.
/// <see cref="Session.SpeechSession"/> accumulates block lengths into chunk-relative raw frames
/// before transforming through <see cref="Audio.StreamingChunkPostProcessor"/>.
/// </param>
public sealed record StreamingAudioBlock(
    short[] Pcm,
    int SampleRate,
    bool IsFinal = false,
    IReadOnlyList<WordTiming>? WordTimings = null);

/// <summary>
/// Turns text into PCM. The one seam between Core and ONNX Runtime.
///
/// Core cannot reference ORT at all — the DirectML and CPU builds ship the same
/// managed assembly name with different managed API surfaces, so an assembly
/// shared by both hosts can reference neither (R-13). Everything that touches
/// ORT therefore lives behind this interface, in a per-platform backend:
/// DirectML plus device-loss recovery on Windows, plain CPU on Linux.
///
/// The cancellation token is not decoration. Stopping speech has to cancel the
/// inference that is already running, not merely stop consuming its output — the
/// pipeline renders ahead, so at any moment there is typically a Run in flight
/// that can take seconds, and letting it finish leaves the next utterance queued
/// behind a dead one (R-8). The vendored SDK already threads a token down to
/// _Infer, so the plumbing exists; this makes it part of the contract instead of
/// an implementation detail a backend might forget.
/// </summary>
public interface ISynthesizer : IDisposable
{
    /// <summary>Output sample rate in Hz. Loading the model may be required to answer.</summary>
    int SampleRate { get; }

    /// <summary>
    /// Render one chunk to 16-bit mono PCM at <see cref="SampleRate"/>.
    /// Callers chunk first via <c>SentenceChunker</c>; this renders what it is given.
    /// </summary>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> fires, including mid-inference.
    /// </exception>
    short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Render one chunk together with its sample rate and optional model-reported
    /// word timings. Decorators (such as <c>DiagnosticSynthesizer</c> and
    /// <c>ProviderSwitchingSynthesizer</c>) must forward this method rather than
    /// downgrading to <see cref="Synthesize"/>, which would silently drop
    /// <see cref="WordTiming"/> metadata and per-chunk sample rate.
    /// </summary>
    SynthesisResult SynthesizeDetailed(
        string text,
        SynthesisOptions options,
        CancellationToken cancellationToken = default)
    {
        short[] pcm = Synthesize(text, options, cancellationToken);
        return new SynthesisResult(pcm, SampleRate, WordTimings: null);
    }

    /// <summary>
    /// Load the model set ahead of first use. Idempotent and safe to call
    /// concurrently. Cold load is seconds; a host that skips this pays it on the
    /// first thing the user asks to hear.
    /// </summary>
    Task PreloadAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional streaming capability for synthesizers that emit audio blocks
/// incrementally as decoding progresses (e.g. Phonon 31M ~640 ms blocks).
/// </summary>
public interface IStreamingSynthesizer : ISynthesizer
{
    /// <summary>
    /// Whether this instance will stream for <paramref name="options"/>.
    /// Routing registries and decorators implement <see cref="IStreamingSynthesizer"/>
    /// unconditionally to forward streaming engines, and answer false here when
    /// the selected engine is batch-only (Supertonic, Piper, Kokoro, BlueTTS).
    /// </summary>
    bool CanStream(SynthesisOptions options) => true;

    /// <summary>
    /// Render one chunk incrementally, yielding blocks as soon as audio frames
    /// are decoded.
    /// </summary>
    IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
        string text,
        SynthesisOptions options,
        CancellationToken cancellationToken = default);
}
