using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using Xunit;

namespace VibeSuperTonic.Core.Tests;

/// <summary>
/// The daemon must survive an audio device it cannot open.
///
/// <para>Found by running the daemon with an unreachable PulseAudio server: it
/// threw out of <c>Main</c>, core-dumped, and exited 134 — before the control
/// socket existed, so every verb that could have explained it was gone too. With
/// <c>vst-ctl</c>'s autostart (R-5) on top, that is a hotkey that silently does
/// nothing, which is the exact failure the plan's Phase 7 note says the daemon
/// must stop growing new causes for.</para>
/// </summary>
public class LazyAudioSinkTests
{
    private static readonly SupertonicOptions Voice = new("M1", "en");

    [Fact]
    public void Reports_its_sample_rate_without_opening_the_device()
    {
        // SpeechSession builds its playback clock from SampleRate before the
        // first write, so a rate that required an open device would put the
        // device back on the startup path this class exists to take it off.
        bool opened = false;
        var sink = new LazyAudioSink(44100, _ => { opened = true; return new FakeSink(); });
        using var _s = sink;

        Assert.Equal(44100, sink.SampleRate);
        Assert.False(opened);
        Assert.False(sink.IsOpen);
    }

    [Fact]
    public void A_device_that_will_not_open_is_reported_not_thrown()
    {
        var sink = new LazyAudioSink(44100,
            _ => throw new InvalidOperationException(
                "could not open a PulseAudio playback stream: Connection refused"));
        using var _s = sink;

        Assert.False(sink.TryOpen(out string? error));
        Assert.Contains("Connection refused", error);
        Assert.False(sink.IsOpen);
    }

    [Fact]
    public void Opening_is_retried_on_every_ask_because_the_server_may_come_back()
    {
        // Per request, not once: an audio server that was down when the daemon
        // started may be up by the time anyone presses the key, and a daemon that
        // had latched the failure would stay mute until restarted.
        int attempts = 0;
        var sink = new LazyAudioSink(44100, _ =>
        {
            attempts++;
            if (attempts < 3) throw new InvalidOperationException("Connection refused");
            return new FakeSink();
        });
        using var _s = sink;

        Assert.False(sink.TryOpen(out _));
        Assert.False(sink.TryOpen(out _));
        Assert.True(sink.TryOpen(out string? error));
        Assert.Null(error);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public void The_device_is_opened_once_and_then_reused()
    {
        int opens = 0;
        var sink = new LazyAudioSink(44100, _ => { opens++; return new FakeSink(); });
        using var _s = sink;

        Assert.True(sink.TryOpen(out _));
        Assert.True(sink.TryOpen(out _));
        Assert.True(sink.IsOpen);
        Assert.Equal(1, opens);
    }

    [Fact]
    public void A_device_that_opens_at_the_wrong_rate_is_refused()
    {
        // The clock was already told 44100. A sink running at another rate would
        // desynchronise every boundary by the ratio -- and a wrong word-boundary
        // offset sounds exactly like a right one, so nothing downstream catches it.
        var inner = new FakeSink(22050);
        var sink = new LazyAudioSink(44100, _ => inner);
        using var _s = sink;

        Assert.False(sink.TryOpen(out string? error));
        Assert.Contains("22050", error);
        Assert.True(inner.Disposed);          // not leaked on the way out
    }

    [Fact]
    public void Stop_before_anything_opened_the_device_is_harmless()
    {
        // Stop() calls RequestFlush unconditionally, and the daemon reaches it
        // whenever a press is followed by a stop -- including with no device.
        var sink = new LazyAudioSink(44100, _ => new FakeSink());
        using var _s = sink;

        sink.RequestFlush();
        sink.Flush();
        sink.Drain();

        Assert.Equal(0, sink.WrittenFrames);
        Assert.Equal(0, sink.LatencyUsec);
        Assert.False(sink.IsOpen);
    }

    [Fact]
    public void Disposing_before_opening_never_touches_the_device()
    {
        bool opened = false;
        var sink = new LazyAudioSink(44100, _ => { opened = true; return new FakeSink(); });

        sink.Dispose();
        sink.Dispose();                       // idempotent

        Assert.False(opened);
    }

    [Fact]
    public void Disposing_after_opening_closes_the_real_device()
    {
        var inner = new FakeSink();
        var sink = new LazyAudioSink(44100, _ => inner);

        Assert.True(sink.TryOpen(out _));
        sink.Dispose();

        Assert.True(inner.Disposed);
    }

    [Fact]
    public async Task A_session_speaks_normally_through_a_sink_opened_late()
    {
        // The whole point: deferring changes WHEN the device is created and
        // nothing about what happens afterwards.
        var inner = new FakeSink();
        var sink = new LazyAudioSink(44100, _ => inner);
        using var session = new SpeechSession(new FakeSynthesizer(), sink, new SpeechSessionOptions(PrimeMs: 10));

        var events = new List<SessionEvent>();
        session.Emitted += e => { lock (events) events.Add(e); };

        Assert.True(sink.TryOpen(out _));
        session.Speak("One two three.", Voice);
        await session.Completion;

        Assert.Equal(SpeechState.Idle, session.State);
        lock (events)
        {
            Assert.Contains(events, e => e.Kind == SessionEventKind.Finished);
            Assert.DoesNotContain(events, e => e.Kind == SessionEventKind.Error);
            Assert.Contains(events, e => e.Kind == SessionEventKind.WordBoundary);
        }
        Assert.Equal(1, inner.DrainCount);
    }

    // ------------------------------------------------------------------ retune

    [Fact]
    public void Retuning_changes_the_rate_and_reopens_the_device_at_it()
    {
        // A Piper voice renders at 22050 and nothing in this product resamples,
        // so the device follows the model rather than the model following the
        // device.
        var opened = new List<int>();
        using var sink = new LazyAudioSink(44100, rate => { opened.Add(rate); return new FakeSink(rate); });

        Assert.True(sink.TryOpen(out _));
        Assert.True(sink.Retune(22050));
        Assert.Equal(22050, sink.SampleRate);

        Assert.True(sink.TryOpen(out _));
        Assert.Equal([44100, 22050], opened);
    }

    [Fact]
    public void Retuning_to_the_same_rate_does_nothing_at_all()
    {
        // The common case by far — every utterance asks, and almost none of them
        // change anything. Dropping a live device to reopen it identically would
        // put a stream teardown on the press path for nothing.
        int opens = 0;
        using var sink = new LazyAudioSink(44100, rate => { opens++; return new FakeSink(rate); });

        Assert.True(sink.TryOpen(out _));
        Assert.False(sink.Retune(44100));
        Assert.True(sink.TryOpen(out _));

        Assert.Equal(1, opens);
    }

    [Fact]
    public void A_retune_is_not_a_reconnect()
    {
        // Reconnects mean "this daemon has already survived something" in a field
        // report. Counting an ordinary voice change there would make the number
        // mean nothing.
        using var sink = new LazyAudioSink(44100, rate => new FakeSink(rate));

        Assert.True(sink.TryOpen(out _));
        sink.Retune(22050);

        Assert.Equal(0, sink.Reconnects);
        Assert.Null(sink.LastLoss);
    }

    [Fact]
    public void Retuning_before_the_device_was_ever_opened_is_fine()
    {
        // The ordinary startup order: the daemon points the router at the default
        // voice before anything has played.
        using var sink = new LazyAudioSink(44100, rate => new FakeSink(rate));

        Assert.True(sink.Retune(16000));
        Assert.Equal(16000, sink.SampleRate);
        Assert.False(sink.IsOpen);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-22050)]
    public void A_rate_that_is_not_a_rate_is_refused(int rate)
    {
        // It arrives from a voice's config file, so 0 is a plausible value for a
        // truncated download — and it would reach the playback clock, the write
        // block and the inter-chunk silence, all of which divide by it.
        using var sink = new LazyAudioSink(44100, r => new FakeSink(r));
        Assert.Throws<ArgumentOutOfRangeException>(() => sink.Retune(rate));
    }

