using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using VibeSuperTonic.Core.Ipc;
using VibeSuperTonic.Core.Models;
using VibeSuperTonic.Core.SpeechD;
using VibeSuperTonic.Core.Synthesis;
using VibeSuperTonic.Core.Synthesis.BlueTts;
using VibeSuperTonic.Core.Synthesis.Kokoro;
using VibeSuperTonic.Core.Synthesis.Phonon;
using VibeSuperTonic.SpeechD;
using Xunit;

namespace VibeSuperTonic.SpeechD.Tests;

public sealed class SupertonicAbsentSpeechdMatrixTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-5e-speechd-{Guid.NewGuid():N}");

    private readonly string _socketDir = Path.Combine(
        "/tmp", $"vst-5esd-{Guid.NewGuid():N}"[..20]);

    private string ModelsRoot => Path.Combine(_root, "models");
    private static readonly byte[] EspeakSamples = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x01];

    public SupertonicAbsentSpeechdMatrixTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "espeak"));
        Directory.CreateDirectory(ModelsRoot);
        Directory.CreateDirectory(_socketDir);

        string wav = Path.Combine(_root, "espeak.wav");
        using (var f = File.Create(wav))
        {
            RenderWav.WriteHeader(f, 22050, 1);
            f.Write(EspeakSamples);
        }

        // Sentinels: must NEVER be executed on LIST VOICES or direct-UDS neural SPEAK.
        WriteExecutable(Path.Combine(_root, "vst-ctl"),
            $"touch '{Path.Combine(_root, "vst-ctl-invoked.marker")}'\nexit 1");
        WriteExecutable(Path.Combine(_root, "vibesupertonicd"),
            $"touch '{Path.Combine(_root, "daemon-boot-invoked.marker")}'\nexit 1");

        // Working espeak-ng fallback for INIT check and "empty" engine-absent SPEAK.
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

    private static void WriteExecutable(string path, string body)
    {
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void AssertNoSupertonicAssets(string modelsRoot)
    {
        Assert.False(Directory.Exists(Path.Combine(modelsRoot, "onnx")),
            "models/onnx must not exist in Supertonic-absent SpeechD matrix fixtures.");
        Assert.False(Directory.Exists(Path.Combine(modelsRoot, "voice_styles")),
            "models/voice_styles must not exist in Supertonic-absent SpeechD matrix fixtures.");
    }

    private void SeedEngine(string engineKey)
    {
        switch (engineKey)
        {
            case "piper":
                string pDir = Path.Combine(ModelsRoot, "piper", "en_US-lessac-medium");
                Directory.CreateDirectory(pDir);
                File.WriteAllText(Path.Combine(pDir, "en_US-lessac-medium.onnx"), "x");
                File.WriteAllText(Path.Combine(pDir, "en_US-lessac-medium.onnx.json"),
                    """{"audio":{"sample_rate":22050,"quality":"medium"},"espeak":{"voice":"en-us"}}""");
                break;

            case "kokoro":
                Directory.CreateDirectory(KokoroAssets.VoicesDirectoryFor(ModelsRoot));
                File.WriteAllText(Path.Combine(KokoroAssets.DirectoryFor(ModelsRoot), KokoroAssets.Int8ModelFileName), "x");
                File.WriteAllBytes(Path.Combine(KokoroAssets.VoicesDirectoryFor(ModelsRoot), "af_heart.bin"), new byte[64]);
                break;

            case "phonon":
                Directory.CreateDirectory(PhononAssets.VoicesDirectoryFor(ModelsRoot));
                File.WriteAllText(PhononAssets.Int8ModelPathFor(ModelsRoot), "x");
                File.WriteAllText(PhononAssets.Int8ModelDataPathFor(ModelsRoot), "x");
                File.WriteAllText(PhononAssets.MimiDecoderPathFor(ModelsRoot), "x");
                File.WriteAllText(PhononAssets.MimiDecoderDataPathFor(ModelsRoot), "x");
                File.WriteAllText(PhononAssets.TokenizerPathFor(ModelsRoot), "{}");
                File.WriteAllBytes(Path.Combine(PhononAssets.VoicesDirectoryFor(ModelsRoot), "alba.bin"), new byte[64]);
                break;

            case "bluetts":
                string bDir = BlueTtsAssets.DirectoryFor(ModelsRoot);
                Directory.CreateDirectory(BlueTtsAssets.VoicesDirectoryFor(ModelsRoot));
                foreach (string req in BlueTtsAssets.SharedCoreFiles)
                    File.WriteAllText(Path.Combine(bDir, req), "{}");
                File.WriteAllText(Path.Combine(bDir, BlueTtsAssets.VectorEstimatorInt8FileName), "x");
                Directory.CreateDirectory(BlueTtsAssets.RenikudDirectoryFor(ModelsRoot));
                File.WriteAllText(BlueTtsAssets.RenikudModelPathFor(ModelsRoot), "x");
                File.WriteAllText(Path.Combine(BlueTtsAssets.VoicesDirectoryFor(ModelsRoot), "adam.json"), "{}");
                break;

            case "empty":
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(engineKey), engineKey);
        }
    }

    private sealed class MockUdsServer : IAsyncDisposable
    {
        private readonly Socket _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public string SocketPath { get; }

        public MockUdsServer(
            string socketPath,
            Func<NetworkStream, Request, CancellationToken, Task> handler)
        {
            SocketPath = socketPath;
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(Protocol.EndPoint(socketPath));
            _listener.Listen(8);

            _acceptLoop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    Socket client;
                    try { client = await _listener.AcceptAsync(_cts.Token); }
                    catch { break; }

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
                            await handler(ns, req, _cts.Token);
                        }
                        catch { }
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

        public ThreadSafeOutput(string? waitNeedle = null) => _waitNeedle = waitNeedle;

        public bool WaitForNeedle(TimeSpan timeout) => _seen.Wait(timeout);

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
            int len = (int)_inner.Length;
            if (len > 0 && Encoding.Latin1.GetString(buf, 0, len).Contains(_waitNeedle, StringComparison.Ordinal))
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

    [Theory]
    [InlineData("piper")]
    [InlineData("kokoro")]
    [InlineData("phonon")]
    [InlineData("bluetts")]
    [InlineData("empty")]
    public async Task InstalledVoices_and_SpeechdModule_work_without_Supertonic_and_never_boot_daemon_on_LIST_VOICES(string engineKey)
    {
        SeedEngine(engineKey);
        AssertNoSupertonicAssets(ModelsRoot);

        // 1. InstalledVoices returns exact engine-only rows (0 Supertonic, 0 for empty).
        var discovered = new InstalledVoices(ModelsRoot).Read();
        Assert.DoesNotContain(discovered, v => v.RenderVoice.StartsWith("supertonic:", StringComparison.OrdinalIgnoreCase));

        switch (engineKey)
        {
            case "piper":
                var p = Assert.Single(discovered);
                Assert.Equal("en_US-lessac-medium", p.Name);
                Assert.Equal("piper:en_US-lessac-medium", p.RenderVoice);
                Assert.Null(p.RenderLanguage);
                break;
            case "kokoro":
                var k = Assert.Single(discovered);
                Assert.Equal("kokoro-af_heart", k.Name);
                Assert.Equal("kokoro:af_heart", k.RenderVoice);
                Assert.Null(k.RenderLanguage);
                break;
            case "phonon":
                var ph = Assert.Single(discovered);
                Assert.Equal("phonon-alba", ph.Name);
                Assert.Equal("phonon:alba", ph.RenderVoice);
                Assert.Null(ph.RenderLanguage);
                break;
            case "bluetts":
                Assert.Equal(7, discovered.Count);
                Assert.All(discovered, v =>
                {
                    Assert.Equal("bluetts:adam", v.RenderVoice);
                    Assert.False(string.IsNullOrWhiteSpace(v.RenderLanguage));
                });
                break;
            case "empty":
                Assert.Empty(discovered);
                break;
        }

        // 2. INIT + LIST VOICES BEFORE any UDS daemon exists: must emit exact 200- rows
        //    and MUST NOT spawn vst-ctl or boot vibesupertonicd.
        string socketPath = Path.Combine(_socketDir, $"{Guid.NewGuid():N}"[..12] + ".sock");
        var voicesConfig = new Voices(_root, _root, directUds: true, socketPathOverride: () => socketPath);

        {
            var input = new MemoryStream(Encoding.UTF8.GetBytes("INIT\nLIST VOICES\nQUIT\n"));
            var output = new MemoryStream();
            var logs = new List<string>();
            int rc = new SpeechdModule(input, output, voicesConfig, logs.Add, inputFd: -1).Run();
            Assert.Equal(0, rc);

            Assert.False(File.Exists(Path.Combine(_root, "vst-ctl-invoked.marker")), "LIST VOICES must not invoke vst-ctl.");
            Assert.False(File.Exists(Path.Combine(_root, "daemon-boot-invoked.marker")), "LIST VOICES must not boot daemon.");

            string[] lines = Encoding.UTF8.GetString(output.ToArray())
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains("299 OK LOADED SUCCESSFULLY", lines);
            Assert.Contains("200 OK VOICE LIST SENT", lines);
            Assert.Contains("200-vibesupertonic-echo\ten\techo", lines);

            var voiceRows = lines
                .Where(l => l.StartsWith("200-", StringComparison.Ordinal))
                .ToArray();
            Assert.DoesNotContain(voiceRows, r => r.StartsWith("200-supertonic-", StringComparison.OrdinalIgnoreCase));

            if (engineKey == "empty")
            {
                Assert.Single(voiceRows);
                Assert.Equal("200-vibesupertonic-echo\ten\techo", voiceRows[0]);
            }
            else
            {
                Assert.Equal(discovered.Count + 1, voiceRows.Length);
                foreach (var v in discovered)
                    Assert.Contains($"200-{v.Name}\t{v.Language}\t{v.Variant}", voiceRows);
            }
        }

        // 3. SET + SPEAK over direct UDS (and clean fallback on "empty").
        string? setSynthesisVoice = engineKey switch
        {
            "piper" => "en_US-lessac-medium",
            "kokoro" => "kokoro-af_heart",
            "phonon" => "phonon-alba",
            "bluetts" => "bluetts-adam-he",
            _ => null,
        };
        string setLanguage = engineKey == "bluetts" ? "he" : "en-us";
        int expectedSampleRate = engineKey switch
        {
            "piper" => 22050,
            "kokoro" => KokoroVocab.SampleRate,
            "phonon" => PhononConstants.SampleRate,
            "bluetts" => BlueTtsAssets.SampleRate,
            _ => 22050,
        };

        Request? capturedRequest = null;
        await using var mockDaemon = new MockUdsServer(socketPath, async (ns, req, ct) =>
        {
            capturedRequest = req;
            if (engineKey == "empty")
            {
                await RenderBinaryProtocol.WriteJsonFrameAsync(
                    ns,
                    RenderFrameKind.HeaderJson,
                    RenderBinaryProtocol.BuildHeaderError("no models under models — nothing to render"),
                    ct);
                return;
            }

            short[] pcm = new short[expectedSampleRate / 10];
            for (int i = 0; i < pcm.Length; i++)
                pcm[i] = (short)(5000 * Math.Sin(2 * Math.PI * 440.0 * i / expectedSampleRate));

            await RenderBinaryProtocol.WriteJsonFrameAsync(
                ns, RenderFrameKind.HeaderJson, RenderBinaryProtocol.BuildHeaderSuccess(expectedSampleRate, 1), ct);
            await RenderBinaryProtocol.WritePcm16Async(ns, pcm, ct);
            await RenderBinaryProtocol.WriteJsonFrameAsync(
                ns, RenderFrameKind.FinalJson, RenderBinaryProtocol.BuildFinalSuccess(expectedSampleRate, 1), ct);
        });

        using var pipeIn = new AnonymousPipeServerStream(PipeDirection.In);
        using var pipeOut = new AnonymousPipeClientStream(PipeDirection.Out, pipeIn.ClientSafePipeHandle);
        int fd = (int)pipeIn.SafePipeHandle.DangerousGetHandle();
        var pipeOutput = new ThreadSafeOutput("702 END\n");
        var speakLogs = new List<string>();
        var moduleTask = Task.Run(() => new SpeechdModule(pipeIn, pipeOutput, voicesConfig, speakLogs.Add, inputFd: fd).Run());

        await using var writer = new StreamWriter(pipeOut, new UTF8Encoding(false)) { AutoFlush = true };
        string setBlock = setSynthesisVoice is null
            ? $"SET\nlanguage={setLanguage}\n.\n"
            : $"SET\nsynthesis_voice={setSynthesisVoice}\nlanguage={setLanguage}\n.\n";

        await writer.WriteAsync("INIT\n" + setBlock + "SPEAK\nHello world.\n.\n");
        Assert.True(pipeOutput.WaitForNeedle(TimeSpan.FromSeconds(5)), "SpeechdModule did not emit 702 END.");
        await writer.WriteAsync("QUIT\n");
        writer.Close();
        await moduleTask.WaitAsync(TimeSpan.FromSeconds(5));

        string[] speakReplies = pipeOutput.Replies();
        Assert.Contains("701 BEGIN", speakReplies);
        Assert.Contains("705 AUDIO", speakReplies);
        Assert.Contains("702 END", speakReplies);

        Assert.NotNull(capturedRequest);
        Assert.Equal(RequestVerb.Render, capturedRequest!.Verb);
        Assert.True(capturedRequest.BinaryAudio);
        Assert.DoesNotContain("supertonic", capturedRequest.Voice ?? "", StringComparison.OrdinalIgnoreCase);

        if (engineKey == "empty")
        {
            Assert.Null(capturedRequest.Voice);
            Assert.True(File.Exists(Path.Combine(_root, "espeak-calls.txt")),
                "Empty install should fall back cleanly to bundled espeak-ng without crashing.");
        }
        else
        {
            Assert.False(File.Exists(Path.Combine(_root, "espeak-calls.txt")),
                "Installed neural engine should serve audio without espeak fallback.");
            Assert.Contains($"705-sample_rate={expectedSampleRate}", speakReplies);

            string expectedRenderVoice = engineKey switch
            {
                "piper" => "piper:en_US-lessac-medium",
                "kokoro" => "kokoro:af_heart",
                "phonon" => "phonon:alba",
                "bluetts" => "bluetts:adam",
                _ => throw new InvalidOperationException(),
            };
            Assert.Equal(expectedRenderVoice, capturedRequest.Voice);
            if (engineKey == "bluetts")
                Assert.Equal("he", capturedRequest.Language);
            else
                Assert.Null(capturedRequest.Language);
        }

        Assert.False(File.Exists(Path.Combine(_root, "vst-ctl-invoked.marker")));
        Assert.False(File.Exists(Path.Combine(_root, "daemon-boot-invoked.marker")));
        AssertNoSupertonicAssets(ModelsRoot);
    }
}
