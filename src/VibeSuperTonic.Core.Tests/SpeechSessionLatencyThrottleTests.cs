using System.Diagnostics;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// Phase 2 Milestone 2 verification tests for <see cref="SpeechSession"/>'s
/// 100 ms (~10 Hz) <see cref="IAudioSink.LatencyUsec"/> query throttling and
/// fast-sink refresh / underrun accuracy.
/// </summary>
public sealed class SpeechSessionLatencyThrottleTests
{
    private static readonly SupertonicOptions Voice = new("M1", "en");

    private sealed class PacedCountingSink : IAudioSink
    {
        private long _written;
        private int _writeCount;
        private int _latencyQueryCount;
        private volatile bool _drained;
        private Stopwatch? _paceClock;

        public PacedCountingSink(int sampleRate = 44100) => SampleRate = sampleRate;

        public int SampleRate { get; }
        public long BufferFrames { get; set; } = 4410; // 100 ms
        public bool RealTimePaced { get; set; }

        public long WrittenFrames => Volatile.Read(ref _written);
        public int WriteCount => Volatile.Read(ref _writeCount);
        public int LatencyQueryCount => Volatile.Read(ref _latencyQueryCount);
        public bool IsDrained => _drained;

        public long LatencyUsec
        {
            get
            {
                Interlocked.Increment(ref _latencyQueryCount);
                long w = Volatile.Read(ref _written);
                return w == 0 ? 0 : Math.Min(w, BufferFrames) * 1_000_000L / SampleRate;
            }
        }

        public void Write(ReadOnlySpan<short> pcm)
        {
            if (RealTimePaced)
            {
                // Pace cumulative audio delivery accurately to 1.0x real time on both Linux
                // and Windows (where Thread.Sleep(19) rounds up to a 31.25 ms timer tick).
                _paceClock ??= Stopwatch.StartNew();
                long targetFrames = Volatile.Read(ref _written) + pcm.Length;
                double targetMs = targetFrames * 1000.0 / SampleRate;
                while (true)
                {
                    double remainingMs = targetMs - _paceClock.Elapsed.TotalMilliseconds;
                    if (remainingMs <= 0) break;
                    if (remainingMs > 18.0)
                        Thread.Sleep(1);
                    else
                        Thread.SpinWait(200);
                }
            }
            Interlocked.Add(ref _written, pcm.Length);
            Interlocked.Increment(ref _writeCount);
        }

        public void RequestFlush() { }
        public void Flush()
        {
            Interlocked.Exchange(ref _written, 0);
            _paceClock = null;
        }
        public void Drain() => _drained = true;
        public void Dispose() { }
    }

