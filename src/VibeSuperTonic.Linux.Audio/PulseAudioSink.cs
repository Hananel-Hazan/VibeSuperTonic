using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using VibeSuperTonic.Core.Audio;

namespace VibeSuperTonic.Linux.Audio;

/// <summary>
/// PCM to the speakers, via PulseAudio (or pipewire-pulse, which presents the
/// same API and is what a current Mint desktop actually runs).
///
/// Opened as mono 16-bit at the model's native rate, so nothing in the chain
/// resamples: the vocoder's output goes to the device in the format it was
/// produced in.
///
/// <para><b>Threading.</b> <c>pa_simple</c> is not thread-safe, so every member
/// here except <see cref="RequestFlush"/> must be called from a single writer
/// thread. That constraint is the reason <see cref="RequestFlush"/> exists at
/// all: stop arrives on another thread, and calling <c>pa_simple_flush</c>
/// directly from it while the writer sits inside <c>pa_simple_write</c> is a
/// data race in native code — which presents as the daemon vanishing, not as an
/// exception. Instead the flag is set, and the writer performs the flush itself
/// between blocks.</para>
///
/// <para>That makes stop latency bounded by one block plus whatever
/// <c>pa_simple_write</c> is blocked on, which is why <see cref="Write"/> feeds
/// the device in small pieces rather than handing over a whole chunk: a
/// sentence of audio is seconds long, and a stop that waited for it would be no
/// stop at all.</para>
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class PulseAudioSink : IAudioSink
{
    public const int DefaultPreBufMs = 30;

    /// <summary>
    /// Target buffer fill. The stop-latency knob: audio already inside libpulse
    /// when a flush arrives is dropped, but audio the kernel has taken is gone
    /// regardless, so this bounds how much speech can outlive a stop. Small
    /// enough to keep stop tight, large enough that a scheduling hiccup on a
    /// loaded desktop does not underrun.
    /// </summary>
    public const int DefaultTargetBufferMs = 150;

    /// <summary>
    /// How much audio goes to the device per <c>pa_simple_write</c> call. Sets
    /// the granularity of <see cref="WrittenFrames"/>, and therefore how
    /// finely the playback clock can move; also bounds how long a stop waits.
    /// </summary>
    public const int WriteBlockMs = 20;

    private static readonly Lazy<bool> PulseAvailable = new(() =>
    {
        if (!NativeLibrary.TryLoad(PulseNative.LibSimple, out IntPtr handle)) return false;
        NativeLibrary.Free(handle);
        return true;
    });

    private readonly int _blockFrames;
    private IntPtr _handle;
    private long _written;
    private volatile bool _flushRequested;
    private volatile bool _lost;

    public unsafe PulseAudioSink(
        int sampleRate = 44100,
        string streamName = "VibeSuperTonic",
        int targetBufferMs = DefaultTargetBufferMs)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (targetBufferMs <= 0) throw new ArgumentOutOfRangeException(nameof(targetBufferMs));

        if (!PulseAvailable.Value)
        {
            throw new PlatformNotSupportedException(
                $"{PulseNative.LibSimple} could not be loaded. It ships in the 'libpulse0' " +
                "package, which is present by default on Mint and on any system running " +
                "pipewire-pulse. Install it with: sudo apt install libpulse0");
        }

        SampleRate = sampleRate;
        _blockFrames = (int)Math.Clamp((long)sampleRate * WriteBlockMs / 1000L, 1L, int.MaxValue / 4);

        var spec = new PulseNative.SampleSpec
        {
            Format = PulseNative.PA_SAMPLE_S16LE,
            Rate = (uint)sampleRate,
            Channels = 1,
        };

        var attr = BuildBufferAttr(sampleRate, targetBufferMs);

        int error = 0;
        _handle = PulseNative.pa_simple_new(
            server: null,
            name: "VibeSuperTonic",
            dir: PulseNative.PA_STREAM_PLAYBACK,
            dev: null,
            streamName: streamName,
            ss: &spec,
            channelMap: IntPtr.Zero,
            attr: &attr,
            error: &error);

        if (_handle == IntPtr.Zero)
            throw new InvalidOperationException(
                $"could not open a PulseAudio playback stream: {PulseNative.Describe(error)}");
    }

    internal static PulseNative.BufferAttr BuildBufferAttr(int sampleRate, int targetBufferMs)
    {
        long tLengthBytes = Math.Clamp((long)sampleRate * targetBufferMs / 1000L * sizeof(short), sizeof(short), uint.MaxValue - 1);
        long preBufBytes = Math.Clamp((long)sampleRate * Math.Min(DefaultPreBufMs, targetBufferMs) / 1000L * sizeof(short), sizeof(short), tLengthBytes);
        return new PulseNative.BufferAttr
        {
            MaxLength = PulseNative.Default,
            TLength = (uint)tLengthBytes,
            PreBuf = (uint)preBufBytes,
            MinReq = PulseNative.Default,
            FragSize = PulseNative.Default,
        };
    }

    public static (uint PreBuf, uint TLength, uint DefaultSentinel) InspectBufferAttr(int sampleRate, int targetBufferMs)
    {
        var attr = BuildBufferAttr(sampleRate, targetBufferMs);
        return (attr.PreBuf, attr.TLength, PulseNative.Default);
    }

    public int SampleRate { get; }

    public long WrittenFrames => Volatile.Read(ref _written);

    public unsafe bool IsAlive
    {
        get
        {
            IntPtr h = Volatile.Read(ref _handle);
            if (_lost || h == IntPtr.Zero) return false;

            int error = 0;
            ulong usec = PulseNative.pa_simple_get_latency(h, &error);
            if (error == 0 && usec != ulong.MaxValue) return true;

            _lost = true;
            LostReason ??= PulseNative.Describe(error);
            return false;
        }
    }

    /// <summary>
    /// Why the device is considered gone, or null while it is fine. Set when a
    /// native call first fails, so the reason survives to be logged rather than
    /// being re-derived from a second, less informative failure.
    /// </summary>
    public string? LostReason { get; private set; }

    /// <inheritdoc/>
    public unsafe long LatencyUsec
    {
        get
        {
            IntPtr h = Volatile.Read(ref _handle);
            if (_lost || h == IntPtr.Zero) return 0;

            int error = 0;
            ulong usec = PulseNative.pa_simple_get_latency(h, &error);

            if (error != 0 || usec == ulong.MaxValue) return 0;

            return usec > long.MaxValue ? 0 : (long)usec;
        }
    }

    public void RequestFlush() => _flushRequested = true;

    public unsafe void Write(ReadOnlySpan<short> pcm)
    {
        IntPtr h = Volatile.Read(ref _handle);
        ObjectDisposedException.ThrowIf(h == IntPtr.Zero, this);

        int offset = 0;
        while (offset < pcm.Length)
        {
            if (_flushRequested)
            {
                Flush();
                throw new OperationCanceledException("playback flushed");
            }

            h = Volatile.Read(ref _handle);
            ObjectDisposedException.ThrowIf(h == IntPtr.Zero, this);

            int count = Math.Min(_blockFrames, pcm.Length - offset);
            int error = 0;
            int rc;

            fixed (short* p = pcm.Slice(offset, count))
            {
                rc = PulseNative.pa_simple_write(h, p, (nuint)(count * sizeof(short)), &error);
            }

            if (rc < 0) throw Lost("pa_simple_write", error);

            offset += count;
            Volatile.Write(ref _written, _written + count);
        }
    }

    /// <inheritdoc/>
    public unsafe void Flush()
    {
        _flushRequested = false;
        IntPtr h = Volatile.Read(ref _handle);
        if (h == IntPtr.Zero) return;

        int error = 0;
        if (PulseNative.pa_simple_flush(h, &error) < 0)
        {
            string reason = PulseNative.Describe(error);
            FlushFailed = reason;
            _lost = true;
            LostReason ??= reason;
        }
        else
        {
            FlushFailed = null;
        }

        Volatile.Write(ref _written, 0);
    }

    public string? FlushFailed { get; private set; }

    /// <inheritdoc/>
    public unsafe void Drain()
    {
        IntPtr h = Volatile.Read(ref _handle);
        if (h == IntPtr.Zero) return;

        if (_flushRequested)
        {
            Flush();
            throw new OperationCanceledException("playback flushed");
        }

        int error = 0;
        if (PulseNative.pa_simple_drain(h, &error) < 0) throw Lost("pa_simple_drain", error);
    }

    /// <summary>
    /// Record the device as gone and produce the exception that says so.
    ///
    /// <para><b>Every <c>pa_simple</c> write/drain failure is treated as loss</b>,
    /// which is broader than it strictly has to be and is the right trade.
    /// <c>pa_simple</c> is a blocking convenience wrapper with no reconnect and
    /// no way to resynchronise a stream it has given up on, so there is no
    /// failure it reports here that leaves the handle usable. The cost of being
    /// wrong is one reconnect that was not needed; the cost of the other
    /// direction is the bug this replaces — a stream that is dead forever and
    /// says nothing.</para>
    /// </summary>
    private AudioDeviceLostException Lost(string call, int error)
    {
        string reason = PulseNative.Describe(error);
        _lost = true;
        LostReason = reason;
        return new AudioDeviceLostException($"{call} failed: {reason}");
    }

    public void Dispose()
    {
        IntPtr h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero) PulseNative.pa_simple_free(h);
    }
}