    [Fact]
    public void A_disposed_sink_cannot_be_retuned()
    {
        var sink = new LazyAudioSink(44100, rate => new FakeSink(rate));
        sink.Dispose();
        Assert.Throws<ObjectDisposedException>(() => sink.Retune(22050));
    }

    [Fact]
    public void A_device_that_opens_at_the_wrong_rate_is_still_refused_after_a_retune()
    {
        // The guard that catches a device quietly resampling for us. It has to
        // follow the retune rather than the constructor, or the first Piper
        // utterance would be checked against 44100 forever.
        using var sink = new LazyAudioSink(44100, _ => new FakeSink(44100));

        sink.Retune(22050);

        Assert.False(sink.TryOpen(out string? error));
        Assert.Contains("44100", error);
        Assert.Contains("22050", error);
    }

    // --------------------------------------------------------- #112 concurrency

    private sealed class ProbingFakeSink : IAudioSink
    {
        private int _activeWrites;
        public ManualResetEventSlim WriteEntered { get; } = new(false);
        public ManualResetEventSlim ReleaseWrite { get; } = new(false);
        public bool Alive { get; set; } = true;
        public int IsAliveChecksWhileWriting { get; private set; }
        public bool Disposed { get; private set; }

        public int SampleRate => 44100;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;

        public bool IsAlive
        {
            get
            {
                if (Volatile.Read(ref _activeWrites) > 0)
                    IsAliveChecksWhileWriting++;
                return Alive;
            }
        }

