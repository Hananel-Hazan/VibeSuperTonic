using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using VibeSuperTonic.Core.Audio;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.Session;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class DaemonVoiceTests : IDisposable
{
    private readonly string _socketDir = Path.Combine("/tmp", $"vst-dv-{Guid.NewGuid():N}"[..24]);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"vst-dv-data-{Guid.NewGuid():N}");
    private readonly string? _runtimeWas = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public DaemonVoiceTests()
    {
        Directory.CreateDirectory(_socketDir);
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _runtimeWas);
        try { Directory.Delete(_socketDir, recursive: true); } catch { /* best effort */ }
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private sealed class NoDevice : IAudioSink
    {
        public int SampleRate => 44100;
        public long WrittenFrames => 0;
        public long LatencyUsec => 0;
        public void Write(ReadOnlySpan<short> pcm) { }
        public void Flush() { }
        public void RequestFlush() { }
        public void Drain() { }
        public void Dispose() { }
    }

    private sealed class SilentSynth(int sampleRate = 44100) : ISynthesizer
    {
        public int SampleRate { get; } = sampleRate;
        public short[] Synthesize(string text, SynthesisOptions options, CancellationToken ct = default) => [];
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    [Fact]
    public async Task VoiceInstall_reports_overall_progress_and_does_not_leak_calibration_onto_reused_socket()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _socketDir);

        byte[] onnxBytes = new byte[128 * 1024];
        Random.Shared.NextBytes(onnxBytes);
        byte[] configBytes = Encoding.UTF8.GetBytes("""
            {
              "audio": { "sample_rate": 22050, "quality": "medium" },
              "espeak": { "voice": "en-us" },
              "inference": { "noise_scale": 0.667, "length_scale": 1.0, "noise_w": 0.8 },
              "phoneme_id_map": { "_": [0], "^": [1], "$": [2] },
              "num_speakers": 1
            }
            """);
        long totalBytes = onnxBytes.Length + configBytes.Length;

        using var http = new TcpListener(IPAddress.Loopback, 0);
        http.Start();
        int port = ((IPEndPoint)http.LocalEndpoint).Port;
        using var httpCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var httpServe = Task.Run(async () =>
        {
            while (!httpCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await http.AcceptTcpClientAsync(httpCts.Token); }
                catch (OperationCanceledException) { break; }

                _ = Task.Run(async () =>
                {
                    using var _ = client;
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    string? requestLine = await reader.ReadLineAsync(httpCts.Token);
                    while (await reader.ReadLineAsync(httpCts.Token) is { Length: > 0 }) { }

                    byte[] body = requestLine?.Contains(".onnx.json", StringComparison.Ordinal) == true
                        ? configBytes
                        : onnxBytes;
                    string header =
                        $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headerBytes, httpCts.Token);
                    await stream.WriteAsync(body, httpCts.Token);
                    await stream.FlushAsync(httpCts.Token);
                }, httpCts.Token);
            }
        });

        const string voiceId = "en_US-test-medium";
        var catalog = new PiperCatalog
        {
            Voices =
            [
                new PiperCatalogVoice
                {
                    Id = voiceId,
                    Name = "test",
                    Quality = "medium",
                    SampleRate = 22050,
                    EspeakVoice = "en-us",
                    Language = new PiperCatalogLanguage("en_US", "English", "English", "United States"),
                    Licence = new PiperLicence("MIT", "by", "https://example.invalid/mit"),
                    Files =
                    [
                        new PiperCatalogFile
                        {
                            Name = voiceId + ".onnx",
                            Url = $"http://127.0.0.1:{port}/{voiceId}.onnx",
                            Sha256 = Sha256Hex(onnxBytes),
                            Bytes = onnxBytes.Length,
                        },
                        new PiperCatalogFile
                        {
                            Name = voiceId + ".onnx.json",
                            Url = $"http://127.0.0.1:{port}/{voiceId}.onnx.json",
                            Sha256 = Sha256Hex(configBytes),
                            Bytes = configBytes.Length,
                        },
                    ],
                },
            ],
        };

        var config = new HostConfig(Data, Models);
        config.Reload(force: true);

        using var calibStarted = new ManualResetEventSlim();
        using var engines = new EngineRoutingSynthesizer(
            new SilentSynth(44100),
            config.PiperVoices,
            _ =>
            {
                calibStarted.Set();
                return new SilentSynth(22050);
            },
            () => SpeechStateProbe.Idle,
            _ => { });
        using var session = new SpeechSession(engines, new NoDevice());
        using var server = new DaemonServer(
            new DaemonOptions(Version: "test"), config, engines, session, engines: engines);
        server.SetCatalogForTest(catalog);

        server.Bind();
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serving = server.RunAsync(serverCts.Token);

        try
        {
            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            sock.Connect(new UnixDomainSocketEndPoint(Protocol.SocketPath()));
            await using var stream = new NetworkStream(sock, ownsSocket: false);
            using var writer = new StreamWriter(stream) { AutoFlush = true };
            using var reader = new StreamReader(stream);

            await writer.WriteLineAsync(Protocol.Encode(new Request
            {
                Verb = RequestVerb.VoiceInstall,
                Voice = voiceId,
                AcceptLicence = true,
            }));

            var byteProgress = new List<VoiceProgress>();
            Response? terminal = null;
            while (await reader.ReadLineAsync(serverCts.Token) is { } line)
            {
                var resp = Protocol.TryDecode<Response>(line);
                Assert.NotNull(resp);
                if (resp.VoiceProgress is { } vp)
                {
                    if (vp.BytesTotal > 0) byteProgress.Add(vp);
                    continue;
                }
                terminal = resp;
                break;
            }

            Assert.NotNull(terminal);
            Assert.True(terminal.Ok, terminal.Error);
            Assert.NotNull(terminal.Voice);
            Assert.True(terminal.Voice.Calibrating);
            Assert.NotEmpty(byteProgress);
            Assert.All(byteProgress, p => Assert.Equal(totalBytes, p.BytesTotal));

            // Wait until StartCalibration has invoked its progress callback and _buildPiper,
            // giving any unsolicited socket write time to land before sending Status on the same socket.
            Assert.True(calibStarted.Wait(TimeSpan.FromSeconds(5)));
            await Task.Delay(50);

            await writer.WriteLineAsync(Protocol.Encode(new Request { Verb = RequestVerb.Status }));
            string? statusLine = await reader.ReadLineAsync(serverCts.Token);
            Assert.NotNull(statusLine);
            var statusReply = Protocol.TryDecode<Response>(statusLine);
            Assert.NotNull(statusReply);
            Assert.Null(statusReply.VoiceProgress);
            Assert.True(statusReply.Ok, statusReply.Error);
            Assert.NotNull(statusReply.Status);
        }
        finally
        {
            httpCts.Cancel();
            http.Stop();
            try { await httpServe; } catch { }
            serverCts.Cancel();
            try { await serving; } catch (OperationCanceledException) { }
        }
    }
}
