using System.Runtime.Versioning;
using VibeSuperTonic.Core.Audio;

namespace VibeSuperTonic.Linux.Audio;

/// <summary>
/// Reusable, lazily opened audio cue player that keeps one
/// <see cref="PulseAudioSink"/> warm across rapid hotkeys and automatically
/// disposes it after an idle timeout (5 seconds by default) so PulseAudio /
/// PipeWire streams are never held open indefinitely when idle.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class CueSinkPlayer : IDisposable
{
    public const int DefaultSampleRate = 22050;
    public const string DefaultStreamName = "VibeSuperTonic Cue";
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<IAudioSink> _sinkFactory;
    private readonly TimeSpan _idleTimeout;
    private readonly SemaphoreSlim _playGate = new(1, 1);
    private readonly object _sinkGate = new();
    private readonly Timer _idleTimer;

    private IAudioSink? _sink;
    private int _disposed;

    public CueSinkPlayer(
        Func<IAudioSink>? sinkFactory = null,
        TimeSpan? idleTimeout = null)
    {
        _sinkFactory = sinkFactory ?? (() => new PulseAudioSink(DefaultSampleRate, DefaultStreamName));
        _idleTimeout = idleTimeout is { } t && t > TimeSpan.Zero ? t : DefaultIdleTimeout;
        _idleTimer = new Timer(OnIdleTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>True while a warm cue sink instance is currently open.</summary>
    public bool IsSinkOpen
    {
        get { lock (_sinkGate) return _sink is not null; }
    }

    /// <summary>
    /// Play an earcon PCM buffer if no other cue is currently playing and the
    /// player has not been disposed. Never throws.
    /// </summary>
    public bool Play(ReadOnlySpan<short> pcm)
    {
        if (Volatile.Read(ref _disposed) != 0 || pcm.IsEmpty)
            return false;

        bool entered = false;
        try
        {
            entered = _playGate.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        if (!entered) return false;

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            DisarmIdleTimerSafe();

            IAudioSink? sink = EnsureSink();
            if (sink is null || Volatile.Read(ref _disposed) != 0)
                return false;

            sink.Write(pcm);
            sink.Drain();
            return true;
        }
        catch
        {
            // Audio cues are purely optional; drop any broken/flushed sink so the
            // next cue opens fresh and never surfaces errors or shutdown races.
            DropSink();
            return false;
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0 && IsSinkOpen)
                ArmIdleTimerSafe();

            try { _playGate.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private IAudioSink? EnsureSink()
    {
        IAudioSink? existing;
        lock (_sinkGate)
        {
            if (_disposed != 0) return null;
            existing = _sink;
        }

        if (existing is not null)
        {
            bool alive;
            try { alive = existing.IsAlive; }
            catch { alive = false; }

            if (alive)
                return existing;

            DropSink();
        }

        IAudioSink created = _sinkFactory();
        bool keep = false;
        lock (_sinkGate)
        {
            if (_disposed == 0 && _sink is null)
            {
                _sink = created;
                keep = true;
            }
        }
        if (!keep)
        {
            try { created.Dispose(); } catch { }
            return null;
        }
        return created;
    }

    private void DropSink()
    {
        IAudioSink? old;
        lock (_sinkGate)
        {
            old = _sink;
            _sink = null;
        }
        if (old is not null)
        {
            try { old.Dispose(); } catch { }
        }
    }

    private void OnIdleTimer(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool entered = false;
        try
        {
            entered = _playGate.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (!entered)
            return;

        try
        {
            DropSink();
        }
        finally
        {
            try { _playGate.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void ArmIdleTimerSafe()
    {
        try { _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    private void DisarmIdleTimerSafe()
    {
        try { _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _idleTimer.Dispose(); } catch { }

        IAudioSink? current;
        lock (_sinkGate)
        {
            current = _sink;
        }
        try { current?.RequestFlush(); } catch { }

        bool entered = false;
        try
        {
            entered = _playGate.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch (ObjectDisposedException) { }

        if (entered)
        {
            try
            {
                DropSink();
            }
            finally
            {
                try { _playGate.Release(); } catch (ObjectDisposedException) { }
                try { _playGate.Dispose(); } catch { }
            }
        }
    }
}
