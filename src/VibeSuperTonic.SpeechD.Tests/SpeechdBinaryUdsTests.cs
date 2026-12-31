using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.SpeechD;
using VibeSuperTonic.SpeechD;
using Xunit;

namespace VibeSuperTonic.SpeechD.Tests;

public sealed class SpeechdBinaryUdsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-speechd-uds-{Guid.NewGuid():N}");

    private readonly string _socketDir = Path.Combine(
        "/tmp", $"vst-sdu-{Guid.NewGuid():N}"[..20]);

    private static readonly byte[] EspeakSamples = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x01];

    public SpeechdBinaryUdsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "espeak"));
        Directory.CreateDirectory(_socketDir);

        string wav = Path.Combine(_root, "espeak.wav");
        using (var f = File.Create(wav))
        {
            RenderWav.WriteHeader(f, 22050, 1);
            f.Write(EspeakSamples);
        }

        // Sentinel vst-ctl: must NEVER be spawned when directUds is active.
        WriteExecutable(Path.Combine(_root, "vst-ctl"),
            $"touch '{Path.Combine(_root, "vst-ctl-invoked.marker")}'\nexit 1");

        // Working espeak-ng fallback for INIT and trap-16 fallback verification.
        WriteExecutable(Path.Combine(_root, "espeak", "espeak-ng"),
            $"cat > '{Path.Combine(_root, "espeak-last.txt")}'\n" +
            $"echo 1 >> '{Path.Combine(_root, "espeak-calls.txt")}'\n" +
            $"cat '{wav}'");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
        try { Directory.Delete(_socketDir, recursive: true); } catch { }
    }

    private string NewSocketPath() => Path.Combine(_socketDir, $"{Guid.NewGuid():N}"[..12] + ".sock");

    private static void WriteExecutable(string path, string body)
    {
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private sealed class MockUdsServer : IAsyncDisposable
    {
        private readonly Socket _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _acceptedCount;

        public string SocketPath { get; }
        public int AcceptedCount => Volatile.Read(ref _acceptedCount);

        public MockUdsServer(
            string socketPath,
            Func<Socket, NetworkStream, Request, CancellationToken, Task> handler)
        {
            SocketPath = socketPath;
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(Protocol.EndPoint(socketPath));
            _listener.Listen(16);

            _acceptLoop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    Socket client;
                    try
                    {
                        client = await _listener.AcceptAsync(_cts.Token);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (SocketException) { break; }
                    catch (ObjectDisposedException) { break; }

                    Interlocked.Increment(ref _acceptedCount);
                    _ = Task.Run(async () =>
                    {
                        using var _ = client;
                        try
                        {
                            await using var ns = new NetworkStream(client, ownsSocket: false);
                            using var reader = new StreamReader(ns, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                            string? line = await reader.ReadLineAsync(_cts.Token);
                            if (line is null) return;
                            var req = Protocol.TryDecode<Request>(line);
                            if (req is null) return;
                            await handler(client, ns, req, _cts.Token);
                        }
                        catch (OperationCanceledException) { }
                        catch (IOException) { }
                        catch (SocketException) { }
                        catch (ObjectDisposedException) { }
                    }, CancellationToken.None);
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Dispose(); } catch { }
            try { await _acceptLoop; } catch { }
            _cts.Dispose();
            try { File.Delete(SocketPath); } catch { }
        }
    }

    private sealed class ThreadSafeOutput : Stream
    {
        private readonly MemoryStream _inner = new();
        private readonly object _gate = new();
        private readonly string? _waitNeedle;
        private readonly ManualResetEventSlim _seen = new();
        private int _needleFrom;

        public ThreadSafeOutput(string? waitNeedle = null) => _waitNeedle = waitNeedle;

        public bool WaitForNeedle(TimeSpan timeout) => _seen.Wait(timeout);

        public void Reset()
        {
            lock (_gate)
            {
                _inner.SetLength(0);
                _needleFrom = 0;
                _seen.Reset();
            }
        }

        public byte[] Snapshot()
        {
            lock (_gate) return _inner.ToArray();
        }

        public string[] Replies()
        {
            lock (_gate)
                return Encoding.UTF8.GetString(_inner.ToArray())
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_gate)
            {
                _inner.Write(buffer, offset, count);
                CheckNeedle();
            }
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_gate)
            {
                _inner.Write(buffer);
                CheckNeedle();
            }
        }

        private void CheckNeedle()
        {
            if (_waitNeedle is null || _seen.IsSet) return;
            byte[] buf = _inner.GetBuffer();
            int len = (int)_inner.Length - _needleFrom;
            if (len > 0 && Encoding.Latin1.GetString(buf, _needleFrom, len).Contains(_waitNeedle, StringComparison.Ordinal))
                _seen.Set();
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static List<byte[]> ExtractAudioBlocks(byte[] wire)
    {
        string text = Encoding.Latin1.GetString(wire);
        var blocks = new List<byte[]>();
        int from = 0;
        while (text.IndexOf("705-AUDIO\0", from, StringComparison.Ordinal) is var at and >= 0)
        {
            int start = at + "705-AUDIO\0".Length;
            int end = text.IndexOf("\n705 AUDIO\n", start, StringComparison.Ordinal);
            blocks.Add(Hdlc.Unescape(wire.AsSpan(start, end - start)));
            from = end;
        }
        return blocks;
    }

    [Fact]
    public async Task DirectUds_streams_raw_pcm16_and_ssml_marks_between_begin_and_end_without_spawning_vst_ctl()
    {
        string socketPath = NewSocketPath();

        // >10 KB of PCM16 so SpeechdModule splits across multiple 705 blocks,
        // including 0x0A and 0x7D bytes that require HDLC escaping.
        short[] pcm = new short[6000];
        for (int i = 0; i < pcm.Length; i++)
        {
            pcm[i] = (i % 5) switch
            {
                0 => 0x000A,
                1 => 0x007D,
                2 => short.MinValue,
                3 => short.MaxValue,
                _ => unchecked((short)(i * 31 - 5000)),
            };
        }

        Request? captured = null;
        await using var server = new MockUdsServer(socketPath, async (_, stream, req, ct) =>
        {
            captured = req;
            await RenderBinaryProtocol.WriteJsonFrameAsync(
                stream, RenderFrameKind.HeaderJson, RenderBinaryProtocol.BuildHeaderSuccess(24000, 1), ct);
            await RenderBinaryProtocol.WriteJsonFrameAsync(
                stream, RenderFrameKind.MarkJson, RenderBinaryProtocol.BuildMark(24000, new RenderMark("mid", 2), 1), ct);
            await RenderBinaryProtocol.WritePcm16Async(stream, pcm, ct);
            await RenderBinaryProtocol.WriteJsonFrameAsync(
                stream,
                RenderFrameKind.FinalJson,
                RenderBinaryProtocol.BuildFinalSuccess(24000, 1, [new RenderMark("end", pcm.Length)]),
                ct);
        });

        using var pipeIn = new AnonymousPipeServerStream(PipeDirection.In);
        using var pipeOut = new AnonymousPipeClientStream(PipeDirection.Out, pipeIn.ClientSafePipeHandle);
        int fd = (int)pipeIn.SafePipeHandle.DangerousGetHandle();
        var output = new ThreadSafeOutput("702 END\n");

        var voices = new Voices(_root, _root, directUds: true, socketPathOverride: () => socketPath);
        var logs = new List<string>();
        var moduleTask = Task.Run(() => new SpeechdModule(pipeIn, output, voices, logs.Add, inputFd: fd).Run());

        await using var writer = new StreamWriter(pipeOut, new UTF8Encoding(false)) { AutoFlush = true };
        await writer.WriteAsync(
            "INIT\n" +
            "SET\nrate=15\nvolume=-10\npitch=20\nlanguage=en\n.\n" +
            "SPEAK\n<speak>Hello <mark name=\"mid\"/>world<mark name=\"end\"/></speak>\n.\n");

        Assert.True(output.WaitForNeedle(TimeSpan.FromSeconds(5)), "did not receive 702 END");
        await writer.WriteAsync("QUIT\n");
        writer.Close();
        await moduleTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(File.Exists(Path.Combine(_root, "vst-ctl-invoked.marker")), "vst-ctl should never be spawned");
        Assert.False(File.Exists(Path.Combine(_root, "espeak-calls.txt")), "espeak fallback should not run");
        Assert.Empty(logs);

        Assert.NotNull(captured);
        Assert.Equal(RequestVerb.Render, captured!.Verb);
        Assert.True(captured.BinaryAudio);
        Assert.Equal(Request.ClientKindSpeechd, captured.ClientKind);
        Assert.True(captured.Marks);
        Assert.Equal(15, captured.Rate);
        Assert.Equal(-10, captured.Volume);
        Assert.Equal(20, captured.Pitch);

        string[] replies = output.Replies();
        int idxBegin = Array.IndexOf(replies, "701 BEGIN");
        int idxMid = Array.IndexOf(replies, "700-mid");
        int idxMidMark = Array.IndexOf(replies, "700 INDEX MARK");
        int idxAudio = Array.FindIndex(replies, r => r == "705 AUDIO");
        int idxEndMarkName = Array.IndexOf(replies, "700-end");
        int idxEnd = Array.IndexOf(replies, "702 END");

        Assert.True(idxBegin >= 0);
        Assert.True(idxMid > idxBegin);
        Assert.Equal(idxMid + 1, idxMidMark);
        Assert.True(idxAudio > idxMidMark);
        Assert.True(idxEndMarkName > idxAudio);
        Assert.True(idxEnd > idxEndMarkName);
        Assert.Contains("705-sample_rate=24000", replies);

        var blocks = ExtractAudioBlocks(output.Snapshot());
        Assert.True(blocks.Count >= 2, "expected multiple 705 audio blocks");
        byte[] reassembled = blocks.SelectMany(b => b).ToArray();
        Assert.True(MemoryMarshal.AsBytes(pcm.AsSpan()).SequenceEqual(reassembled));
    }

    [Fact]
    public async Task DirectUds_mid_utterance_STOP_cancels_and_closes_socket_cleanly_under_50ms()
    {
        string socketPath = NewSocketPath();
        var serverClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int connectionNum = 0;

        await using var server = new MockUdsServer(socketPath, async (client, stream, req, ct) =>
        {
            int n = Interlocked.Increment(ref connectionNum);
            short[] chunk = new short[1024];
            for (int i = 0; i < chunk.Length; i++)
                chunk[i] = (short)(i + 1);

            await RenderBinaryProtocol.WriteJsonFrameAsync(
                stream, RenderFrameKind.HeaderJson, RenderBinaryProtocol.BuildHeaderSuccess(24000, 1), ct);
            await RenderBinaryProtocol.WritePcm16Async(stream, chunk, ct);

            if (n == 1)
            {
                // Quick warm-up render so JIT costs do not skew the STOP timing check.
                await RenderBinaryProtocol.WriteJsonFrameAsync(
                    stream, RenderFrameKind.FinalJson, RenderBinaryProtocol.BuildFinalSuccess(24000, 1), ct);
                return;
            }

            // Hold stream open until client closes/resets the socket on STOP.
            byte[] drain = new byte[64];
            try
            {
                while (await stream.ReadAsync(drain, ct) > 0) { }
                serverClosed.TrySetResult(true);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                serverClosed.TrySetResult(true);
            }
        });

        var voices = new Voices(_root, _root, directUds: true, socketPathOverride: () => socketPath);

        // Run mid-utterance STOP test with pipe-backed stdin so PollReadStream is active.
        using var pipeIn = new AnonymousPipeServerStream(PipeDirection.In);
        using var pipeOut = new AnonymousPipeClientStream(PipeDirection.Out, pipeIn.ClientSafePipeHandle);
        int fd = (int)pipeIn.SafePipeHandle.DangerousGetHandle();
        var stopOut = new ThreadSafeOutput("\n705 AUDIO\n");

        var moduleTask = Task.Run(() => new SpeechdModule(pipeIn, stopOut, voices, _ => { }, inputFd: fd).Run());
        await using var writer = new StreamWriter(pipeOut, new UTF8Encoding(false)) { AutoFlush = true };
        await writer.WriteAsync("SPEAK\nwarmup\n.\n");
        while (!stopOut.Replies().Contains("702 END"))
            await Task.Delay(1);
        stopOut.Reset();
        await writer.WriteAsync("SPEAK\nlong utterance\n.\n");

        Assert.True(stopOut.WaitForNeedle(TimeSpan.FromSeconds(5)), "first 705 AUDIO block did not arrive");

        var sw = Stopwatch.StartNew();
        await writer.WriteAsync("STOP\n");

        bool closed = await serverClosed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        while (!stopOut.Replies().Contains("703 STOP") && sw.ElapsedMilliseconds < 2000)
            await Task.Delay(1);
        sw.Stop();

        await writer.WriteAsync("QUIT\n");
        writer.Close();
        await moduleTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(closed);
        Assert.False(File.Exists(Path.Combine(_root, "vst-ctl-invoked.marker")));
        var replies = stopOut.Replies();
        Assert.Contains("703 STOP", replies);
        Assert.DoesNotContain("702 END", replies);
        Assert.True(
            sw.ElapsedMilliseconds < 50,
            $"Mid-utterance STOP took {sw.ElapsedMilliseconds} ms (limit < 50 ms)");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectUds_falls_back_to_espeak_when_socket_missing_or_header_fails(bool connectAndFailHeader)
    {
        string socketPath = NewSocketPath();
        MockUdsServer? server = null;
        if (connectAndFailHeader)
        {
            server = new MockUdsServer(socketPath, async (_, stream, _, ct) =>
            {
                await RenderBinaryProtocol.WriteJsonFrameAsync(
                    stream,
                    RenderFrameKind.HeaderJson,
                    RenderBinaryProtocol.BuildHeaderError("no models installed"),
                    ct);
            });
        }

        try
        {
            using var pipeIn = new AnonymousPipeServerStream(PipeDirection.In);
            using var pipeOut = new AnonymousPipeClientStream(PipeDirection.Out, pipeIn.ClientSafePipeHandle);
            int fd = (int)pipeIn.SafePipeHandle.DangerousGetHandle();
            var output = new ThreadSafeOutput("702 END\n");
            var logs = new List<string>();

            var voices = new Voices(_root, _root, directUds: true, socketPathOverride: () => socketPath);
            var moduleTask = Task.Run(() => new SpeechdModule(pipeIn, output, voices, logs.Add, inputFd: fd).Run());

            await using var writer = new StreamWriter(pipeOut, new UTF8Encoding(false)) { AutoFlush = true };
            await writer.WriteAsync("INIT\nSPEAK\nhello fallback\n.\n");
            Assert.True(output.WaitForNeedle(TimeSpan.FromSeconds(5)), "fallback utterance did not emit 702 END");
            await writer.WriteAsync("QUIT\n");
            writer.Close();
            await moduleTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(File.Exists(Path.Combine(_root, "vst-ctl-invoked.marker")));
            Assert.True(File.Exists(Path.Combine(_root, "espeak-calls.txt")), "expected espeak fallback to speak");

            var replies = output.Replies();
            Assert.Contains("701 BEGIN", replies);
            Assert.Contains("702 END", replies);
            Assert.Contains("210 OK QUIT", replies);
            Assert.Equal(EspeakSamples, Assert.Single(ExtractAudioBlocks(output.Snapshot())));
            Assert.Contains(logs, l => l.Contains("neural:", StringComparison.Ordinal));
        }
        finally
        {
            if (server is not null)
                await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task ListVoices_never_connects_to_UDS_or_auto_starts_daemon()
    {
        string socketPath = NewSocketPath();
        int socketOverrideCalls = 0;

        // Sentinel vibesupertonicd: must NEVER be spawned by LIST VOICES.
        WriteExecutable(Path.Combine(_root, "vibesupertonicd"),
            $"touch '{Path.Combine(_root, "daemon-started.marker")}'\nexit 1");

        await using var server = new MockUdsServer(socketPath, (_, _, _, _) => Task.CompletedTask);

        var voices = new Voices(
            _root,
            _root,
            directUds: true,
            socketPathOverride: () =>
            {
                Interlocked.Increment(ref socketOverrideCalls);
                return socketPath;
            });

        var input = new MemoryStream(Encoding.UTF8.GetBytes("INIT\nLIST VOICES\nQUIT\n"));
        var output = new MemoryStream();
        new SpeechdModule(input, output, voices, _ => { }, inputFd: -1).Run();

        string[] replies = Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(0, Volatile.Read(ref socketOverrideCalls));
        Assert.Equal(0, server.AcceptedCount);
        Assert.False(File.Exists(Path.Combine(_root, "daemon-started.marker")));
        Assert.False(File.Exists(Path.Combine(_root, "vst-ctl-invoked.marker")));
        Assert.Contains("200-vibesupertonic-echo\ten\techo", replies);
        Assert.Contains("200 OK VOICE LIST SENT", replies);
        Assert.Equal("210 OK QUIT", replies[^1]);
    }
}
