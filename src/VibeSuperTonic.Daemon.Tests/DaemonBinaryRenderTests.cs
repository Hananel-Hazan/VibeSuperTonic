using System.Net.Sockets;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class DaemonBinaryRenderTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-dbr-{Guid.NewGuid():N}"[..20]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-dbr-data-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public DaemonBinaryRenderTests()
    {
        Directory.CreateDirectory(_socketDir);
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _runtimeWas);
        try { Directory.Delete(_socketDir, recursive: true); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class DeterministicToneSynth(int sampleRate = 24000) : ISynthesizer
    {
        public int SampleRate => sampleRate;

        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default)
        {
            // ~500 ms (12,000 samples > RenderChunkSamples 8,192) so multiple PCM chunks are streamed.
            int count = sampleRate / 2;
            var pcm = new short[count];
            int seed = text.Length * 13 + (text.Length > 0 ? text[0] : 0);
            for (int i = 0; i < count; i++)
                pcm[i] = unchecked((short)(((i * 97 + seed) % 20000) - 10000));
            return pcm;
        }

        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class NullSink(int rate = 24000) : IAudioSink
    {
        public int SampleRate => rate;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public bool IsAlive => true;
        public void Write(ReadOnlySpan<short> pcm) { }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private HostConfig LoadConfig()
    {
        File.WriteAllText(Path.Combine(Data, "settings.json"), """
            {
              "EngineSpeed": 1.0,
              "DspRate": 1.0,
              "TrimChunkEdges": false,
              "TrimLeadingSilence": false
            }
            """);
        var cfg = new HostConfig(Data, Models);
        cfg.Reload(force: true);
        return cfg;
    }

    [Fact]
    public async Task DaemonServer_binary_render_matches_legacy_ndjson_bit_exact_with_marks_and_closes_connection()
    {
        var config = LoadConfig();
        var synth = new DeterministicToneSynth(24000);
        using var engines = TestRegistryFactory.Create(
            synth,
            config.PiperVoices,
            _ => synth,
            () => SpeechStateProbe.Idle,
            _ => { });
        using var sink = new LazyAudioSink(synth.SampleRate, r => new NullSink(r));
        using var session = new SpeechSession(engines, sink, config.SessionOptions);
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"),
            config,
            engines,
            session,
            new WaylandSelectionSource(false, _ => new(false, false, false, null, null)),
            sink,
            engines: engines);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serveTask = server.RunAsync(cts.Token);

        string socketPath = Protocol.SocketPath();
        for (int i = 0; i < 100 && !File.Exists(socketPath); i++)
            await Task.Delay(20, cts.Token);

        const string ssml = "<speak>Hello <mark name=\"mid\"/>world.<mark name=\"tail\"/></speak>";

        // 1. Legacy NDJSON Render (connection stays open afterwards).
        byte[] legacyPcm;
        var legacyMarks = new List<RenderMark>();
        int legacySampleRate = 0;
        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            using var reader = new StreamReader(ns, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            await using var writer = new StreamWriter(ns, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            await writer.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Render,
                ClientKind = Request.ClientKindSpeechd,
                Marks = true,
                BinaryAudio = false,
                Text = ssml,
            }));

            using var pcmBuf = new MemoryStream();
            while (await reader.ReadLineAsync(cts.Token) is { } line)
            {
                var r = Protocol.TryDecode<Response>(line);
                Assert.NotNull(r);
                Assert.True(r!.Ok, r.Error);
                if (r.Audio is { } audio)
                {
                    if (legacySampleRate == 0) legacySampleRate = audio.SampleRate;
                    if (audio.Marks is { } m) legacyMarks.AddRange(m);
                    if (!string.IsNullOrEmpty(audio.Pcm))
                    {
                        byte[] chunk = Convert.FromBase64String(audio.Pcm);
                        pcmBuf.Write(chunk);
                    }
                    if (audio.Final) break;
                }
            }
            legacyPcm = pcmBuf.ToArray();

            // Legacy mode keeps the socket open for subsequent requests.
            await writer.WriteLineAsync(Protocol.Encode(new Request { Verb = RequestVerb.Status }));
            string? statusLine = await reader.ReadLineAsync(cts.Token);
            Assert.NotNull(statusLine);
            Assert.True(Protocol.TryDecode<Response>(statusLine)!.Ok);
        }

        // 2. BinaryAudio Render on the same DaemonServer.
        byte[] binaryPcm;
        var binaryMarks = new List<RenderMark>();
        int binarySampleRate;
        int binaryChannels;
        int pcmFramesCount = 0;
        int markFramesCount = 0;

        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            byte[] reqBytes = Encoding.UTF8.GetBytes(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Render,
                ClientKind = Request.ClientKindSpeechd,
                Marks = true,
                BinaryAudio = true,
                Text = ssml,
            }) + "\n");
            await ns.WriteAsync(reqBytes, cts.Token);
            await ns.FlushAsync(cts.Token);

            var headerFrame = await RenderBinaryProtocol.ReadFrameAsync(ns, cts.Token);
            Assert.NotNull(headerFrame);
            Assert.Equal(RenderFrameKind.HeaderJson, headerFrame!.Value.Kind);
            Assert.True(RenderBinaryProtocol.TryParseHeader(
                headerFrame.Value.Payload, out binarySampleRate, out binaryChannels, out string? headerError));
            Assert.Null(headerError);
            Assert.Equal(legacySampleRate, binarySampleRate);
            Assert.Equal(1, binaryChannels);

            using var pcmBuf = new MemoryStream();
            bool sawFinal = false;
            while (await RenderBinaryProtocol.ReadFrameAsync(ns, cts.Token) is { } frame)
            {
                switch (frame.Kind)
                {
                    case RenderFrameKind.MarkJson:
                        markFramesCount++;
                        var marks = RenderBinaryProtocol.TryParseMarks(frame.Payload);
                        Assert.NotNull(marks);
                        binaryMarks.AddRange(marks!);
                        break;

                    case RenderFrameKind.Pcm16:
                        pcmFramesCount++;
                        pcmBuf.Write(frame.Payload);
                        break;

                    case RenderFrameKind.FinalJson:
                        Assert.False(sawFinal);
                        sawFinal = true;
                        Assert.True(RenderBinaryProtocol.TryParseFinal(
                            frame.Payload, out bool ok, out string? finalError, out var trailingMarks));
                        Assert.True(ok, finalError);
                        Assert.Null(finalError);
                        if (trailingMarks is not null)
                            binaryMarks.AddRange(trailingMarks);
                        break;

                    default:
                        Assert.Fail($"Unexpected frame kind {frame.Kind}");
                        break;
                }
            }

            // ReadFrameAsync returned null right after FinalJson -> DaemonServer closed the connection.
            Assert.True(sawFinal);
            binaryPcm = pcmBuf.ToArray();
        }

        Assert.True(pcmFramesCount >= 2, $"Expected multiple Pcm16 frames, got {pcmFramesCount}");
        Assert.True(markFramesCount >= 1, "Expected MarkJson frame for mid-utterance SSML <mark>");
        Assert.NotEmpty(legacyPcm);
        Assert.True(legacyPcm.AsSpan().SequenceEqual(binaryPcm), "BinaryAudio PCM16 differed from legacy base64 PCM");
        Assert.Equal(legacyMarks, binaryMarks);
        Assert.Equal(["mid", "tail"], binaryMarks.Select(m => m.Name).ToArray());

        // 3. BinaryAudio error response emits HeaderJson with Ok=false and closes connection cleanly.
        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
            await using var ns = new NetworkStream(client, ownsSocket: false);
            byte[] reqBytes = Encoding.UTF8.GetBytes(Protocol.Encode(new Request
            {
                Verb = RequestVerb.Render,
                ClientKind = Request.ClientKindSpeechd,
                BinaryAudio = true,
                Voice = "piper:nonexistent-voice",
                Text = "Hello",
            }) + "\n");
            await ns.WriteAsync(reqBytes, cts.Token);
            await ns.FlushAsync(cts.Token);

            var headerFrame = await RenderBinaryProtocol.ReadFrameAsync(ns, cts.Token);
            Assert.NotNull(headerFrame);
            Assert.Equal(RenderFrameKind.HeaderJson, headerFrame!.Value.Kind);
            Assert.False(RenderBinaryProtocol.TryParseHeader(
                headerFrame.Value.Payload, out _, out _, out string? err));
            Assert.False(string.IsNullOrWhiteSpace(err));
            Assert.Null(await RenderBinaryProtocol.ReadFrameAsync(ns, cts.Token));
        }

        cts.Cancel();
        try { await serveTask; } catch (OperationCanceledException) { }
    }
}