    [Fact]
    public async Task Paced_sink_queries_LatencyUsec_at_approx_10Hz_while_keeping_word_boundaries_within_10ms()
    {
        const int rate = 44100;
        const string text = "alpha bravo charlie delta echo foxtrot golf hotel india juliet.";
        var synth = new FakeSynthesizer(rate) { FramesPerChunk = rate * 2 }; // 2.0 s -> 100 x 20 ms blocks
        var sink = new PacedCountingSink(rate)
        {
            BufferFrames = rate / 10, // 100 ms buffer
            RealTimePaced = true,     // paced accurately at 1.0x real-time device block rate
        };

        var options = new SpeechSessionOptions(WriteBlockMs: 20, PrimeMs: 100);
        using var session = new SpeechSession(synth, sink, options);

        var observed = new List<(double AudioSec, double TrulyPlayedSec, bool AfterDrain)>();
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.WordBoundary)
            {
                double trulyPlayedSec = Math.Max(0, sink.WrittenFrames - sink.BufferFrames) / (double)rate;
                lock (observed)
                    observed.Add((e.AudioSeconds!.Value, trulyPlayedSec, sink.IsDrained));
            }
        };

        Assert.True(session.Speak(text, Voice));
        await session.Completion;

        // 100 writes (~2 s): priming uses ~5 queries, remaining ~95 writes query at ~10 Hz (~19 queries)
        // -> total queries must be far below WriteCount (50 Hz).
        Assert.True(sink.WriteCount >= 95, $"Expected >= 95 writes, got {sink.WriteCount}");
        Assert.True(
            sink.LatencyQueryCount <= sink.WriteCount / 2,
            $"Expected throttled ~10 Hz LatencyUsec queries (<= {sink.WriteCount / 2}), got {sink.LatencyQueryCount} for {sink.WriteCount} writes.");
        Assert.InRange(sink.LatencyQueryCount, 10, 45);

        // Verify all 10 words fired in monotonic order and post-prime live boundaries stayed accurate.
        Assert.Equal(10, observed.Count);
        for (int i = 1; i < observed.Count; i++)
            Assert.True(observed[i].AudioSec >= observed[i - 1].AudioSec);

        // For words released live during playback (after 100 ms prime, before Drain):
        // SpeechSession never runs ahead of true playback by > 10 ms and never lags > 1 write block + 10 ms.
        var liveWords = observed.Where(w => !w.AfterDrain && w.AudioSec > 0.15).ToList();
        Assert.NotEmpty(liveWords);
        foreach (var (audioSec, trulyPlayedSec, _) in liveWords)
        {
            double aheadSec = audioSec - trulyPlayedSec;
            double behindSec = trulyPlayedSec - audioSec;
            Assert.True(
                aheadSec <= 0.010,
                $"Throttled clock ran ahead of true playback by {aheadSec * 1000:F1} ms (> 10 ms).");
            Assert.True(
                behindSec <= (options.WriteBlockMs / 1000.0) + 0.010,
                $"Throttled clock fell behind true playback by {behindSec * 1000:F1} ms (> {options.WriteBlockMs + 10} ms).");
        }
    }

    [Fact]
    public async Task Fast_non_blocking_sink_refreshes_LatencyUsec_cleanly_and_preserves_boundaries_and_underruns()
    {
        const int rate = 44100;
        const string text = "First sentence here. Second sentence follows after a pause.";
        int chunkCalls = 0;
        var synth = new FakeSynthesizer(rate)
        {
            FramesPerChunk = rate,
            Produce = _ =>
            {
                // First chunk fast; second chunk stalls 160 ms (> 100 ms buffer) to trigger an underrun.
                if (Interlocked.Increment(ref chunkCalls) == 2)
                    Thread.Sleep(160);
                return new short[rate];
            },
        };
        var sink = new PacedCountingSink(rate)
        {
            BufferFrames = rate / 10, // 100 ms
            RealTimePaced = false,    // fast non-blocking sink
        };

        var options = new SpeechSessionOptions(WriteBlockMs: 20, PrimeMs: 100, LeadChunkChars: 24);
        using var session = new SpeechSession(synth, sink, options);

        var words = new List<string>();
        session.Emitted += e =>
        {
            if (e.Kind == SessionEventKind.WordBoundary)
                lock (words) words.Add(text.Substring(e.SourceOffset!.Value, e.SourceLength!.Value));
        };

        Assert.True(session.Speak(text, Voice));
        await session.Completion;

        // Fast sink writes 20 ms blocks in microseconds, tripping the 40 ms safeguard every ~3 blocks,
        // so LatencyUsec refreshes repeatedly instead of staying frozen at 0!
        Assert.True(sink.WriteCount >= 95);
        Assert.True(
            sink.LatencyQueryCount >= 20,
            $"Fast sink should refresh LatencyUsec cleanly via safeguard, got {sink.LatencyQueryCount} queries.");
        Assert.Equal(
            ["First", "sentence", "here", "Second", "sentence", "follows", "after", "a", "pause"],
            words);
        Assert.True(session.UnderrunCount >= 1, "Expected underrun detection to remain accurate on fast sink.");
    }
}
