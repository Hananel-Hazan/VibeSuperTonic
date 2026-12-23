using System.Runtime.InteropServices;
using VibeSuperTonic.Core.SpeechD;

namespace VibeSuperTonic.SpeechD;

/// <summary>
/// Lines from speech-dispatcher, readable either blocking or not.
///
/// <para><b>The non-blocking mode is the whole point.</b> Between audio blocks
/// the module has to answer the question "has a STOP arrived?" without waiting
/// for one, because the common case is that none has and the next block is due.
/// Upstream does this with <c>module_process(fd, 0)</c>; there is no equivalent
/// on <see cref="Stream"/>, whose Read blocks until at least one byte exists —
/// so readiness is asked of the file descriptor with <c>poll(2)</c> and a zero
/// timeout, which is what that call does underneath.</para>
///
/// <para><b>A partial line survives between calls.</b> A non-blocking read can
/// stop in the middle of one, and discarding what had arrived would lose a
/// command outright. Bytes accumulate here until a newline completes them.</para>
/// </summary>
internal sealed class LineReader
{
    /// <summary>speech-dispatcher talks to a module on its standard input.</summary>
    internal const int StdinFd = 0;

    internal const short PollIn = 0x001;
    internal const short PollErr = 0x008;
    internal const short PollHup = 0x010;
    internal const short PollNval = 0x020;
    private const int Eintr = 4;
    /// <summary>Hard cap on a single unterminated protocol line so a hostile/corrupt client cannot OOM the module.</summary>
    private const int MaxLineBytes = 16 * 1024 * 1024;

    /// <summary>
    /// The descriptor readiness is asked about, which must be the one
    /// <see cref="_stream"/> actually reads. A negative value means "do not ask"
    /// — for a stream that cannot block, such as the in-memory ones the tests
    /// drive this with. Passing an fd rather than assuming 0 is not only for the
    /// tests: a reader polling a descriptor it is not reading from would report
    /// readiness about the wrong file, and the symptom would be a module that
    /// misses stops or spins.
    /// </summary>
    private readonly int _fd;

    private readonly Stream _stream;
    private readonly Queue<string> _pushedBack = new();
    private byte[] _buf = new byte[4096];
    private int _start;
    private int _end;
    private int _scanFrom;
    private readonly byte[] _chunk = new byte[4096];
    private bool _eof;
    private bool _fdInvalid;

    internal bool HasFd => _fd >= 0 && !_fdInvalid;
    internal int Fd => _fd;
    internal bool IsEof => _eof;
    internal void NoteInvalidFd() => _fdInvalid = true;

    internal LineReader(Stream stream, int fd = StdinFd)
    {
        _stream = stream;
        _fd = fd;
    }

    /// <summary>
    /// Is the stream positioned inside a command's block (a SET's parameters or
    /// a SPEAK's text) rather than between commands? Tracked over every line
    /// taken from the stream, whoever took it.
    ///
    /// <para><b>This is what makes reading ahead safe.</b> The audio loop looks
    /// past a deferred command for a STOP, and in doing so reads other commands'
    /// blocks. A line saying STOP inside a deferred message is text, and a reader
    /// that could not tell would cancel an utterance because the next one
    /// contained the word.</para>
    /// </summary>
    private bool _inBlock;

    /// <summary>
    /// Put a line back so the main loop sees it next. Used when a command turns
    /// up during audio that is not a stop: the utterance keeps going and the
    /// command is handled after it, rather than being thrown away. Lines put back
    /// come out in the order they went in, and before anything still unread.
    /// </summary>
    internal void PushBack(string line) => _pushedBack.Enqueue(line);

    /// <summary>
    /// The next line, or null: at end of input when <paramref name="block"/> is
    /// true, or when nothing is ready when it is false. Lines put back come first.
    /// </summary>
    internal string? ReadLine(bool block)
    {
        if (_pushedBack.Count > 0) return _pushedBack.Dequeue();
        return ReadFromStream(block);
    }

    /// <summary>
    /// The next line that has NOT been read before, without waiting and skipping
    /// whatever was put back, plus whether it belongs to some command's block
    /// (<paramref name="data"/>) rather than being a command.
    ///
    /// <para><b>Why the put-back lines are skipped.</b> This is the audio loop's
    /// question, "has a STOP arrived?", and the answer is never in the put-back
    /// queue: everything there was already looked at and was not one. Until
    /// 2026-10-04 that loop read through <see cref="ReadLine"/>, which hands the
    /// queue out first. So once a SET had been put back, every later look found
    /// that same SET, put it back again and stopped looking. A STOP behind it was
    /// not seen until the utterance had ended, and its 703 arrived after the 702
    /// END.</para>
    /// </summary>
    internal string? ReadUnseen(out bool data)
    {
        data = _inBlock;
        return ReadFromStream(block: false);
    }

