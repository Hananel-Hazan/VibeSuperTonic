using System.Diagnostics;
using System.Runtime.CompilerServices;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Telemetry;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Times every render (batch and streaming) for the <c>diagnostics</c> verb and
/// forwards <see cref="ISynthesizer.SynthesizeDetailed"/> and
/// <see cref="IStreamingSynthesizer"/> without losing word timings, mixed-rate
/// sample rates, or streaming blocks.
///
/// <para><b>Why a wrapper at the top.</b> The only other place that times a render
/// is <see cref="ProviderSwitchingSynthesizer"/>, which sits below the engine
/// registry and therefore never sees Piper/Kokoro/Phonon/BlueTTS voices — a
/// diagnostics panel built on it would go blank the moment somebody chose one.
/// This decorator wraps what the <see cref="Core.Session.SpeechSession"/> holds,
/// so every engine passes through it.</para>
///
/// <para><b>It records successes only.</b> A render that threw — a cancellation
/// from a stop, a GPU fault the switch is about to recover from — measured
/// nothing about throughput. Failures reach the tracker through the session's
/// <see cref="Core.Session.SessionEventKind.Error"/> event, which is the one place
/// a failed utterance is reported exactly once.</para>
/// </summary>
internal sealed class DiagnosticSynthesizer : IStreamingSynthesizer
{
    private readonly ISynthesizer _inner;
    private readonly DiagnosticsTracker _tracker;

    public DiagnosticSynthesizer(ISynthesizer inner, DiagnosticsTracker tracker)
    {
        _inner = inner;
        _tracker = tracker;
    }

    public int SampleRate => _inner.SampleRate;

    public short[] Synthesize(string text, SynthesisOptions options, CancellationToken cancellationToken = default) =>
        SynthesizeDetailed(text, options, cancellationToken).Pcm;

    public SynthesisResult SynthesizeDetailed(
        string text,
        SynthesisOptions options,
        CancellationToken cancellationToken = default)
    {
        long started = Stopwatch.GetTimestamp();
        var result = _inner.SynthesizeDetailed(text, options, cancellationToken);

        try
        {
            int rate = result.SampleRate > 0 ? result.SampleRate : _inner.SampleRate;
            if (rate > 0 && result.Pcm.Length > 0)
            {
                _tracker.RecordRender(
                    Stopwatch.GetElapsedTime(started).TotalSeconds,
                    result.Pcm.Length / (double)rate);
            }
        }
        catch
        {
            // Bookkeeping must never fail an utterance that already has its audio.
        }

        return result;
    }

    public bool CanStream(SynthesisOptions options) =>
        _inner is IStreamingSynthesizer streaming && streaming.CanStream(options);

    public async IAsyncEnumerable<StreamingAudioBlock> SynthesizeStreamAsync(
        string text,
        SynthesisOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_inner is not IStreamingSynthesizer streaming || !streaming.CanStream(options))
        {
            var result = SynthesizeDetailed(text, options, cancellationToken);
            yield return new StreamingAudioBlock(result.Pcm, result.SampleRate, IsFinal: true, result.WordTimings);
            yield break;
        }

        long started = Stopwatch.GetTimestamp();
        bool firstBlockRecorded = false;
        long totalSamples = 0;
        int rate = 0;

        await foreach (var block in streaming.SynthesizeStreamAsync(text, options, cancellationToken)
                           .WithCancellation(cancellationToken))
        {
            if (block.SampleRate > 0) rate = block.SampleRate;
            if (block.Pcm.Length > 0)
            {
                if (!firstBlockRecorded)
                {
                    firstBlockRecorded = true;
                    try { _tracker.RecordFirstBlock(Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
                    catch { }
                }
                totalSamples += block.Pcm.Length;
            }

            yield return block;
        }

        try
        {
            if (!cancellationToken.IsCancellationRequested && totalSamples > 0)
            {
                int effectiveRate = rate > 0 ? rate : _inner.SampleRate;
                if (effectiveRate > 0)
                {
                    _tracker.RecordRender(
                        Stopwatch.GetElapsedTime(started).TotalSeconds,
                        totalSamples / (double)effectiveRate);
                }
            }
        }
        catch
        {
            // Bookkeeping must never fail a completed stream.
        }
    }

    public Task PreloadAsync(CancellationToken cancellationToken = default) =>
        _inner.PreloadAsync(cancellationToken);

    /// <summary>
    /// Not the inner synthesizer's to dispose through here: <c>Program</c> owns
    /// <c>engines</c> with its own <c>using</c>, and disposing it twice is the
    /// shape of bug a shutdown path should not have.
    /// </summary>
    public void Dispose() { }
}
