using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using VibeSuperTonic.Core.Diagnostics;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// Everything the daemon says, to <c>&lt;LogsDir&gt;/daemon.log</c> as well as to
/// stderr.
///
/// <para><b>Why this exists.</b> The daemon used to write only to stderr, and
/// nothing a user does starts it from a terminal: <c>vst-ctl</c>'s auto-start
/// (R-5) inherits whatever the hotkey's environment was, and a double-click from
/// a file manager discards stderr outright. So every diagnostic the daemon
/// produces — "another daemon is listening", "no models under…", a pronunciation
/// rule that did not compile, the inference thread budget — was invisible in
/// exactly the runs a field report would be written about. Found in about four
/// seconds by a user double-clicking the binary.</para>
///
/// <para><b>Stderr as well, not instead.</b> A daemon started from a terminal
/// during development must keep behaving as it did, and a log that is only on
/// disk is one nobody reads while working.</para>
///
/// <para><b>Non-blocking file writes.</b> Disk appends and <see cref="LogRotation"/>
/// run on a single dedicated background writer thread fed by a bounded lock-free
/// queue, so TTS synthesis and IPC handlers never stall on disk I/O.</para>
/// </summary>
internal static class DaemonLog
{
    internal const int MaxQueueLines = 4096;

    private readonly record struct LogEntry(string Path, string Line);

    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly ConcurrentQueue<LogEntry> Queue = new();
    private static readonly ConcurrentQueue<ManualResetEventSlim> FlushWaiters = new();
    private static readonly AutoResetEvent WorkSignal = new(initialState: false);

    private static string? _path;
    private static int _queuedCount;
    private static long _droppedCount;
    private static Thread? _writerThread;
    private static StreamWriter? _writer;
    private static string? _writerPath;

    internal static bool SynchronousModeForTest { get; set; }
    internal static long DroppedLinesCount => Volatile.Read(ref _droppedCount);

    /// <summary>
    /// Point the log at this install's data directory. Until this is called —
    /// argument parsing, and the failure to resolve a data directory at all —
    /// lines go to stderr only, which is the best that can be done before the
    /// destination is known.
    /// </summary>
    /// <remarks>
    /// Failure is not fatal and not reported as an error. A portable folder can
    /// sit on a read-only mount; <see cref="HostConfig"/> already measures that
    /// and reports it through <c>config</c>, and a daemon that refused to start
    /// because it could not open a log would turn a diagnostic into the user's
    /// actual problem.
    /// </remarks>
    public static void Initialize(string dataDir)
    {
        Flush();
        try
        {
            string dir = LinuxDataPaths.LogsDir(dataDir);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "daemon.log");

            // Probe by appending nothing: CreateDirectory succeeding says the
            // directory exists, not that we may write in it, and discovering
            // otherwise on the first real line would lose that line.
            File.AppendAllText(path, "");
            lock (Gate)
            {
                Volatile.Write(ref _path, path);
                EnsureWriterStartedLocked();
            }
        }
        catch
        {
            // Read-only install, or a directory owned by somebody else. Try a
            // temp file so a field report is still possible — it is a
            // diagnostic, not state, so it does not have to travel with the
            // folder the way settings.json does.
            try
            {
                string fallback = Path.Combine(Path.GetTempPath(), $"vibesupertonicd-{geteuid()}.log");
                File.AppendAllText(fallback, "");
                lock (Gate)
                {
                    Volatile.Write(ref _path, fallback);
                    EnsureWriterStartedLocked();
                }
                Write($"data directory is not writable; logging to {fallback}");
            }
            catch { /* stderr only, then */ }
        }
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    /// <summary>The file being written, or null when only stderr is available.</summary>
    public static string? LogPath => Volatile.Read(ref _path);

    public static void Write(string message)
    {
        Console.Error.WriteLine($"[vibesupertonicd] {message}");

        string? path = Volatile.Read(ref _path);
        if (path is null) return;

        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
        if (SynchronousModeForTest)
        {
            WriteDirectSafe(path, line);
            return;
        }

        EnqueueEntry(new LogEntry(path, line));
    }

    /// <summary>
    /// Wait for all currently queued log lines to be written and flushed to disk.
    /// Called during daemon shutdown before exit so tail diagnostic lines are never lost.
    /// </summary>
    public static void Flush(TimeSpan? timeout = null)
    {
        if (Volatile.Read(ref _writerThread) is null)
            return;

        using var done = new ManualResetEventSlim(false);
        FlushWaiters.Enqueue(done);
        WorkSignal.Set();
        done.Wait(timeout ?? TimeSpan.FromSeconds(2));
    }

    private static void EnqueueEntry(LogEntry entry)
    {
        // Bound memory under disk stalls by shedding the oldest queued lines.
        while (Volatile.Read(ref _queuedCount) >= MaxQueueLines)
        {
            if (Queue.TryDequeue(out _))
            {
                Interlocked.Decrement(ref _queuedCount);
                Interlocked.Increment(ref _droppedCount);
            }
            else
            {
                break;
            }
        }

        Queue.Enqueue(entry);
        Interlocked.Increment(ref _queuedCount);
        WorkSignal.Set();
    }

    private static void EnsureWriterStartedLocked()
    {
        if (_writerThread is not null) return;
        var thread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "vst-daemon-log",
        };
        Volatile.Write(ref _writerThread, thread);
        thread.Start();
    }

    private static void WriterLoop()
    {
        while (true)
        {
            WorkSignal.WaitOne(250);
            DrainBatch();
        }
    }

    private static void DrainBatch()
    {
        bool wroteAny = false;
        try
        {
            while (Queue.TryDequeue(out var entry))
            {
                Interlocked.Decrement(ref _queuedCount);
                WriteToStream(entry);
                wroteAny = true;
            }

            if (wroteAny)
            {
                try { _writer?.Flush(); }
                catch { CloseWriter(); }
            }
        }
        catch
        {
            CloseWriter();
        }

        while (FlushWaiters.TryDequeue(out var waiter))
        {
            try
            {
                if (!wroteAny)
                {
                    try { _writer?.Flush(); }
                    catch { CloseWriter(); }
                }
            }
            finally
            {
                try { waiter.Set(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static void WriteToStream(LogEntry entry)
    {
        try
        {
            if (!string.Equals(_writerPath, entry.Path, StringComparison.Ordinal))
                OpenWriter(entry.Path);

            if (_writer is null)
                OpenWriter(entry.Path);

            if (_writer is not null && _writer.BaseStream.Position >= LogRotation.DefaultMaxBytes)
            {
                CloseWriter();
                LogRotation.RollIfNeeded(entry.Path);
                OpenWriter(entry.Path);
            }

            _writer?.Write(entry.Line);
        }
        catch
        {
            CloseWriter();
        }
    }

    private static void OpenWriter(string path)
    {
        CloseWriter();
        try
        {
            LogRotation.RollIfNeeded(path);
            var fs = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            _writer = new StreamWriter(fs, Utf8NoBom) { AutoFlush = false };
            _writerPath = path;
        }
        catch
        {
            CloseWriter();
        }
    }

    private static void CloseWriter()
    {
        if (_writer is not null)
        {
            try { _writer.Dispose(); } catch { }
            _writer = null;
        }
        _writerPath = null;
    }

    private static void WriteDirectSafe(string path, string line)
    {
        try
        {
            lock (Gate)
            {
                LogRotation.RollIfNeeded(path);
                File.AppendAllText(path, line, Utf8NoBom);
            }
        }
        catch
        {
            // Logging failures must never surface to callers.
        }
    }
}