    /// <summary>
    /// SSIP's framing: these commands are followed by lines up to a lone dot.
    /// Every other command is a single line.
    /// </summary>
    internal static bool OpensBlock(string line) =>
        line is "SET" or "AUDIO" or "LOGLEVEL" || ModuleRouting.Parse(line) is not null;

    private void Track(string line)
    {
        if (_inBlock) { if (line == ".") _inBlock = false; }
        else if (OpensBlock(line)) _inBlock = true;
    }

    private string? ReadFromStream(bool block)
    {
        string? line = ReadRaw(block);
        if (line is not null) Track(line);
        return line;
    }

    private string? ReadRaw(bool block)
    {
        while (true)
        {
            if (TakeLine() is { } line) return line;
            if (_eof) return null;

            if (!block && !Readable()) return null;

            int n;
            try { n = _stream.Read(_chunk, 0, _chunk.Length); }
            catch (IOException) { _eof = true; return null; }

            if (n <= 0)
            {
                _eof = true;

                // A last line with no trailing newline is still a line. speechd
                // always sends one, but a stream that ends mid-command should
                // deliver what it had rather than silently drop it.
                return TakeRemainder();
            }

            Append(_chunk.AsSpan(0, n));
        }
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;

        int unread = _end - _start;
        if (_buf.Length - _end < data.Length)
        {
            if (_start > 0 && _buf.Length - unread >= data.Length)
            {
                Buffer.BlockCopy(_buf, _start, _buf, 0, unread);
                _scanFrom = Math.Max(0, _scanFrom - _start);
                _start = 0;
                _end = unread;
            }
            else
            {
                long needed = (long)unread + data.Length;
                if (needed > MaxLineBytes)
                {
                    _eof = true;
                    return;
                }
                int newCap = (int)Math.Min(MaxLineBytes, Math.Max((long)_buf.Length * 2, needed));
                var grown = new byte[newCap];
                if (unread > 0)
                    Buffer.BlockCopy(_buf, _start, grown, 0, unread);
                _buf = grown;
                _scanFrom = Math.Max(0, _scanFrom - _start);
                _start = 0;
                _end = unread;
            }
        }

        data.CopyTo(_buf.AsSpan(_end));
        _end += data.Length;
    }

    private string? TakeLine()
    {
        int searchFrom = Math.Max(_start, _scanFrom);
        if (searchFrom >= _end) return null;

        int rel = _buf.AsSpan(searchFrom, _end - searchFrom).IndexOf((byte)'\n');
        if (rel < 0)
        {
            _scanFrom = _end;
            return null;
        }

        int nl = searchFrom + rel;
        string line = Decode(_start, nl - _start);
        _start = nl + 1;
        _scanFrom = _start;
        if (_start == _end)
        {
            _start = 0;
            _end = 0;
            _scanFrom = 0;
        }
        return line;
    }

    private string? TakeRemainder()
    {
        if (_start >= _end) return null;

        string line = Decode(_start, _end - _start);
        _start = 0;
        _end = 0;
        _scanFrom = 0;
        return line;
    }

    private string Decode(int start, int count)
    {
        // \r is trimmed rather than kept: the protocol is \n-delimited, but a
        // command compared with == against "STOP" would silently never match if
        // one ever arrived with a carriage return.
        while (count > 0 && _buf[start + count - 1] == (byte)'\r') count--;
        return count == 0 ? "" : System.Text.Encoding.UTF8.GetString(_buf, start, count);
    }

    /// <summary>Is there anything to read right now?</summary>
    private bool Readable()
    {
        if (_fdInvalid) return false;
        if (_fd < 0) return true;                 // a stream that cannot block

        var fds = new PollFd { Fd = _fd, Events = PollIn, Revents = 0 };
        int ready;
        do
        {
            ready = poll(ref fds, 1, 0);
        }
        while (ready < 0 && Marshal.GetLastPInvokeError() == Eintr);
        if (ready > 0 && (fds.Revents & PollNval) != 0)
        {
            _fdInvalid = true;
            return false;
        }
        return ready > 0 && (fds.Revents & (PollIn | PollHup | PollErr)) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PollFd
    {
        internal int Fd;
        internal short Events;
        internal short Revents;
    }

    [DllImport("libc", SetLastError = true)]
    internal static extern int poll(ref PollFd fds, nuint nfds, int timeoutMs);

    [DllImport("libc", SetLastError = true)]
    internal static extern int poll([In, Out] PollFd[] fds, nuint nfds, int timeoutMs);
}