        public void Write(ReadOnlySpan<short> pcm)
        {
            Interlocked.Increment(ref _activeWrites);
            try
            {
                WriteEntered.Set();
                ReleaseWrite.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                Interlocked.Decrement(ref _activeWrites);
            }
        }

        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task TryOpen_and_IsAlive_skip_probing_while_Write_is_in_flight()
    {
        var inner = new ProbingFakeSink { Alive = false };
        using var lazy = new LazyAudioSink(44100, _ => inner);
        inner.Alive = true;
        Assert.True(lazy.TryOpen(out _));
        inner.Alive = false;

        var writeTask = Task.Run(() => lazy.Write(new short[10]));
        Assert.True(inner.WriteEntered.Wait(TimeSpan.FromSeconds(5)));

        try
        {
            Assert.True(lazy.IsAlive);
            Assert.True(lazy.TryOpen(out _));
            Assert.Equal(0, inner.IsAliveChecksWhileWriting);
            Assert.False(inner.Disposed);
        }
        finally
        {
            inner.ReleaseWrite.Set();
            await writeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Dispose_and_Retune_wait_for_in_flight_Write_before_disposing_inner()
    {
        // Case 1: Retune waits for in-flight Write before disposing inner.
        {
            var inner = new ProbingFakeSink();
            using var lazy = new LazyAudioSink(44100, _ => inner);
            Assert.True(lazy.TryOpen(out _));

            var writeTask = Task.Run(() => lazy.Write(new short[10]));
            Assert.True(inner.WriteEntered.Wait(TimeSpan.FromSeconds(5)));

            var retuneTask = Task.Run(() => lazy.Retune(22050));
            await Task.Delay(80);
            Assert.False(retuneTask.IsCompleted);
            Assert.False(inner.Disposed);

            inner.ReleaseWrite.Set();
            await writeTask.WaitAsync(TimeSpan.FromSeconds(5));
            bool retuned = await retuneTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(retuned);
            Assert.True(inner.Disposed);
            Assert.Equal(22050, lazy.SampleRate);
        }

        // Case 2: Dispose waits for in-flight Write before disposing inner.
        {
            var inner = new ProbingFakeSink();
            var lazy = new LazyAudioSink(44100, _ => inner);
            Assert.True(lazy.TryOpen(out _));

            var writeTask = Task.Run(() => lazy.Write(new short[10]));
            Assert.True(inner.WriteEntered.Wait(TimeSpan.FromSeconds(5)));

            var disposeTask = Task.Run(() => lazy.Dispose());
            await Task.Delay(80);
            Assert.False(disposeTask.IsCompleted);
            Assert.False(inner.Disposed);

            inner.ReleaseWrite.Set();
            await writeTask.WaitAsync(TimeSpan.FromSeconds(5));
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(inner.Disposed);
        }
    }

    private sealed class ConcurrentLossFakeSink : IAudioSink
    {
        private int _disposeCount;
        private int _disposedFlag;
        public ManualResetEventSlim FirstWriteEntered { get; } = new(false);
        public ManualResetEventSlim ReleaseFirstWrite { get; } = new(false);
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public bool SawDisposedInsideWrite { get; private set; }

        public int SampleRate => 44100;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public bool IsAlive => Volatile.Read(ref _disposedFlag) == 0;

        public void Write(ReadOnlySpan<short> pcm)
        {
            if (pcm.Length > 0 && pcm[0] == 1)
            {
                FirstWriteEntered.Set();
                ReleaseFirstWrite.Wait(TimeSpan.FromSeconds(5));
                if (Volatile.Read(ref _disposedFlag) != 0)
                    SawDisposedInsideWrite = true;
                return;
            }
            if (pcm.Length > 0 && pcm[0] == 2)
                throw new AudioDeviceLostException("gone");
        }

        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose()
        {
            Volatile.Write(ref _disposedFlag, 1);
            Interlocked.Increment(ref _disposeCount);
        }
    }

    [Fact]
    public async Task Concurrent_Write_hitting_device_loss_defers_dispose_until_peer_Write_exits()
    {
        var inner = new ConcurrentLossFakeSink();
        int opens = 0;
        using var lazy = new LazyAudioSink(44100, _ => opens++ == 0 ? inner : new FakeSink());
        Assert.True(lazy.TryOpen(out _));

        var t1 = Task.Run(() => lazy.Write(new short[] { 1 }));
        Assert.True(inner.FirstWriteEntered.Wait(TimeSpan.FromSeconds(5)));

        try
        {
            var t2 = Task.Run(() => lazy.Write(new short[] { 2 }));
            await Assert.ThrowsAsync<AudioDeviceLostException>(() => t2.WaitAsync(TimeSpan.FromSeconds(5)));

            // While t1 is still inside Write, inner must NOT be disposed and new work must be blocked.
            Assert.Equal(0, inner.DisposeCount);
            Assert.False(lazy.IsAlive);
            Assert.False(lazy.TryOpen(out string? err));
            Assert.Equal("gone", err);
            Assert.Throws<AudioDeviceLostException>(() => lazy.Write(new short[] { 3 }));
            Assert.Throws<AudioDeviceLostException>(() => lazy.Drain());
        }
        finally
        {
            inner.ReleaseFirstWrite.Set();
        }

        await t1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(inner.SawDisposedInsideWrite);
        Assert.Equal(1, inner.DisposeCount);
        Assert.False(lazy.IsOpen);
        Assert.Equal(1, lazy.Reconnects);
        Assert.Equal("gone", lazy.LastLoss);

        // Next open succeeds with a fresh sink.
        Assert.True(lazy.TryOpen(out _));
        Assert.Equal(2, opens);
    }
}
